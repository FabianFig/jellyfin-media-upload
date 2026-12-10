using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MediaUpload.Api;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class MediaUploadControllerTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _moviesDir;
    private readonly Guid _admin1Id = Guid.NewGuid();
    private readonly Guid _admin2Id = Guid.NewGuid();
    private readonly Guid _viewerId = Guid.NewGuid();

    public MediaUploadControllerTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "jf-mu-ctrl-" + Guid.NewGuid().ToString("N"));
        _moviesDir = Path.Combine(_rootDir, "Movies");
        Directory.CreateDirectory(_moviesDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, true);
        }
    }

    [Fact]
    public async Task UploadWorkflow_AdminIsolationSha256AndIdempotentFinalise_Succeeds()
    {
        var (controller, destId, _, _, _) = BuildController();

        SetUser(controller, _admin1Id);

        var bootstrap = Assert.IsType<OkObjectResult>(controller.GetBootstrap().Result);
        var bootDto = Assert.IsType<UploadBootstrapDto>(bootstrap.Value);
        Assert.Contains(bootDto.Destinations, d => d.DestinationId == destId);

        const int chunkSize = 8 * 1024 * 1024;
        var vChunk1 = new byte[chunkSize];
        new Random(11).NextBytes(vChunk1);
        var vChunk2 = "56789"u8.ToArray();
        var totalVideoSize = (long)vChunk1.Length + vChunk2.Length;

        var createRes = Assert.IsType<OkObjectResult>(controller.CreateSession(new PlanUploadRequest
        {
            DestinationId = destId,
            Files =
            [
                new PlanFileInput { ClientKey = "v0", FileName = "Sample.2025.1080p.mkv", SizeBytes = totalVideoSize, Fingerprint = Convert.ToHexString(SHA256.HashData(vChunk1.Concat(vChunk2).ToArray())) },
                new PlanFileInput { ClientKey = "s0", FileName = "Sample.2025.en.srt", SizeBytes = 4, Fingerprint = Convert.ToHexString(SHA256.HashData("SUBS"u8)) }
            ]
        }).Result);

        var session = Assert.IsType<UploadSessionDto>(createRes.Value);
        Assert.Equal(2, session.Files.Count);

        var vChunk1Sha = Convert.ToHexString(SHA256.HashData(vChunk1)).ToLowerInvariant();
        SetChunkRequest(controller, $"bytes 0-{chunkSize - 1}/{totalVideoSize}", vChunk1, vChunk1Sha);
        Assert.IsType<OkObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[0].FileId, CancellationToken.None)).Result);

        // Duplicate chunk 1 -> 409 alreadyCommitted=true
        SetChunkRequest(controller, $"bytes 0-{chunkSize - 1}/{totalVideoSize}", vChunk1, vChunk1Sha);
        var dup = Assert.IsType<ConflictObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[0].FileId, CancellationToken.None)).Result);
        Assert.Equal(409, dup.StatusCode);

        // Wrong SHA-256 on chunk 2 -> 422 rejected
        SetChunkRequest(controller, $"bytes {chunkSize}-{totalVideoSize - 1}/{totalVideoSize}", vChunk2, new string('f', 64));
        var badSha = Assert.IsType<ObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[0].FileId, CancellationToken.None)).Result);
        Assert.Equal(422, badSha.StatusCode);

        // Valid SHA-256 on chunk 2 (tail)
        var vChunk2Sha = Convert.ToHexString(SHA256.HashData(vChunk2)).ToLowerInvariant();
        SetChunkRequest(controller, $"bytes {chunkSize}-{totalVideoSize - 1}/{totalVideoSize}", vChunk2, vChunk2Sha);
        Assert.IsType<OkObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[0].FileId, CancellationToken.None)).Result);

        // Server checksum endpoint returns persisted SHA-256 checkpoints for both chunks
        var checksumsRes = Assert.IsType<OkObjectResult>((await controller.GetFileChunkChecksums(session.BatchId, session.Files[0].FileId)).Result);
        var checksums = Assert.IsType<FileChecksumsResponse>(checksumsRes.Value);
        Assert.Equal(2, checksums.TotalCommittedChunks);
        Assert.Equal(totalVideoSize, checksums.CommittedBytes);
        Assert.Equal(vChunk1Sha, checksums.Chunks[0].Sha256);
        Assert.Equal(vChunk2Sha, checksums.Chunks[1].Sha256);

        // Upload subtitle chunk
        var sChunk = "SUBS"u8.ToArray();
        SetChunkRequest(controller, "bytes 0-3/4", sChunk, Convert.ToHexString(SHA256.HashData(sChunk)).ToLowerInvariant());
        Assert.IsType<OkObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[1].FileId, CancellationToken.None)).Result);

        // Another admin (Admin 2) CANNOT view, fetch checksums, upload chunk, cancel, or finalise Admin 1's batch
        SetUser(controller, _admin2Id);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetSession(session.BatchId)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetFileChunkChecksums(session.BatchId, session.Files[0].FileId)).Result).StatusCode);
        SetChunkRequest(controller, "bytes 0-0/1", [0]);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.UploadChunk(session.BatchId, session.Files[0].FileId, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.FinaliseSession(session.BatchId, null, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.CancelSession(session.BatchId, CancellationToken.None)).StatusCode);

        // Admin 1 finalises
        SetUser(controller, _admin1Id);
        var fin = Assert.IsType<OkObjectResult>((await controller.FinaliseSession(session.BatchId, null, CancellationToken.None)).Result);
        var finDto = Assert.IsType<FinaliseSessionResponse>(fin.Value);
        Assert.True(finDto.FilesFinalised);

        // Admin 2 CANNOT inspect Admin 1's completion receipt either!
        SetUser(controller, _admin2Id);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetSession(session.BatchId)).Result).StatusCode);

        // Admin 1 retries Finalise / polls GetSession -> idempotent completion receipt
        SetUser(controller, _admin1Id);
        var replay = Assert.IsType<OkObjectResult>((await controller.FinaliseSession(session.BatchId, null, CancellationToken.None)).Result);
        Assert.True(Assert.IsType<FinaliseSessionResponse>(replay.Value).FilesFinalised);
        var receiptPoll = Assert.IsType<OkObjectResult>((await controller.GetSession(session.BatchId)).Result);
        Assert.Equal("Completed", Assert.IsType<UploadSessionDto>(receiptPoll.Value).State);

        var finalDir = Path.Combine(_moviesDir, "Sample (2025)");
        Assert.Equal(vChunk1.Concat(vChunk2).ToArray(), await File.ReadAllBytesAsync(Path.Combine(finalDir, "Sample.2025.1080p.mkv")));
        Assert.Equal("SUBS", await File.ReadAllTextAsync(Path.Combine(finalDir, "Sample.2025.1080p.en.srt")));
    }

    [Fact]
    public async Task Security_RejectsApiKeyAuthAndNonAdminUsersAcrossAllEndpoints()
    {
        var (controller, destId, _, _, _) = BuildController();

        // API key carrying admin Jellyfin-UserId MUST STILL BE REJECTED (403)
        SetUser(controller, _admin1Id, isApiKey: true);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetBootstrap().Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetSettings().Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.UpdateSettings(new AdminSettingsUpdateRequest()).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.PlanUpload(new PlanUploadRequest()).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.CreateSession(new PlanUploadRequest()).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.ListSessions().Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetSession("00000000000000000000000000000000")).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetFileChunkChecksums("00000000000000000000000000000000", "f0")).Result).StatusCode);
        SetChunkRequest(controller, "bytes 0-1/2", [1, 2]);
        var uploadDeny = await controller.UploadChunk("00000000000000000000000000000000", "f0", CancellationToken.None);
        Assert.Equal(403, Assert.IsType<ObjectResult>(uploadDeny.Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.FinaliseSession("00000000000000000000000000000000", null, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.CancelSession("00000000000000000000000000000000", CancellationToken.None)).StatusCode);

        // Non-admin user in IUserManager is also rejected (403)
        SetUser(controller, _viewerId);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetBootstrap().Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.CreateSession(new PlanUploadRequest { DestinationId = destId }).Result).StatusCode);

        // Missing/unknown user in IUserManager is rejected (403)
        SetUser(controller, Guid.NewGuid());
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetBootstrap().Result).StatusCode);

        // Revoking destination mid-upload blocks subsequent chunks cleanly without exposing raw host filesystem paths
        SetUser(controller, _admin1Id);
        var sessRes = Assert.IsType<OkObjectResult>(controller.CreateSession(new PlanUploadRequest
        {
            DestinationId = destId,
            Files = [new PlanFileInput { ClientKey = "v0", FileName = "Revoke.Chunk.2025.mkv", SizeBytes = 100, Fingerprint = new string('a', 64) }]
        }).Result);
        var sess = Assert.IsType<UploadSessionDto>(sessRes.Value);

        var (ctl2, _, catalog, cfg, _) = BuildController();
        _ = ctl2;
        var revokeOk = controller.UpdateSettings(new AdminSettingsUpdateRequest
        {
            ChunkSizeMiB = 8,
            MaxUploadSizeGiB = 100,
            MinimumFreeSpaceReserveGiB = 1,
            SessionTtlHours = 24,
            MaxConcurrentSessions = 4,
            AllowedVideoExtensions = ".mkv",
            AllowedSubtitleExtensions = ".srt",
            EnabledDestinationIds = []
        });
        Assert.IsType<OkObjectResult>(revokeOk.Result);

        SetChunkRequest(controller, "bytes 0-99/100", new byte[100]);
        var revokedChunkRes = Assert.IsType<ObjectResult>((await controller.UploadChunk(sess.BatchId, "f0", CancellationToken.None)).Result);
        Assert.Equal(409, revokedChunkRes.StatusCode);
        var errJson = System.Text.Json.JsonSerializer.Serialize(revokedChunkRes.Value);
        Assert.DoesNotContain(_moviesDir, errJson, StringComparison.Ordinal);
    }

    private (MediaUploadController Controller, string DestId, LibraryCatalogService Catalog, PluginConfiguration Config, UploadSessionStore Store) BuildController()
    {
        var folders = new List<VirtualFolderInfo>
        {
            new() { ItemId = Guid.NewGuid().ToString("N"), Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_moviesDir] }
        };

        var libraryManager = AtomicCommitServiceTests.DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var catalog = new LibraryCatalogService(libraryManager, new FilesystemTopologyService());
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };
        var destId = catalog.GetAdminLocations(cfg, _ => { }).Single().DestinationId;
        catalog.UpdateAllowedDestinations(cfg, [destId], _ => { });

        var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        var provider = AtomicCommitServiceTests.DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            AtomicCommitServiceTests.DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(20),
            verificationPollInterval: TimeSpan.FromMilliseconds(5));

        var admin1 = MakeUser(_admin1Id, "admin1", isAdmin: true);
        var admin2 = MakeUser(_admin2Id, "admin2", isAdmin: true);
        var viewer = MakeUser(_viewerId, "viewer", isAdmin: false);
        var userManager = FakeUserManagerProxy.Create([admin1, admin2, viewer]);

        var controller = new MediaUploadController(
            catalog,
            store,
            commit,
            userManager,
            LinuxNativeFs.Instance,
            NullLogger<MediaUploadController>.Instance);
        controller.OverrideConfigurationAccessForTests(() => cfg, _ => { });

        return (controller, destId, catalog, cfg, store);
    }

    private static User MakeUser(Guid id, string name, bool isAdmin)
    {
        var user = new User(name, "Default", "Default") { Id = id };
        user.Permissions.Add(new Permission(PermissionKind.IsAdministrator, isAdmin));
        return user;
    }

    private static void SetUser(ControllerBase controller, Guid userId, bool isApiKey = false)
    {
        var claims = new List<Claim> { new("Jellyfin-UserId", userId.ToString("N")) };
        if (isApiKey)
        {
            claims.Add(new Claim("Jellyfin-IsApiKey", "true"));
        }

        var identity = new ClaimsIdentity(claims, "TestAuth");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
    }

    private static void SetChunkRequest(ControllerBase controller, string contentRange, byte[] body, string? sha256Hex = null)
    {
        var user = controller.HttpContext.User;
        var ctx = new DefaultHttpContext { User = user };
        ctx.Request.Headers["Content-Range"] = contentRange;
        if (!string.IsNullOrEmpty(sha256Hex))
        {
            ctx.Request.Headers["X-MediaUpload-Chunk-Sha256"] = sha256Hex;
        }

        ctx.Request.ContentLength = body.Length;
        ctx.Request.Body = new MemoryStream(body);
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
    }

    private class FakeUserManagerProxy : DispatchProxy
    {
        private Dictionary<Guid, User> _users = new();

        public static IUserManager Create(IEnumerable<User> users)
        {
            var proxy = Create<IUserManager, FakeUserManagerProxy>();
            ((FakeUserManagerProxy)(object)proxy)._users = users.ToDictionary(u => u.Id);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IUserManager.GetUserById))
            {
                return _users.GetValueOrDefault((Guid)args![0]!);
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
