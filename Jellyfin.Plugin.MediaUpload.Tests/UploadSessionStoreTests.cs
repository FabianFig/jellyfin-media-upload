using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class UploadSessionStoreTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _moviesDir;
    private readonly string _arabicDir;

    public UploadSessionStoreTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "jf-mu-store-" + Guid.NewGuid().ToString("N"));
        _moviesDir = Path.Combine(_rootDir, "Movies");
        _arabicDir = Path.Combine(_rootDir, "Movies-Arabic");
        Directory.CreateDirectory(_moviesDir);
        Directory.CreateDirectory(_arabicDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, true);
        }
    }

    [Fact]
    public void GetOwnerKey_RejectsApiKeysMissingUserIdsAndNameFallbacks()
    {
        var userGuid = Guid.NewGuid();
        var validAdmin = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", userGuid.ToString())], "Jellyfin"));
        Assert.Equal("user:" + userGuid.ToString("N"), UploadSessionStore.GetOwnerKey(validAdmin));

        // H4: API keys MUST be rejected even if they also carry a user ID claim.
        var apiKeyPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Jellyfin-UserId", userGuid.ToString()),
            new Claim("Jellyfin-IsApiKey", "true")
        ], "Jellyfin"));
        Assert.Equal(string.Empty, UploadSessionStore.GetOwnerKey(apiKeyPrincipal));

        // No fallback to Name or Token
        var nameOnly = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim("Jellyfin-Token", "tok123")], "Jellyfin"));
        Assert.Equal(string.Empty, UploadSessionStore.GetOwnerKey(nameOnly));

        var emptyGuid = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.Empty.ToString())], "Jellyfin"));
        Assert.Equal(string.Empty, UploadSessionStore.GetOwnerKey(emptyGuid));
    }

    [Fact]
    public void CreateSession_EnforcesRestrictiveModesPersistsAndRecoversEvenWhenDestinationIsDisabled()
    {
        var (catalog, cfg, moviesId, _) = BuildCatalog();
        var store1 = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);

        var outcome = store1.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = moviesId,
                Files =
                [
                    new PlanFileInput { ClientKey = "v0", FileName = "Test.Movie.2024.mkv", SizeBytes = 1024, Fingerprint = new string('a', 64) },
                    new PlanFileInput { ClientKey = "s0", FileName = "Test.Movie.2024.en.srt", SizeBytes = 128, Fingerprint = new string('a', 64) }
                ]
            },
            cfg);

        Assert.True(outcome.Ok, outcome.Error);
        var created = outcome.Session!;

        var pluginStageRoot = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload");
        var ignoreMarker = Path.Combine(pluginStageRoot, ".ignore");
        var batchDir = Path.Combine(pluginStageRoot, created.BatchId);
        var partPath = Path.Combine(batchDir, "files", "f0.part");
        var cdigPath = Path.Combine(batchDir, "files", "f0.cdig");
        Assert.True(File.Exists(ignoreMarker));

        // H2: Restrictive staging permissions (0700 dirs, 0600 files)
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(batchDir));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(partPath));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(cdigPath));
        }

        // Commit chunk digest & simulate uncommitted trailing junk bytes in part file
        using (var ctx = store1.OpenPinnedBatchContext(GetRecord(store1, cfg, created.BatchId), openFilesDir: true))
        {
            var chunkData = new byte[1024];
            new Random(5).NextBytes(chunkData);
            File.WriteAllBytes(partPath, chunkData.Concat(new byte[256]).ToArray());
            var digest = SHA256.HashData(chunkData);
            var rec = GetRecord(store1, cfg, created.BatchId);
            rec.Files[0].CommittedBytes = 1024;
            store1.PersistCommittedChunkState(ctx, rec, rec.Files[0], 0, digest);
        }

        // Disable destination in config (M3): recovery MUST STILL find and reconcile persisted staging!
        catalog.UpdateAllowedDestinations(cfg, [], _ => { });

        var store2 = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        var recovered = store2.GetSessionsForOwner(cfg, "user:11111111111111111111111111111111");

        Assert.Single(recovered);
        Assert.Equal(created.BatchId, recovered[0].BatchId);
        Assert.Equal(1024, recovered[0].Files[0].CommittedBytes);
        Assert.Equal(1, recovered[0].Files[0].CommittedChunkCount);
        Assert.Equal(1024, new FileInfo(partPath).Length);

        Assert.True(store2.TryGetOwnedHandle(cfg, created.BatchId, "user:11111111111111111111111111111111", out var handle, out _, out _));
        var checksums = store2.ReadChunkChecksums(handle!, handle!.Record.Files[0], 0, 16);
        Assert.Equal(1, checksums.TotalCommittedChunks);
        Assert.Single(checksums.Chunks);
        Assert.Equal(1024, checksums.Chunks[0].Length);

        // M3: Simulated mount replacement (inode changed) MUST fail closed during live capacity/mount checks!
        var savedInode = handle.Record.RootInode;
        handle.Record.RootInode = savedInode + 999999;
        Assert.False(store2.CheckLiveCapacityAndMount(cfg, handle, 1024, out var mountErr, out var mountStatus));
        Assert.Equal(409, mountStatus);
        Assert.Contains("mount", mountErr, StringComparison.OrdinalIgnoreCase);
        handle.Record.RootInode = savedInode;

        // Other user cannot see or claim session
        Assert.Empty(store2.GetSessionsForOwner(cfg, "user:22222222222222222222222222222222-admin"));
        Assert.False(store2.TryGetOwnedHandle(cfg, created.BatchId, "user:22222222222222222222222222222222-admin", out _, out var status, out _));
        Assert.Equal(403, status);
    }

    [Fact]
    public void Recovery_RejectsSymlinksHardLinksAndOversizedMetadata_AndTryGetFileLockNeverAllocatesForUnknownFileId()
    {
        var (catalog, cfg, moviesId, _) = BuildCatalog();
        var store1 = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);

        var ok = store1.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = moviesId,
                Files = [new PlanFileInput { ClientKey = "v0", FileName = "Movie.2024.mkv", SizeBytes = 1024, Fingerprint = new string('a', 64) }]
            },
            cfg);
        Assert.True(ok.Ok, ok.Error);
        var batchId = ok.Session!.BatchId;
        Assert.True(store1.TryGetOwnedHandle(cfg, batchId, "user:11111111111111111111111111111111", out var handle, out _, out _));
        Assert.False(handle!.TryGetFileLock("attacker-random-id-" + Guid.NewGuid(), out var nonexistentLock));
        Assert.Null(nonexistentLock);

        var batchDir = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId);
        var partPath = Path.Combine(batchDir, "files", "f0.part");
        var sessionJsonPath = Path.Combine(batchDir, "session.json");

        // Hard-link attack on f0.part (st_nlink == 2)
        var hardlink = Path.Combine(_rootDir, "evil-hardlink.mkv");
        Assert.Equal(0, CreateHardLink(partPath, hardlink));
        var storeHardLink = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.Empty(storeHardLink.GetSessionsForOwner(cfg, "user:11111111111111111111111111111111"));
        File.Delete(hardlink);
        File.Delete(partPath);
        File.WriteAllBytes(partPath, []);

        // Oversized metadata (>256 KiB) rejected by bounded read
        var hugeJson = new string(' ', 300 * 1024);
        var backupJson = File.ReadAllText(sessionJsonPath);
        File.WriteAllText(sessionJsonPath, hugeJson);
        var storeHuge = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.Empty(storeHuge.GetSessionsForOwner(cfg, "user:11111111111111111111111111111111"));

        // Symlinked session.json rejected by O_NOFOLLOW + openat2 RESOLVE_NO_SYMLINKS
        File.Delete(sessionJsonPath);
        var decoy = Path.Combine(_rootDir, "decoy.json");
        File.WriteAllText(decoy, backupJson);
        File.CreateSymbolicLink(sessionJsonPath, decoy);
        var storeSym = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.Empty(storeSym.GetSessionsForOwner(cfg, "user:11111111111111111111111111111111"));
    }

    [Fact]
    public async Task CancelSessionAsync_AbortsActiveWriteTokenAndRemovesStagingCleanly()
    {
        var (catalog, cfg, moviesId, _) = BuildCatalog();
        var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        var outcome = store.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = moviesId,
                Files = [new PlanFileInput { ClientKey = "v0", FileName = "Race.2025.mkv", SizeBytes = 1024, Fingerprint = new string('a', 64) }]
            },
            cfg);

        Assert.True(outcome.Ok);
        var batchId = outcome.Session!.BatchId;
        Assert.True(store.TryGetOwnedHandle(cfg, batchId, "user:11111111111111111111111111111111", out var handle, out _, out _));

        // Acquire f0 lock and simulate active write watching LifetimeToken
        Assert.True(handle!.TryGetFileLock("f0", out var f0Lock));
        await f0Lock!.WaitAsync();
        var writeStarted = new TaskCompletionSource();
        var writeTask = Task.Run(async () =>
        {
            writeStarted.SetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), handle.LifetimeToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                f0Lock.Release();
            }
        });

        await writeStarted.Task;
        var cancelResult = await store.CancelSessionAsync(handle, CancellationToken.None);
        await writeTask;

        Assert.True(cancelResult.Ok, cancelResult.Error);
        Assert.Equal(204, cancelResult.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId)));
    }

    [Fact]
    public void SharedFilesystemReservation_BlocksOvercommitAcrossMoviesAndArabicLibraries()
    {
        var (catalog, cfg, moviesId, arabicId) = BuildCatalog();
        var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);

        var free = new DriveInfo(_moviesDir).AvailableFreeSpace;
        var halfPlus = (free / 2) + (64L * 1024 * 1024);
        cfg.MaxUploadSizeGiB = 0;

        var first = store.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = moviesId,
                Files = [new PlanFileInput { ClientKey = "v0", FileName = "Movie.One.2024.mkv", SizeBytes = halfPlus, Fingerprint = new string('a', 64) }]
            },
            cfg);

        Assert.True(first.Ok, first.Error);

        var second = store.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = arabicId,
                Files = [new PlanFileInput { ClientKey = "v1", FileName = "Movie.Two.2024.mkv", SizeBytes = halfPlus, Fingerprint = new string('a', 64) }]
            },
            cfg);

        Assert.False(second.Ok);
        Assert.Equal(507, second.StatusCode);
    }

    [Fact]
    public void SweepAbandonedSessions_PreservesForeignGrabDirsAndActiveOperations()
    {
        var (catalog, cfg, moviesId, _) = BuildCatalog();
        cfg.SessionTtlHours = 1;
        var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);

        var foreignGrab = Path.Combine(_moviesDir, ".grab", "radarr-temp");
        Directory.CreateDirectory(foreignGrab);
        File.WriteAllText(Path.Combine(foreignGrab, "foreign.bin"), "keep");
        Directory.SetLastWriteTimeUtc(foreignGrab, DateTime.UtcNow.AddDays(-5));

        var outcome = store.CreateSession(
            "user:11111111111111111111111111111111",
            new PlanUploadRequest
            {
                DestinationId = moviesId,
                Files = [new PlanFileInput { ClientKey = "v0", FileName = "Active.Movie.2025.mkv", SizeBytes = 1024, Fingerprint = new string('a', 64) }]
            },
            cfg);
        Assert.True(outcome.Ok);

        Assert.True(store.TryGetOwnedHandle(cfg, outcome.Session!.BatchId, "user:11111111111111111111111111111111", out var handle, out _, out _));
        handle!.Record.LastActivityUtc = DateTimeOffset.UtcNow.AddHours(-10);

        handle.BeginOperation();
        var removedDuringActive = store.SweepAbandonedSessions(cfg);
        Assert.Equal(0, removedDuringActive);
        Assert.True(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", handle.Record.BatchId)));

        handle.EndOperation();
        var removedAfterIdle = store.SweepAbandonedSessions(cfg);
        Assert.Equal(1, removedAfterIdle);
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", handle.Record.BatchId)));
        Assert.True(File.Exists(Path.Combine(foreignGrab, "foreign.bin")));
    }

    private static UploadSessionRecord GetRecord(UploadSessionStore store, PluginConfiguration cfg, string batchId)
    {
        Assert.True(store.TryGetOwnedHandle(cfg, batchId, "user:11111111111111111111111111111111", out var handle, out _, out _));
        return handle!.Record;
    }

    private (LibraryCatalogService Catalog, PluginConfiguration Config, string MoviesId, string ArabicId) BuildCatalog()
    {
        var folders = new List<VirtualFolderInfo>
        {
            new() { ItemId = "m1", Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_moviesDir] },
            new() { ItemId = "m2", Name = "Arabic Films", CollectionType = CollectionTypeOptions.movies, Locations = [_arabicDir] }
        };

        var libraryManager = LibraryCatalogServiceTests.FakeLibraryManagerProxy.Create(folders);
        var catalog = new LibraryCatalogService(libraryManager, new FilesystemTopologyService());
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };
        var all = catalog.GetAdminLocations(cfg, _ => { });
        var moviesId = all.First(d => d.LibraryName == "Movies").DestinationId;
        var arabicId = all.First(d => d.LibraryName == "Arabic Films").DestinationId;
        catalog.UpdateAllowedDestinations(cfg, [moviesId, arabicId], _ => { });
        return (catalog, cfg, moviesId, arabicId);
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int CreateHardLink(string oldPath, string newPath);
}
