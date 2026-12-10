using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Executes crash-safe multi-stage finalisation using pinned Linux descriptors,
/// durable commit state transitions, non-overwriting atomic publication (<c>renameat2(..., RENAME_NOREPLACE)</c>),
/// completion receipt persistence, and verified collection-folder refresh with coalesced fallback scanning.
/// </summary>
public sealed class AtomicCommitService : IDisposable
{
    private const string StagedDirectoryName = "staged";
    private const string FilesDirectoryName = "files";

    private static readonly TimeSpan DefaultTargetedVerificationTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan DefaultVerificationPollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan FallbackCoalesceWindow = TimeSpan.FromSeconds(10);

    private readonly UploadSessionStore _sessionStore;
    private readonly LibraryCatalogService _catalogService;
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly Func<IDirectoryService> _directoryServiceFactory;
    private readonly ILogger<AtomicCommitService> _logger;
    private readonly ILinuxFs _linuxFs;
    private readonly Action<string, UploadSessionRecord>? _faultHook;
    private readonly TimeSpan _targetedVerificationTimeout;
    private readonly TimeSpan _verificationPollInterval;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _fallbackSync = new();
    private DateTimeOffset _lastFallbackScanQueuedUtc = DateTimeOffset.MinValue;
    private int _fallbackScanPending;

    /// <summary>
    /// Initializes a new instance of the <see cref="AtomicCommitService"/> class.
    /// </summary>
    /// <param name="sessionStore">Persistent upload session store.</param>
    /// <param name="catalogService">Library catalog service.</param>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="providerManager">Jellyfin metadata/provider manager.</param>
    /// <param name="directoryService">Jellyfin directory service.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="linuxFs">Optional Linux native filesystem implementation.</param>
    /// <param name="faultHook">Optional internal test seam invoked around finalisation state transitions.</param>
    /// <param name="targetedVerificationTimeout">Optional override for targeted refresh verification wait window.</param>
    /// <param name="verificationPollInterval">Optional override for verification poll interval.</param>
    /// <param name="fileSystem">Host filesystem for fresh per-refresh directory caches.</param>
    public AtomicCommitService(
        UploadSessionStore sessionStore,
        LibraryCatalogService catalogService,
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IDirectoryService directoryService,
        ILogger<AtomicCommitService> logger,
        ILinuxFs? linuxFs = null,
        Action<string, UploadSessionRecord>? faultHook = null,
        TimeSpan? targetedVerificationTimeout = null,
        TimeSpan? verificationPollInterval = null,
        IFileSystem? fileSystem = null)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _providerManager = providerManager ?? throw new ArgumentNullException(nameof(providerManager));
        ArgumentNullException.ThrowIfNull(directoryService);
        _directoryServiceFactory = fileSystem is null ? () => directoryService : () => new DirectoryService(fileSystem);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _linuxFs = linuxFs ?? LinuxNativeFs.Instance;
        _faultHook = faultHook;
        _targetedVerificationTimeout = targetedVerificationTimeout ?? DefaultTargetedVerificationTimeout;
        _verificationPollInterval = verificationPollInterval ?? DefaultVerificationPollInterval;
    }

    /// <summary>
    /// Gets the count of full fallback scans queued across this service lifetime (diagnostic metric).
    /// </summary>
    public int FallbackScanQueueCount { get; private set; }

    /// <summary>
    /// Finalises a completed upload batch into its approved movie library destination without overwriting existing folders.
    /// </summary>
    /// <param name="handle">Owned upload session handle.</param>
    /// <param name="configuration">Current plugin configuration.</param>
    /// <param name="request">Optional finalisation override (such as resolving an <c>EEXIST</c> folder conflict).</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    /// <returns>Outcome indicating completion, conflict, or sanitized error.</returns>
    public async Task<FinaliseOutcome> FinaliseAsync(
        UploadSessionStore.SessionHandle handle,
        PluginConfiguration configuration,
        FinaliseUploadRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(configuration);

        _linuxFs.EnsureSupported();

        if (_sessionStore.TryGetOwnedBatchOrReceipt(
                configuration,
                handle.Record.BatchId,
                handle.Record.OwnerKey,
                out _,
                out var fastReceipt,
                out _,
                out _)
            && fastReceipt is not null)
        {
            return FinaliseOutcome.Success(fastReceipt.Outcome);
        }

        handle.BeginOperation();
        try
        {
            var acquiredLocks = new List<SemaphoreSlim>(handle.OrderedFileLocks.Count);
            try
            {
                foreach (var sem in handle.OrderedFileLocks)
                {
                    await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                    acquiredLocks.Add(sem);
                }

                await handle.SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_sessionStore.TryGetOwnedBatchOrReceipt(
                            configuration,
                            handle.Record.BatchId,
                            handle.Record.OwnerKey,
                            out _,
                            out var receipt,
                            out _,
                            out _)
                        && receipt is not null)
                    {
                        return FinaliseOutcome.Success(receipt.Outcome);
                    }

                    var record = handle.Record;
                    if (record.State is "Cancelling" or "Cancelled")
                    {
                        return FinaliseOutcome.Fail(409, "Upload session was cancelled.");
                    }

                    if (record.State == "Completed")
                    {
                        return FinaliseOutcome.Success(BuildFallbackCompletedOutcome(record, "Upload completed earlier."));
                    }

                    if (record.State == "Failed")
                    {
                        return FinaliseOutcome.Fail(409, record.LastError ?? "Session encountered a finalisation failure and preserved staged files; cancel to discard.");
                    }

                    var requestedFolderName = request?.FolderName?.Trim();
                    if (!string.IsNullOrEmpty(requestedFolderName))
                    {
                        if (!PathSecurityGuard.TryValidateSafeSegment(requestedFolderName, out var segErr))
                        {
                            return FinaliseOutcome.Fail(400, segErr);
                        }

                        if (requestedFolderName.Length > MovieNamingPlanner.MaxRequestFieldLength)
                        {
                            return FinaliseOutcome.Fail(400, "Destination folder name exceeds maximum length.");
                        }
                    }

                    using var ctx = _sessionStore.OpenPinnedBatchContext(record, openFilesDir: false);
                    var euid = _linuxFs.GetEffectiveUid();
                    // Revocation blocks future publication, but never hides an existing publication.
                    if (record.State == "Publishing" && VerifyPublishedDirectoryMatches(ctx.Root, record, euid))
                    {
                        return ReconcileInterruptedPublishing(ctx, handle, record, configuration, euid)!;
                    }

                    if (!_catalogService.TryResolveWritableDestination(configuration, record.DestinationId, out _, out var destErr))
                    {
                        return FinaliseOutcome.Fail(409, destErr);
                    }

                    var fsStats = _linuxFs.GetFilesystemStats(ctx.Root.Handle);
                    if (fsStats.IsReadOnly)
                    {
                        return FinaliseOutcome.Fail(409, "Destination storage became read-only during finalisation.");
                    }

                    if (record.State == "Uploading")
                    {
                        if (record.Files.Any(f => f.CommittedBytes != f.TotalBytes))
                        {
                            return FinaliseOutcome.Fail(400, "All chunks must be completely uploaded before finalising.");
                        }

                        if (!string.IsNullOrEmpty(requestedFolderName)
                            && !string.Equals(requestedFolderName, record.TargetFolderName, StringComparison.Ordinal))
                        {
                            if (_linuxFs.StatChildNoFollow(ctx.Root.Handle, requestedFolderName) is not null)
                            {
                                return FinaliseOutcome.Fail(
                                    409,
                                    $"Destination folder '{requestedFolderName}' already exists in '{record.DestinationName}'. Rename the destination folder or cancel.");
                            }

                            record.TargetFolderName = requestedFolderName;
                            record.LastActivityUtc = DateTimeOffset.UtcNow;
                        }

                        if (_linuxFs.StatChildNoFollow(ctx.Root.Handle, record.TargetFolderName) is not null)
                        {
                            return FinaliseOutcome.Fail(
                                409,
                                $"Destination folder '{record.TargetFolderName}' already exists in '{record.DestinationName}'. Rename the destination folder or cancel.");
                        }

                        var prepError = PrepareStagedDirectory(ctx, record, euid);
                        if (prepError is not null)
                        {
                            return prepError;
                        }
                    }

                    if (record.State == "Publishing")
                    {
                        var pubRecovery = ReconcileInterruptedPublishing(ctx, handle, record, configuration, euid);
                        if (pubRecovery is not null)
                        {
                            return pubRecovery;
                        }
                    }

                    if (record.State != "Prepared")
                    {
                        return FinaliseOutcome.Fail(409, $"Upload session state '{record.State}' cannot be published.");
                    }

                    if (!string.IsNullOrEmpty(requestedFolderName)
                        && !string.Equals(requestedFolderName, record.TargetFolderName, StringComparison.Ordinal))
                    {
                        var renameErr = RenamePreparedFolder(ctx, record, requestedFolderName);
                        if (renameErr is not null)
                        {
                            return renameErr;
                        }
                    }

                    if (!PublishPreparedFolder(ctx, record, out var publishFailure))
                    {
                        return publishFailure!;
                    }

                    // Movie is now durably published inside the authorized library directory.
                    // Never mark a published upload as failed if downstream receipt, cleanup, or refresh hits an error.
                    _faultHook?.Invoke("AfterPublishBeforeReceipt", record);

                    var (refreshStatus, refreshMessage) = await TriggerAndVerifyLibraryRefreshAsync(record, configuration, cancellationToken).ConfigureAwait(false);
                    var outcome = new FinaliseSessionResponse
                    {
                        FilesFinalised = true,
                        DisplayDestination = $"{record.DestinationName} / {record.TargetFolderName}",
                        FinalisedFiles = record.Files.Select(f => f.TargetFileName).ToList(),
                        LibraryRefreshStatus = refreshStatus,
                        LibraryRefreshMessage = refreshMessage
                    };

                    var receiptPersisted = false;
                    try
                    {
                        _sessionStore.PersistCompletionReceipt(ctx.Root, record, outcome, configuration.SessionTtlHours);
                        receiptPersisted = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        _logger.LogError(ex, "[MediaUpload] Failed persisting completion receipt for published batch {BatchId}.", record.BatchId);
                    }

                    record.State = "Completed";
                    record.LastError = null;
                    record.LastActivityUtc = DateTimeOffset.UtcNow;
                    try
                    {
                        UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        _logger.LogWarning(ex, "[MediaUpload] Failed persisting Completed marker before cleanup for batch {BatchId}.", record.BatchId);
                    }

                    _faultHook?.Invoke("AfterReceiptBeforeCleanup", record);

                    // Dispose ctx BEFORE deleting batchDir so open directory FDs close cleanly.
                    ctx.Dispose();
                    if (receiptPersisted)
                    {
                        _sessionStore.DeleteBatchArtifacts(handle);
                    }

                    _logger.LogInformation(
                        "[MediaUpload] Finalised batch {BatchId} ({FileCount} files, nonce {Nonce}). Refresh status: {RefreshStatus}",
                        record.BatchId,
                        record.Files.Count,
                        record.CommitNonce,
                        refreshStatus);

                    return FinaliseOutcome.Success(outcome);
                }
                finally
                {
                    handle.SyncLock.Release();
                }
            }
            finally
            {
                for (var i = acquiredLocks.Count - 1; i >= 0; i--)
                {
                    acquiredLocks[i].Release();
                }
            }
        }
        finally
        {
            handle.EndOperation();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private FinaliseOutcome? PrepareStagedDirectory(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord record,
        uint euid)
    {
        var movedFiles = new List<SessionFileRecord>(record.Files.Count);
        record.CommitNonce = Guid.NewGuid().ToString("N");
        record.PreparedFolderName = record.TargetFolderName;
        record.State = "Preparing";
        record.LastError = null;
        record.LastActivityUtc = DateTimeOffset.UtcNow;
        UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);

        _faultHook?.Invoke("AfterPreparingPersisted", record);

        try
        {
            using var filesDir = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [FilesDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: true, createMode: 0x1C0, requireOwnedByCurrentUid: true);
            using var stagedMovie = _linuxFs.OpenChildDirectory(ctx.Root, stagedParent.Handle, [string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName], createIfMissing: true, createMode: 0x1ED, requireOwnedByCurrentUid: true);

            record.StagedDirectoryInode = stagedMovie.Stat.Inode;

            foreach (var file in record.Files)
            {
                if (!PathSecurityGuard.TryValidateSafeSegment(file.TargetFileName, out _))
                {
                    throw new InvalidDataException("Invalid planned target filename.");
                }

                using (var partFile = _linuxFs.OpenExistingRegularFile(ctx.Root, filesDir.Handle, file.PartFileName, readWrite: false, euid))
                {
                    if (partFile.Stat.Size != file.TotalBytes)
                    {
                        throw new InvalidDataException("Staged partial file size does not match declared batch size.");
                    }

                    using (var stream = new FileStream(partFile.Handle, FileAccess.Read))
                    {
                        var actual = Convert.ToHexString(SHA256.HashData(stream));
                        if (!string.Equals(actual, file.Fingerprint, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("Full-file checksum mismatch; reselect original content or discard this batch.");
                        }
                    }

                    file.StagedInode = partFile.Stat.Inode;
                }

                _faultHook?.Invoke("BeforePreparingFileMove", record);
                _linuxFs.RenameNoReplace(filesDir.Handle, file.PartFileName, stagedMovie.Handle, file.TargetFileName);
                movedFiles.Add(file);

                using (var stagedFile = _linuxFs.OpenExistingRegularFile(ctx.Root, stagedMovie.Handle, file.TargetFileName, readWrite: false, euid))
                {
                    _linuxFs.SetMode(stagedFile.Handle, 0x1A4); // 0644 for published media readability
                    _linuxFs.FlushData(stagedFile.Handle);
                }
            }

            _linuxFs.SyncDescriptor(stagedMovie.Handle);
            _linuxFs.SyncDescriptor(stagedParent.Handle);

            _faultHook?.Invoke("BeforePreparedPersisted", record);
            record.State = "Prepared";
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "[MediaUpload] Failed preparing staged folder for batch {BatchId}; attempting bounded rollback.", record.BatchId);
            return RollbackPreparationFailure(ctx, record, movedFiles, euid);
        }
    }

    private FinaliseOutcome RollbackPreparationFailure(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord record,
        IReadOnlyList<SessionFileRecord> movedFiles,
        uint euid)
    {
        try
        {
            _faultHook?.Invoke("DuringPreparingRollback", record);

            using var filesDir = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [FilesDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            if (_linuxFs.StatChildNoFollow(ctx.BatchDir.Handle, StagedDirectoryName) is not null)
            {
                using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
                if (_linuxFs.StatChildNoFollow(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName) is not null)
                {
                    using var stagedMovie = _linuxFs.OpenChildDirectory(ctx.Root, stagedParent.Handle, [string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName], createIfMissing: false, requireOwnedByCurrentUid: true);
                    foreach (var file in movedFiles)
                    {
                        if (_linuxFs.StatChildNoFollow(stagedMovie.Handle, file.TargetFileName) is not null
                            && _linuxFs.StatChildNoFollow(filesDir.Handle, file.PartFileName) is null)
                        {
                            _linuxFs.RenameNoReplace(stagedMovie.Handle, file.TargetFileName, filesDir.Handle, file.PartFileName);
                            using var restored = _linuxFs.OpenExistingRegularFile(ctx.Root, filesDir.Handle, file.PartFileName, readWrite: false, euid);
                            _linuxFs.SetMode(restored.Handle, 0x180);
                        }
                    }

                    if (_linuxFs.EnumerateEntries(stagedMovie.Handle).Count != 0)
                    {
                        throw new InvalidDataException("Rollback contains unresolved files; preserve for inspection.");
                    }

                    _linuxFs.DeleteValidatedTree(ctx.Root, stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName, euid);
                }

                _linuxFs.DeleteValidatedTree(ctx.Root, ctx.BatchDir.Handle, StagedDirectoryName, euid);
            }

            record.State = "Uploading";
            record.CommitNonce = string.Empty;
            record.StagedDirectoryInode = null;
            foreach (var f in record.Files)
            {
                f.StagedInode = null;
            }

            record.LastError = null;
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
            return FinaliseOutcome.Fail(500, "Failed preparing movie folder for publication; staged upload files were restored safely.");
        }
        catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(
                rollbackEx,
                "[MediaUpload] Preparation rollback failed for batch {BatchId}; preserving all surviving staging files without deleting.",
                record.BatchId);

            record.State = "Failed";
            record.LastError = "Finalisation preparation failed and rollback could not complete; uploaded data was preserved in staging.";
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            try
            {
                UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
            }
            catch (Exception persistEx) when (persistEx is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(persistEx, "[MediaUpload] Failed persisting Failed rollback-preserved state for batch {BatchId}.", record.BatchId);
            }

            return FinaliseOutcome.Fail(500, record.LastError);
        }
    }

    private FinaliseOutcome? ReconcileInterruptedPublishing(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionStore.SessionHandle handle,
        UploadSessionRecord record,
        PluginConfiguration configuration,
        uint euid)
    {
        if (_linuxFs.StatChildNoFollow(ctx.BatchDir.Handle, StagedDirectoryName) is not null)
        {
            using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            if (_linuxFs.StatChildNoFollow(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName) is not null)
            {
                record.State = "Prepared";
                UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
                return null;
            }
        }

        if (VerifyPublishedDirectoryMatches(ctx.Root, record, euid))
        {
            var outcome = BuildFallbackCompletedOutcome(record, "Published movie verified during finalisation reconciliation.");
            try
            {
                _sessionStore.PersistCompletionReceipt(ctx.Root, record, outcome, configuration.SessionTtlHours);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "[MediaUpload] Unable to persist reconciled completion receipt for batch {BatchId}.", record.BatchId);
                return FinaliseOutcome.Success(outcome);
            }

            record.State = "Completed";
            ctx.Dispose();
            _sessionStore.DeleteBatchArtifacts(handle);
            return FinaliseOutcome.Success(outcome);
        }

        record.State = "Failed";
        record.LastError = "Previous publication attempt was interrupted and destination verification failed.";
        UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
        return FinaliseOutcome.Fail(500, record.LastError);
    }

    private FinaliseOutcome? RenamePreparedFolder(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord record,
        string requestedFolderName)
    {
        if (_linuxFs.StatChildNoFollow(ctx.Root.Handle, requestedFolderName) is not null)
        {
            return FinaliseOutcome.Fail(
                409,
                $"Destination folder '{requestedFolderName}' already exists in '{record.DestinationName}'. Rename the destination folder or cancel.");
        }

        try
        {
            using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            // Keep the source staging name stable. Persist only the desired publication name,
            // so a crash cannot orphan an internally renamed prepared folder.
            record.TargetFolderName = requestedFolderName;
            record.LastError = null;
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
            return null;
        }
        catch (LinuxNativeFs.RenameConflictException)
        {
            return FinaliseOutcome.Fail(409, $"Prepared folder '{requestedFolderName}' conflicts with an existing staging entry.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed renaming prepared staging folder for batch {BatchId}.", record.BatchId);
            return FinaliseOutcome.Fail(500, "Could not rename prepared destination folder; staged upload files were preserved.");
        }
    }

    private bool PublishPreparedFolder(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord record,
        out FinaliseOutcome? failureOutcome)
    {
        failureOutcome = null;

        try
        {
            using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            using (var stagedMovie = _linuxFs.OpenChildDirectory(ctx.Root, stagedParent.Handle, [string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName], createIfMissing: false, requireOwnedByCurrentUid: true))
            {
                record.StagedDirectoryInode ??= stagedMovie.Stat.Inode;
                if (string.IsNullOrEmpty(record.CommitNonce))
                {
                    record.CommitNonce = Guid.NewGuid().ToString("N");
                }

                var euid = _linuxFs.GetEffectiveUid();
                foreach (var f in record.Files)
                {
                    using var opened = _linuxFs.OpenExistingRegularFile(ctx.Root, stagedMovie.Handle, f.TargetFileName, readWrite: false, euid);
                    if (opened.Stat.Size != f.TotalBytes || (f.StagedInode.HasValue && f.StagedInode != opened.Stat.Inode))
                    {
                        throw new InvalidDataException("Prepared file identity changed; staged data preserved.");
                    }

                    using var stream = new FileStream(opened.Handle, FileAccess.Read);
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), f.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("Prepared content checksum mismatch; staged data preserved.");
                    }

                    f.StagedInode = opened.Stat.Inode;
                }
            }

            record.State = "Publishing";
            record.LastError = null;
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);

            _faultHook?.Invoke("AfterPublishingPersistedBeforeRename", record);

            _linuxFs.RenameNoReplace(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName, ctx.Root.Handle, record.TargetFolderName);
            return true;
        }
        catch (LinuxNativeFs.RenameConflictException)
        {
            RestorePreparedStateAfterPublishFailure(ctx, record, $"Destination folder '{record.TargetFolderName}' already exists in '{record.DestinationName}'. Choose a different folder name or cancel.");
            failureOutcome = FinaliseOutcome.Fail(409, record.LastError!);
            return false;
        }
        catch (LinuxNativeFs.UnsupportedNativeOperationException ex)
        {
            _logger.LogError(ex, "[MediaUpload] Atomic RENAME_NOREPLACE unsupported on destination {DestId}.", record.DestinationId);
            RestorePreparedStateAfterPublishFailure(ctx, record, "Target filesystem does not support atomic no-overwrite directory publication.");
            failureOutcome = FinaliseOutcome.Fail(500, record.LastError!);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "[MediaUpload] Atomic publication failed for batch {BatchId}.", record.BatchId);
            var euid = _linuxFs.GetEffectiveUid();
            if (VerifyPublishedDirectoryMatches(ctx.Root, record, euid))
            {
                return true;
            }

            RestorePreparedStateAfterPublishFailure(ctx, record, "Failed moving prepared movie folder into destination library; staged data was preserved safely.");
            failureOutcome = FinaliseOutcome.Fail(500, record.LastError!);
            return false;
        }
    }

    private void RestorePreparedStateAfterPublishFailure(
        UploadSessionStore.PinnedBatchContext ctx,
        UploadSessionRecord record,
        string sanitizedError)
    {
        try
        {
            if (_linuxFs.StatChildNoFollow(ctx.BatchDir.Handle, StagedDirectoryName) is not null)
            {
                using var stagedParent = _linuxFs.OpenChildDirectory(ctx.Root, ctx.BatchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
                if (_linuxFs.StatChildNoFollow(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName) is not null)
                {
                    record.State = "Prepared";
                }
                else
                {
                    record.State = "Failed";
                }
            }
            else
            {
                record.State = "Failed";
            }

            record.LastError = sanitizedError;
            record.LastActivityUtc = DateTimeOffset.UtcNow;
            UploadSessionStore.PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            record.State = "Failed";
            record.LastError = sanitizedError;
            _logger.LogWarning(ex, "[MediaUpload] Unable to persist rollback Prepared state for batch {BatchId}.", record.BatchId);
        }
    }

    private bool VerifyPublishedDirectoryMatches(PinnedDirectory root, UploadSessionRecord record, uint euid)
    {
        if (!record.StagedDirectoryInode.HasValue || record.StagedDirectoryInode.Value == 0)
        {
            return false;
        }

        var rootStat = _linuxFs.StatChildNoFollow(root.Handle, record.TargetFolderName);
        if (rootStat is null || !rootStat.Value.IsDirectory || rootStat.Value.Inode != record.StagedDirectoryInode.Value)
        {
            return false;
        }

        try
        {
            using var pubDir = _linuxFs.OpenChildDirectory(root, root.Handle, [record.TargetFolderName], createIfMissing: false, requireOwnedByCurrentUid: true);
            if (_linuxFs.EnumerateEntries(pubDir.Handle).Count != record.Files.Count)
            {
                return false;
            }

            foreach (var f in record.Files)
            {
                using var opened = _linuxFs.OpenExistingRegularFile(root, pubDir.Handle, f.TargetFileName, readWrite: false, euid);
                if (opened.Stat.Size != f.TotalBytes)
                {
                    return false;
                }

                if (f.StagedInode.HasValue && opened.Stat.Inode != f.StagedInode.Value)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<(string Status, string Message)> TriggerAndVerifyLibraryRefreshAsync(
        UploadSessionRecord record,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (!configuration.TriggerTargetedRefresh)
        {
            return ("Skipped", "Files uploaded safely; automatic library refresh is disabled in plugin settings.");
        }

        try
        {
            var publishedFolderPath = Path.Combine(record.LibraryLocationPath, record.TargetFolderName);
            var videoFile = record.Files.FirstOrDefault(f => string.Equals(f.Role, "video", StringComparison.OrdinalIgnoreCase));
            var subtitlePaths = record.Files
                .Where(f => string.Equals(f.Role, "subtitle", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.Combine(publishedFolderPath, f.TargetFileName))
                .ToList();
            var publishedVideoPath = videoFile is not null
                ? Path.Combine(publishedFolderPath, videoFile.TargetFileName)
                : publishedFolderPath;

            var virtualFolders = _libraryManager.GetVirtualFolders();
            var normalizedLocation = PathSecurityGuard.NormalizeDirectoryRoot(record.LibraryLocationPath);
            Guid? collectionFolderId = null;

            foreach (var vf in virtualFolders)
            {
                if (!Guid.TryParse(vf.ItemId, out var vfGuid))
                {
                    continue;
                }

                var locations = vf.Locations ?? Array.Empty<string>();
                if (locations.Any(loc =>
                        !string.IsNullOrWhiteSpace(loc)
                        && (string.Equals(PathSecurityGuard.NormalizeDirectoryRoot(loc), normalizedLocation, StringComparison.Ordinal)
                            || string.Equals(LibraryCatalogService.ComputeDestinationId(vf.ItemId, PathSecurityGuard.NormalizeDirectoryRoot(loc)), record.DestinationId, StringComparison.Ordinal))))
                {
                    collectionFolderId = vfGuid;
                    break;
                }
            }

            CollectionFolder? collectionFolder = collectionFolderId.HasValue
                ? _libraryManager.GetItemById(collectionFolderId.Value) as CollectionFolder
                : null;

            if (collectionFolderId.HasValue)
            {
                var refreshOptions = new MetadataRefreshOptions(_directoryServiceFactory())
                {
                    MetadataRefreshMode = MetadataRefreshMode.Default,
                    RefreshPaths = [publishedFolderPath, publishedVideoPath, .. subtitlePaths]
                };

                _providerManager.QueueRefresh(collectionFolderId.Value, refreshOptions, RefreshPriority.High);
            }

            if (AreMovieAndSubtitlesDiscovered(publishedVideoPath, subtitlePaths))
            {
                return ("Triggered", "Files uploaded and verified in library via targeted refresh.");
            }

            var hasUnmappedCollectionFolder = collectionFolder is not null
                && collectionFolder.PhysicalLocations.Length == 0
                && !SafeHasPhysicalFolders(collectionFolder);

            if (collectionFolderId.HasValue && !hasUnmappedCollectionFolder && _targetedVerificationTimeout > TimeSpan.Zero)
            {
                var deadline = DateTimeOffset.UtcNow + _targetedVerificationTimeout;
                while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
                {
                    var remaining = deadline - DateTimeOffset.UtcNow;
                    var delay = remaining < _verificationPollInterval ? remaining : _verificationPollInterval;
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }

                    if (AreMovieAndSubtitlesDiscovered(publishedVideoPath, subtitlePaths))
                    {
                        return ("Triggered", "Files uploaded and verified in library via targeted refresh.");
                    }
                }
            }

            // Targeted collection-folder refresh did not discover the new media (or physical folder mappings were empty);
            // queue at most one coalesced fallback scan.
            var queuedNewFallback = QueueCoalescedFallbackScan(publishedFolderPath, publishedVideoPath, subtitlePaths);
            if (!collectionFolderId.HasValue || hasUnmappedCollectionFolder)
            {
                return queuedNewFallback
                    ? ("Queued", "Files uploaded; targeted library root was unmapped so a coalesced fallback library scan was queued.")
                    : ("Queued", "Files uploaded; a fallback library scan is already in progress.");
            }

            return queuedNewFallback
                ? ("Queued", "Files uploaded; targeted refresh did not immediately discover the movie, so a coalesced fallback scan was queued.")
                : ("Queued", "Files uploaded; fallback library discovery scan is already queued or running.");
        }
        catch (OperationCanceledException)
        {
            return ("Queued", "Files uploaded cleanly; library discovery continues in the background.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Library refresh verification raised an error after publication for batch {BatchId}.", record.BatchId);
            _ = QueueCoalescedFallbackScan(
                Path.Combine(record.LibraryLocationPath, record.TargetFolderName),
                Path.Combine(record.LibraryLocationPath, record.TargetFolderName, record.Files.First(f => f.Role == "video").TargetFileName),
                record.Files.Where(f => f.Role == "subtitle").Select(f => Path.Combine(record.LibraryLocationPath, record.TargetFolderName, f.TargetFileName)).ToList());
            return ("Warning", "Files were safely uploaded; a fallback discovery scan was requested after targeted indexing failed.");
        }
    }

    private static bool SafeHasPhysicalFolders(CollectionFolder folder)
    {
        try
        {
            return folder.GetPhysicalFolders().Any();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException)
        {
            return false;
        }
    }

    private bool AreMovieAndSubtitlesDiscovered(string publishedVideoPath, IReadOnlyList<string> subtitlePaths)
    {
        var item = _libraryManager.FindByPath(publishedVideoPath, false);
        if (item is null)
        {
            return false;
        }

        if (subtitlePaths.Count == 0)
        {
            return true;
        }

        var discoveredSubSet = new HashSet<string>(StringComparer.Ordinal);
        if (item is Video video && video.SubtitleFiles is not null)
        {
            foreach (var sub in video.SubtitleFiles)
            {
                if (!string.IsNullOrEmpty(sub))
                {
                    discoveredSubSet.Add(sub);
                }
            }
        }

        foreach (var expectedSub in subtitlePaths)
        {
            if (discoveredSubSet.Contains(expectedSub))
            {
                continue;
            }

            if (_libraryManager.FindByPath(expectedSub, false) is null)
            {
                return false;
            }
        }

        return true;
    }

    private bool QueueCoalescedFallbackScan(string publishedFolderPath, string publishedVideoPath, IReadOnlyList<string> subtitlePaths)
    {
        lock (_fallbackSync)
        {
            if (AreMovieAndSubtitlesDiscovered(publishedVideoPath, subtitlePaths))
            {
                return false;
            }

            if (_libraryManager.IsScanRunning || DateTimeOffset.UtcNow - _lastFallbackScanQueuedUtc < FallbackCoalesceWindow)
            {
                if (Interlocked.CompareExchange(ref _fallbackScanPending, 1, 0) == 0)
                {
                    _ = QueueDeferredFallbackAsync(publishedFolderPath, publishedVideoPath, subtitlePaths, _disposeCts.Token);
                }

                return false;
            }

            _libraryManager.QueueLibraryScan();
            _lastFallbackScanQueuedUtc = DateTimeOffset.UtcNow;
            FallbackScanQueueCount++;
            _logger.LogInformation("[MediaUpload] Queued coalesced fallback library scan for {FolderPath}.", publishedFolderPath);
            return true;
        }
    }

    private async Task QueueDeferredFallbackAsync(string folder, string video, IReadOnlyList<string> subtitles, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(FallbackCoalesceWindow, cancellationToken).ConfigureAwait(false);
                lock (_fallbackSync)
                {
                    // All suppressed requests share this pending full scan. Do not skip it
                    // merely because the first triggering movie has since been discovered.
                    if (_libraryManager.IsScanRunning || DateTimeOffset.UtcNow - _lastFallbackScanQueuedUtc < FallbackCoalesceWindow)
                    {
                        continue;
                    }

                    _libraryManager.QueueLibraryScan();
                    _lastFallbackScanQueuedUtc = DateTimeOffset.UtcNow;
                    FallbackScanQueueCount++;
                    _logger.LogInformation("[MediaUpload] Queued deferred fallback scan for {FolderPath}.", folder);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Deferred library discovery failed.");
        }
        finally
        {
            Interlocked.Exchange(ref _fallbackScanPending, 0);
        }
    }

    private static FinaliseSessionResponse BuildFallbackCompletedOutcome(UploadSessionRecord record, string message)
    {
        return new FinaliseSessionResponse
        {
            FilesFinalised = true,
            DisplayDestination = $"{record.DestinationName} / {record.TargetFolderName}",
            FinalisedFiles = record.Files.Select(f => f.TargetFileName).ToList(),
            LibraryRefreshStatus = "Queued",
            LibraryRefreshMessage = message
        };
    }

    /// <summary>
    /// Result of attempting to finalise a batch.
    /// </summary>
    /// <param name="Ok">True when publication succeeded (or was already completed idempotently).</param>
    /// <param name="StatusCode">HTTP status code.</param>
    /// <param name="Response">Finalised outcome DTO when <paramref name="Ok"/> is true.</param>
    /// <param name="Error">Sanitized error message on failure.</param>
    public sealed record FinaliseOutcome(bool Ok, int StatusCode, FinaliseSessionResponse? Response, string? Error)
    {
        /// <summary>
        /// Creates a success outcome.
        /// </summary>
        /// <param name="response">Finalised response DTO.</param>
        /// <returns>Outcome.</returns>
        public static FinaliseOutcome Success(FinaliseSessionResponse response) => new(true, 200, response, null);

        /// <summary>
        /// Creates a failure outcome.
        /// </summary>
        /// <param name="statusCode">HTTP status code.</param>
        /// <param name="error">Sanitized error message.</param>
        /// <returns>Outcome.</returns>
        public static FinaliseOutcome Fail(int statusCode, string error) => new(false, statusCode, null, error);
    }
}
