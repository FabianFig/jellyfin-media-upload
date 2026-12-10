using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class AtomicCommitServiceTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _moviesDir;
    private readonly Guid _collectionId = Guid.NewGuid();

    public AtomicCommitServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "jf-mu-commit-" + Guid.NewGuid().ToString("N"));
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
    public async Task FinaliseAsync_AtomicSameMountRenameAndIdempotentReceiptRecovery_Succeeds()
    {
        var folders = CreateFolders();
        var discovered = new Dictionary<string, BaseItem?>(StringComparer.Ordinal);
        var refreshCalls = 0;
        var fullScans = 0;

        var libraryManager = DispatchProxyHelper.CreateLibraryManager(
            folders,
            p => discovered.GetValueOrDefault(p),
            () => false,
            () => Interlocked.Increment(ref fullScans));

        var provider = DispatchProxyHelper.CreateProviderManager((id, options) =>
        {
            Interlocked.Increment(ref refreshCalls);
            var folder = Path.Combine(_moviesDir, "الناصر صلاح الدين (1963)");
            var videoPath = Path.Combine(folder, "الناصر.صلاح.الدين.1963.mkv");
            var subPath = Path.Combine(folder, "الناصر.صلاح.الدين.1963.ar.forced.srt");
            Assert.Contains(videoPath, options.RefreshPaths);
            Assert.Contains(subPath, options.RefreshPaths);
            var movie = new Movie { Path = videoPath, SubtitleFiles = [subPath] };
            discovered[videoPath] = movie;
        });

        var (catalog, cfg, destId, store) = BuildServices(libraryManager);
        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(200),
            verificationPollInterval: TimeSpan.FromMilliseconds(20));

        var (batchId, handle) = CreateCompleteBatch(
            store,
            cfg,
            destId,
            "الناصر.صلاح.الدين.1963.mkv",
            "video-payload"u8.ToArray(),
            ("subs.ar.forced.srt", "subtitle-payload"u8.ToArray()));

        var res1 = await commit.FinaliseAsync(handle, cfg);
        Assert.True(res1.Ok, res1.Error);
        Assert.True(res1.Response!.FilesFinalised);
        Assert.Equal("Triggered", res1.Response.LibraryRefreshStatus);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(0, fullScans);

        var finalFolder = Path.Combine(_moviesDir, "الناصر صلاح الدين (1963)");
        Assert.Equal("video-payload", await File.ReadAllTextAsync(Path.Combine(finalFolder, "الناصر.صلاح.الدين.1963.mkv")));
        Assert.Equal("subtitle-payload", await File.ReadAllTextAsync(Path.Combine(finalFolder, "الناصر.صلاح.الدين.1963.ar.forced.srt")));
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId)));

        // Repeated Finalise call (lost response retry) or restart recovery returns identical receipt idempotently
        var resRetry = await commit.FinaliseAsync(handle, cfg);
        Assert.True(resRetry.Ok, resRetry.Error);
        Assert.Equal(res1.Response.DisplayDestination, resRetry.Response!.DisplayDestination);
        Assert.Equal(0, fullScans);

        var restartedStore = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.True(restartedStore.TryGetOwnedBatchOrReceipt(cfg, batchId, "user:11111111111111111111111111111111", out var h2, out var rcpt2, out _, out _));
        Assert.Null(h2);
        Assert.NotNull(rcpt2);
        Assert.True(rcpt2!.Outcome.FilesFinalised);
    }

    [Theory]
    [InlineData("AfterPreparingPersisted", "Uploading")]
    [InlineData("BeforePreparingFileMove", "Uploading")]
    [InlineData("BeforePreparedPersisted", "Uploading")]
    [InlineData("AfterPublishingPersistedBeforeRename", "Prepared")]
    public async Task FaultInjection_CrashBeforePublication_RecoversCleanlyAndFinalisesWithoutDataLoss(
        string faultStage,
        string expectedRecoveredState)
    {
        var folders = CreateFolders();
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var (catalog, cfg, destId, store1) = BuildServices(libraryManager);

        var commitFaulty = new AtomicCommitService(
            store1,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            faultHook: (stage, _) =>
            {
                if (string.Equals(stage, faultStage, StringComparison.Ordinal))
                {
                    throw new SimulatedProcessCrashException();
                }
            },
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(30),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var (batchId, handle1) = CreateCompleteBatch(
            store1,
            cfg,
            destId,
            "Crash.Boundary.2025.mkv",
            "crash-safe-video"u8.ToArray(),
            ("Crash.Boundary.2025.en.srt", "crash-safe-sub"u8.ToArray()));

        await Assert.ThrowsAsync<SimulatedProcessCrashException>(() => commitFaulty.FinaliseAsync(handle1, cfg));

        // Simulate abrupt process restart with fresh UploadSessionStore reading only disk artifacts
        var store2 = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.True(store2.TryGetOwnedHandle(cfg, batchId, "user:11111111111111111111111111111111", out var handle2, out _, out var err), err);
        Assert.Equal(expectedRecoveredState, handle2!.Record.State);

        var commitHealthy = new AtomicCommitService(
            store2,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(30),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var res = await commitHealthy.FinaliseAsync(handle2, cfg);
        Assert.True(res.Ok, res.Error);
        Assert.True(res.Response!.FilesFinalised);

        var pubDir = Path.Combine(_moviesDir, "Crash Boundary (2025)");
        Assert.Equal("crash-safe-video", await File.ReadAllTextAsync(Path.Combine(pubDir, "Crash.Boundary.2025.mkv")));
        Assert.Equal("crash-safe-sub", await File.ReadAllTextAsync(Path.Combine(pubDir, "Crash.Boundary.2025.en.srt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FaultInjection_CrashAfterPublishBeforeReceipt_RecoversAsCompletedReceiptNeverFailed(bool reconcileBeforeRestart)
    {
        var folders = CreateFolders();
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var (catalog, cfg, destId, store1) = BuildServices(libraryManager);

        var commitFaulty = new AtomicCommitService(
            store1,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            faultHook: (stage, _) =>
            {
                if (stage == "AfterPublishBeforeReceipt")
                {
                    throw new SimulatedProcessCrashException();
                }
            },
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(20),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var (batchId, handle1) = CreateCompleteBatch(
            store1,
            cfg,
            destId,
            "Post.Publish.Crash.2025.mkv",
            "published-video-bytes"u8.ToArray());

        await Assert.ThrowsAsync<SimulatedProcessCrashException>(() => commitFaulty.FinaliseAsync(handle1, cfg));
        Assert.True(File.Exists(Path.Combine(_moviesDir, "Post Publish Crash (2025)", "Post.Publish.Crash.2025.mkv")));

        catalog.UpdateAllowedDestinations(cfg, []);
        if (reconcileBeforeRestart)
        {
            using var healthy = new AtomicCommitService(store1, catalog, libraryManager, provider,
                DispatchProxyHelper.CreateDirectoryService(), NullLogger<AtomicCommitService>.Instance);
            Assert.True((await healthy.FinaliseAsync(handle1, cfg)).Ok);
        }

        // On restart, UploadSessionStore verifies inode match in root, writes durable receipt, cleans staging!
        var store2 = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.True(store2.TryGetOwnedBatchOrReceipt(cfg, batchId, "user:11111111111111111111111111111111", out var handle2, out var receipt, out _, out var err), err);
        Assert.Null(handle2);
        Assert.NotNull(receipt);
        Assert.True(receipt!.Outcome.FilesFinalised);
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId)));
    }

    [Fact]
    public async Task FaultInjection_PreparingAndRollbackFailure_PreservesSurvivingStagingDataWithoutDeleting()
    {
        var folders = CreateFolders();
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var (catalog, cfg, destId, store) = BuildServices(libraryManager);

        var fileMoves = 0;
        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            faultHook: (stage, _) =>
            {
                if (stage == "BeforePreparingFileMove" && Interlocked.Increment(ref fileMoves) == 2)
                {
                    throw new IOException("Simulated second file move failure");
                }

                if (stage == "DuringPreparingRollback")
                {
                    throw new IOException("Simulated rollback IO failure");
                }
            });

        var (batchId, handle) = CreateCompleteBatch(
            store,
            cfg,
            destId,
            "Rollback.Fail.2025.mkv",
            "keep-video-safe"u8.ToArray(),
            ("Rollback.Fail.2025.en.srt", "keep-sub-safe"u8.ToArray()));

        var outcome = await commit.FinaliseAsync(handle, cfg);
        Assert.False(outcome.Ok);
        Assert.Equal("Failed", handle.Record.State);

        var batchDir = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId);
        Assert.True(Directory.Exists(batchDir));
        Assert.True(File.Exists(Path.Combine(batchDir, "staged", "Rollback Fail (2025)", "Rollback.Fail.2025.mkv")));
        Assert.True(File.Exists(Path.Combine(batchDir, "files", "f1.part")));
    }

    [Fact]
    public async Task FinaliseAsync_EmptyExistingDirectory_RefusesOverwriteAndSupportsPreparedRenameRetry()
    {
        var existingEmptyDir = Path.Combine(_moviesDir, "Collision Test (2025)");
        Directory.CreateDirectory(existingEmptyDir);

        var folders = CreateFolders();
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var (catalog, cfg, destId, store) = BuildServices(libraryManager);

        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(20),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        // Inject race by creating empty collision dir right BEFORE renameat2 (after Uploading check passed!)
        Directory.Delete(existingEmptyDir);
        var racingCommit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            faultHook: (stage, _) =>
            {
                if (stage == "AfterPublishingPersistedBeforeRename")
                {
                    Directory.CreateDirectory(existingEmptyDir);
                }
            },
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(20),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var (batchId, handle) = CreateCompleteBatch(
            store,
            cfg,
            destId,
            "Collision.Test.2025.mkv",
            "precious-video-data"u8.ToArray());

        var conflict = await racingCommit.FinaliseAsync(handle, cfg);
        Assert.False(conflict.Ok);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal("Prepared", handle.Record.State);
        Assert.Empty(Directory.GetFileSystemEntries(existingEmptyDir));

        // Retry Finalise on the Prepared batch with a non-conflicting replacement folder name (zero re-upload!)
        var renamed = await commit.FinaliseAsync(handle, cfg, new FinaliseUploadRequest { FolderName = "Collision Test Alt (2025)" });
        Assert.True(renamed.Ok, renamed.Error);
        Assert.True(File.Exists(Path.Combine(_moviesDir, "Collision Test Alt (2025)", "Collision.Test.2025.mkv")));
        Assert.Equal("precious-video-data", await File.ReadAllTextAsync(Path.Combine(_moviesDir, "Collision Test Alt (2025)", "Collision.Test.2025.mkv")));
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId)));
    }

    [Fact]
    public async Task FinaliseAsync_UnsupportedRenameAt2_FailsClosedAndPreservesPreparedStaging()
    {
        var folders = CreateFolders();
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(folders, _ => null);
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var noRenameAt2Fs = new UnsupportedRenameNoReplaceFs(LinuxNativeFs.Instance);
        var (catalog, cfg, destId, store) = BuildServices(libraryManager, noRenameAt2Fs);

        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            noRenameAt2Fs,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(20),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var (batchId, handle) = CreateCompleteBatch(store, cfg, destId, "Enosys.Test.2025.mkv", "keep-me"u8.ToArray(), linuxFs: noRenameAt2Fs);
        var res = await commit.FinaliseAsync(handle, cfg);

        Assert.False(res.Ok);
        Assert.Equal(500, res.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, "Enosys Test (2025)")));
        Assert.True(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batchId)));
    }

    [Fact]
    public async Task M2_M4_DestinationRevocationRefused_AndFallbackScansAreCoalescedOnMissedDiscovery()
    {
        var folders = CreateFolders();
        var scanCount = 0;
        var libraryManager = DispatchProxyHelper.CreateLibraryManager(
            folders,
            _ => null,
            () => false,
            () => Interlocked.Increment(ref scanCount));
        var provider = DispatchProxyHelper.CreateProviderManager((_, _) => { });
        var (catalog, cfg, destId, store) = BuildServices(libraryManager);

        var commit = new AtomicCommitService(
            store,
            catalog,
            libraryManager,
            provider,
            DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance,
            targetedVerificationTimeout: TimeSpan.FromMilliseconds(25),
            verificationPollInterval: TimeSpan.FromMilliseconds(10));

        var (b1, h1) = CreateCompleteBatch(store, cfg, destId, "Revoke.Later.2025.mkv", "aaa"u8.ToArray());
        var (_, h2) = CreateCompleteBatch(store, cfg, destId, "Scan.Two.2025.mkv", "bbb"u8.ToArray());

        // Revoke destination cleanly -> Finalise blocked with 409 preserving staged b1!
        catalog.UpdateAllowedDestinations(cfg, [], _ => { });
        var blocked = await commit.FinaliseAsync(h1, cfg);
        Assert.False(blocked.Ok);
        Assert.Equal(409, blocked.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", b1)));

        // Re-enable and publish both concurrently without discovery -> fallback scans coalesce to 1!
        catalog.UpdateAllowedDestinations(cfg, [destId], _ => { });
        var r1 = await commit.FinaliseAsync(h1, cfg);
        var r2 = await commit.FinaliseAsync(h2, cfg);

        Assert.True(r1.Ok, r1.Error);
        Assert.True(r2.Ok, r2.Error);
        Assert.Equal("Queued", r1.Response!.LibraryRefreshStatus);
        Assert.Equal(1, scanCount);
    }

    private List<VirtualFolderInfo> CreateFolders()
    {
        return
        [
            new VirtualFolderInfo
            {
                ItemId = _collectionId.ToString("N"),
                Name = "Movies",
                CollectionType = CollectionTypeOptions.movies,
                Locations = [_moviesDir]
            }
        ];
    }

    private (LibraryCatalogService Catalog, PluginConfiguration Cfg, string DestId, UploadSessionStore Store) BuildServices(
        ILibraryManager libraryManager,
        ILinuxFs? linuxFs = null)
    {
        var fs = linuxFs ?? LinuxNativeFs.Instance;
        var catalog = new LibraryCatalogService(libraryManager, new FilesystemTopologyService(fs));
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };
        var destId = catalog.GetAdminLocations(cfg, _ => { }).Single().DestinationId;
        catalog.UpdateAllowedDestinations(cfg, [destId], _ => { });
        var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance, fs);
        return (catalog, cfg, destId, store);
    }

    [Fact]
    public async Task Integrity_AlteredMiddleWithIdenticalSizeHeadAndTail_IsNeverPublished()
    {
        var manager = DispatchProxyHelper.CreateLibraryManager(CreateFolders(), _ => null);
        var (catalog, cfg, dest, store) = BuildServices(manager);
        var data = new byte[256 * 1024];
        new Random(42).NextBytes(data);
        var (batch, handle) = CreateCompleteBatch(store, cfg, dest, "Integrity.2026.mkv", data);
        var part = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batch, "files", "f0.part");
        data[data.Length / 2] ^= 0xff;
        await File.WriteAllBytesAsync(part, data);
        Assert.Throws<InvalidDataException>(() => store.ReadChunkChecksums(handle, handle.Record.Files[0], 0, 10));
        using var commit = new AtomicCommitService(store, catalog, manager,
            DispatchProxyHelper.CreateProviderManager((_, _) => { }), DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance);
        var outcome = await commit.FinaliseAsync(handle, cfg);
        Assert.False(outcome.Ok);
        Assert.True(File.Exists(part));
        Assert.False(Directory.Exists(Path.Combine(_moviesDir, "Integrity (2026)")));
    }

    [Fact]
    public async Task ReceiptWriteFailure_KeepsDurableJournalAndRecoversPublishedSuccess()
    {
        var manager = DispatchProxyHelper.CreateLibraryManager(CreateFolders(), _ => null);
        var (catalog, cfg, dest, original) = BuildServices(manager);
        _ = original;
        var fs = new UnsupportedRenameNoReplaceFs(LinuxNativeFs.Instance, failReceiptOnly: true);
        using var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance, fs);
        var (batch, handle) = CreateCompleteBatch(store, cfg, dest, "Receipt.2026.mkv", "payload"u8.ToArray(), linuxFs: fs);
        cfg.TriggerTargetedRefresh = false;
        using var commit = new AtomicCommitService(store, catalog, manager,
            DispatchProxyHelper.CreateProviderManager((_, _) => { }), DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance, fs);
        Assert.True((await commit.FinaliseAsync(handle, cfg)).Ok);
        var journal = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", batch, "session.json");
        Assert.True(File.Exists(journal));
        store.SweepAbandonedSessions(cfg);
        Assert.True(File.Exists(journal));
        using var unavailableReceiptStore = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance, fs);
        Assert.True(unavailableReceiptStore.TryGetOwnedBatchOrReceipt(cfg, batch, "user:11111111111111111111111111111111", out var pending, out var unavailableReceipt, out _, out _));
        Assert.Null(unavailableReceipt);
        Assert.Equal("Completed", pending!.Record.State);
        using var recovered = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        Assert.True(recovered.TryGetOwnedBatchOrReceipt(cfg, batch, "user:11111111111111111111111111111111", out _, out var receipt, out _, out _));
        Assert.True(receipt!.Outcome.FilesFinalised);
    }

    [Fact]
    public async Task CompletionHistory_DoesNotExpireWithSessionTtl()
    {
        var manager = DispatchProxyHelper.CreateLibraryManager(CreateFolders(), _ => null);
        var (catalog, cfg, dest, store) = BuildServices(manager);
        cfg.TriggerTargetedRefresh = false;
        var (batch, handle) = CreateCompleteBatch(store, cfg, dest, "Permanent.2026.mkv", "content"u8.ToArray());
        using var commit = new AtomicCommitService(store, catalog, manager,
            DispatchProxyHelper.CreateProviderManager((_, _) => { }), DispatchProxyHelper.CreateDirectoryService(),
            NullLogger<AtomicCommitService>.Instance);
        Assert.True((await commit.FinaliseAsync(handle, cfg)).Ok);
        Assert.True(store.TryGetOwnedBatchOrReceipt(cfg, batch, handle.Record.OwnerKey, out _, out var receipt, out _, out _));
        receipt!.ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-30);
        var receiptPath = Path.Combine(_moviesDir, ".grab", "jellyfin-media-upload", ".receipts", batch + ".json");
        await File.WriteAllTextAsync(receiptPath, System.Text.Json.JsonSerializer.Serialize(receipt));
        using var recovered = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance);
        recovered.SweepAbandonedSessions(cfg);
        Assert.True(recovered.TryGetOwnedBatchOrReceipt(cfg, batch, handle.Record.OwnerKey, out _, out var preserved, out _, out _));
        Assert.True(preserved!.Outcome.FilesFinalised);
        Assert.True(File.Exists(receiptPath));
    }

    private (string BatchId, UploadSessionStore.SessionHandle Handle) CreateCompleteBatch(
        UploadSessionStore store,
        PluginConfiguration cfg,
        string destId,
        string videoName,
        byte[] videoBytes,
        (string Name, byte[] Bytes)? subtitle = null,
        ILinuxFs? linuxFs = null)
    {
        var fs = linuxFs ?? LinuxNativeFs.Instance;
        var inputs = new List<PlanFileInput>
        {
            new() { ClientKey = "v0", FileName = videoName, SizeBytes = videoBytes.LongLength, Fingerprint = Convert.ToHexString(SHA256.HashData(videoBytes)) }
        };
        if (subtitle.HasValue)
        {
            inputs.Add(new PlanFileInput
            {
                ClientKey = "s0",
                FileName = subtitle.Value.Name,
                SizeBytes = subtitle.Value.Bytes.LongLength,
                Fingerprint = Convert.ToHexString(SHA256.HashData(subtitle.Value.Bytes))
            });
        }

        var created = store.CreateSession("user:11111111111111111111111111111111", new PlanUploadRequest { DestinationId = destId, Files = inputs }, cfg);
        Assert.True(created.Ok, created.Error);
        var batchId = created.Session!.BatchId;
        Assert.True(store.TryGetOwnedHandle(cfg, batchId, "user:11111111111111111111111111111111", out var handle, out _, out _));

        using var ctx = store.OpenPinnedBatchContext(handle!.Record, openFilesDir: true);
        WriteSingleChunk(fs, store, ctx, handle.Record, handle.Record.Files[0], videoBytes);
        if (subtitle.HasValue)
        {
            WriteSingleChunk(fs, store, ctx, handle.Record, handle.Record.Files[1], subtitle.Value.Bytes);
        }

        return (batchId, handle);
    }

    private static void WriteSingleChunk(
        ILinuxFs fs,
        UploadSessionStore store,
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord rec,
        SessionFileRecord file,
        byte[] data)
    {
        var partPath = Path.Combine(rec.LibraryLocationPath, ".grab", "jellyfin-media-upload", rec.BatchId, "files", file.PartFileName);
        File.WriteAllBytes(partPath, data);
        file.CommittedBytes = data.LongLength;
        store.PersistCommittedChunkState(ctx, rec, file, 0, SHA256.HashData(data));
    }

    private sealed class SimulatedProcessCrashException : Exception
    {
        public SimulatedProcessCrashException()
            : base("Simulated process termination boundary.")
        {
        }
    }

    private sealed class UnsupportedRenameNoReplaceFs : ILinuxFs
    {
        private readonly ILinuxFs _inner;

        private readonly bool _failReceiptOnly;
        public UnsupportedRenameNoReplaceFs(ILinuxFs inner, bool failReceiptOnly = false)
        {
            _inner = inner;
            _failReceiptOnly = failReceiptOnly;
        }

        public void EnsureSupported() => _inner.EnsureSupported();
        public uint GetEffectiveUid() => _inner.GetEffectiveUid();
        public PinnedDirectory OpenPinnedRoot(string normalizedRootPath) => _inner.OpenPinnedRoot(normalizedRootPath);
        public PinnedDirectory OpenChildDirectory(PinnedDirectory root, SafeFileHandle parentFd, IReadOnlyList<string> relativeSegments, bool createIfMissing = false, uint createMode = 0x1C0, bool requireOwnedByCurrentUid = true)
            => _inner.OpenChildDirectory(root, parentFd, relativeSegments, createIfMissing, createMode, requireOwnedByCurrentUid);
        public LinuxNativeFs.OpenedFile OpenExistingRegularFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, bool readWrite, uint expectedUid)
            => _inner.OpenExistingRegularFile(root, parentFd, fileName, readWrite, expectedUid);
        public SafeFileHandle CreateExclusiveFile(SafeFileHandle parentFd, string fileName, uint mode = 0x180)
            => _inner.CreateExclusiveFile(parentFd, fileName, mode);
        public void WriteAtomicFile(SafeFileHandle parentFd, string targetFileName, ReadOnlySpan<byte> utf8Bytes, uint mode = 0x180, bool allowOverwrite = true, string tempPrefix = ".tmp")
        {
            if (_failReceiptOnly && tempPrefix == ".rcpt") throw new IOException("Injected receipt persistence failure");
            _inner.WriteAtomicFile(parentFd, targetFileName, utf8Bytes, mode, allowOverwrite, tempPrefix);
        }
        public string ReadBoundedTextFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, int maxBytes, uint expectedUid)
            => _inner.ReadBoundedTextFile(root, parentFd, fileName, maxBytes, expectedUid);
        public IReadOnlyList<LinuxNativeFs.DirectoryEntryInfo> EnumerateEntries(SafeFileHandle dirFd) => _inner.EnumerateEntries(dirFd);
        public void RenameOverwrite(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
            => _inner.RenameOverwrite(oldParentFd, oldName, newParentFd, newName);
        public void DeleteValidatedFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, uint expectedUid)
            => _inner.DeleteValidatedFile(root, parentFd, fileName, expectedUid);
        public void DeleteValidatedTree(PinnedDirectory root, SafeFileHandle parentFd, string dirName, uint expectedUid)
            => _inner.DeleteValidatedTree(root, parentFd, dirName, expectedUid);
        public LinuxNativeFs.NativeStatx StatHandle(SafeFileHandle handle) => _inner.StatHandle(handle);
        public LinuxNativeFs.NativeStatx? StatChildNoFollow(SafeFileHandle parentFd, string name) => _inner.StatChildNoFollow(parentFd, name);
        public LinuxNativeFs.NativeFsStats GetFilesystemStats(SafeFileHandle dirFd) => _inner.GetFilesystemStats(dirFd);
        public (bool Writable, string? ErrorReason) ProbeWritable(PinnedDirectory root) => _inner.ProbeWritable(root);
        public void SetMode(SafeFileHandle handle, uint mode) => _inner.SetMode(handle, mode);
        public void Truncate(SafeFileHandle handle, long length) => _inner.Truncate(handle, length);
        public void FlushData(SafeFileHandle handle) => _inner.FlushData(handle);
        public void SyncDescriptor(SafeFileHandle handle) => _inner.SyncDescriptor(handle);

        public void RenameNoReplace(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
        {
            // Allow intra-staging file moves (oldName ending in .part), fail publication RENAME_NOREPLACE!
            if (!_failReceiptOnly && !oldName.EndsWith(".part", StringComparison.Ordinal))
            {
                throw new LinuxNativeFs.UnsupportedNativeOperationException("Simulated ENOSYS for RENAME_NOREPLACE.");
            }

            _inner.RenameNoReplace(oldParentFd, oldName, newParentFd, newName);
        }
    }

    public static class DispatchProxyHelper
    {
        public static ILibraryManager CreateLibraryManager(
            List<VirtualFolderInfo> folders,
            Func<string, BaseItem?> findByPath,
            Func<bool>? isScanRunning = null,
            Action? onQueueLibraryScan = null,
            Func<Guid, BaseItem?>? getItemById = null)
        {
            var proxy = DispatchProxy.Create<ILibraryManager, LibraryManagerProxy>();
            var impl = (LibraryManagerProxy)(object)proxy;
            impl.Folders = folders;
            impl.FindByPathFunc = findByPath;
            impl.IsScanRunningFunc = isScanRunning ?? (() => false);
            impl.QueueLibraryScanAction = onQueueLibraryScan ?? (() => { });
            impl.GetItemByIdFunc = getItemById ?? (_ => null);
            return proxy;
        }

        public static IProviderManager CreateProviderManager(Action<Guid, MetadataRefreshOptions> onRefresh)
        {
            var proxy = DispatchProxy.Create<IProviderManager, ProviderManagerProxy>();
            ((ProviderManagerProxy)(object)proxy).OnQueueRefresh = onRefresh;
            return proxy;
        }

        public static IDirectoryService CreateDirectoryService()
        {
            return DispatchProxy.Create<IDirectoryService, DirectoryServiceProxy>();
        }

        private class LibraryManagerProxy : DispatchProxy
        {
            public List<VirtualFolderInfo> Folders { get; set; } = new();
            public Func<string, BaseItem?> FindByPathFunc { get; set; } = _ => null;
            public Func<bool> IsScanRunningFunc { get; set; } = () => false;
            public Action QueueLibraryScanAction { get; set; } = () => { };
            public Func<Guid, BaseItem?> GetItemByIdFunc { get; set; } = _ => null;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                return targetMethod?.Name switch
                {
                    nameof(ILibraryManager.GetVirtualFolders) => Folders,
                    nameof(ILibraryManager.FindByPath) => FindByPathFunc((string)args![0]!),
                    nameof(ILibraryManager.GetItemById) => GetItemByIdFunc((Guid)args![0]!),
                    "get_" + nameof(ILibraryManager.IsScanRunning) => IsScanRunningFunc(),
                    nameof(ILibraryManager.QueueLibraryScan) => InvokeScan(),
                    _ => null
                };
            }

            private object? InvokeScan()
            {
                QueueLibraryScanAction();
                return null;
            }
        }

        private class ProviderManagerProxy : DispatchProxy
        {
            public Action<Guid, MetadataRefreshOptions> OnQueueRefresh { get; set; } = (_, _) => { };

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod?.Name == nameof(IProviderManager.QueueRefresh))
                {
                    OnQueueRefresh((Guid)args![0]!, (MetadataRefreshOptions)args[1]!);
                    return null;
                }

                return null;
            }
        }

        private class DirectoryServiceProxy : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
        }
    }
}
