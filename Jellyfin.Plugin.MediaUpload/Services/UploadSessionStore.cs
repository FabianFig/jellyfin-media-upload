using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Manages crash-consistent persistent upload batches, binary chunk checksum sidecars,
/// shared-filesystem capacity reservations, and owner-bound completion receipts inside
/// each destination's <c>.grab/jellyfin-media-upload</c> namespace using pinned Linux descriptors.
/// </summary>
public sealed class UploadSessionStore : IDisposable
{
    private const string SessionFileName = "session.json";
    private const string FilesDirectoryName = "files";
    private const string StagedDirectoryName = "staged";
    private const string DotIgnoreFileName = ".ignore";
    private const int MaxMetadataFileBytes = 256 * 1024;
    private const int DigestByteLength = 32;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        MaxDepth = 16
    };

    private readonly LibraryCatalogService _catalogService;
    private readonly ILogger<UploadSessionStore> _logger;
    private readonly ILinuxFs _linuxFs;
    private readonly ConcurrentDictionary<string, SessionHandle> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompletionReceiptRecord> _receipts = new(StringComparer.Ordinal);
    private readonly object _createSync = new();
    private bool _recoveredFromDisk;

    /// <summary>
    /// Initializes a new instance of the <see cref="UploadSessionStore"/> class.
    /// </summary>
    /// <param name="catalogService">Library catalog service.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="linuxFs">Optional Linux-native filesystem implementation (defaults to <see cref="LinuxNativeFs.Instance"/>).</param>
    public UploadSessionStore(
        LibraryCatalogService catalogService,
        ILogger<UploadSessionStore> logger,
        ILinuxFs? linuxFs = null)
    {
        _catalogService = catalogService;
        _logger = logger;
        _linuxFs = linuxFs ?? LinuxNativeFs.Instance;
    }

    /// <summary>
    /// Validates that a batch identifier is an exact 32-hex lowercase/uppercase GUID format without separators.
    /// </summary>
    /// <param name="batchId">Candidate batch ID.</param>
    /// <returns><c>true</c> if syntactically safe and valid.</returns>
    public static bool IsValidBatchId(string? batchId)
    {
        return !string.IsNullOrEmpty(batchId)
               && batchId.Length == 32
               && Guid.TryParseExact(batchId, "N", out _);
    }

    /// <summary>
    /// Extracts a strictly bound Jellyfin administrator user key, rejecting generic API keys and display-name fallbacks.
    /// </summary>
    /// <param name="user">Authenticated principal.</param>
    /// <returns>Canonical <c>user:&lt;guid&gt;</c> key, or empty string if unidentifiable or API-key authenticated.</returns>
    public static string GetOwnerKey(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return string.Empty;
        }

        if (string.Equals(user.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var rawUserId = user.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(rawUserId, out var userGuid) || userGuid == Guid.Empty)
        {
            return string.Empty;
        }

        return "user:" + userGuid.ToString("N");
    }

    /// <summary>
    /// Scans all discovered Jellyfin movie library locations (regardless of current allowlist enablement)
    /// to recover persisted sessions, reconcile interrupted finalisations, and load active receipts.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    public void EnsureRecoveredFromDisk(PluginConfiguration configuration)
    {
        if (_recoveredFromDisk)
        {
            return;
        }

        _linuxFs.EnsureSupported();

        lock (_createSync)
        {
            if (_recoveredFromDisk)
            {
                return;
            }

            var seenMounts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dest in _catalogService.GetAllMovieLocations(configuration))
            {
                var mountKey = $"{dest.DeviceMajor}:{dest.DeviceMinor}:{dest.RootInode}:{dest.LocationPath}";
                if (!seenMounts.Add(mountKey))
                {
                    continue;
                }

                RecoverLocationState(dest, configuration);
            }

            _recoveredFromDisk = true;
        }
    }

    /// <summary>
    /// Computes remaining unwritten bytes reserved across all active sessions sharing <paramref name="filesystemKey"/>.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="filesystemKey">Shared filesystem identifier.</param>
    /// <param name="excludeBatchId">Optional batch ID to exclude from calculation.</param>
    /// <returns>Reserved future disk bytes across active/pending sessions.</returns>
    public long GetReservedRemainingBytes(PluginConfiguration configuration, string filesystemKey, string? excludeBatchId = null)
    {
        EnsureRecoveredFromDisk(configuration);

        long total = 0;
        foreach (var handle in _sessions.Values)
        {
            var rec = handle.Record;
            if (!string.IsNullOrEmpty(excludeBatchId)
                && string.Equals(rec.BatchId, excludeBatchId, StringComparison.Ordinal))
            {
                continue;
            }

            if (rec.State is not ("Uploading" or "Preparing" or "Prepared" or "Publishing"))
            {
                continue;
            }

            if (!string.Equals(rec.FilesystemKey, filesystemKey, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var f in rec.Files)
            {
                total += Math.Max(0, f.TotalBytes - f.CommittedBytes);
            }
        }

        return total;
    }

    /// <summary>
    /// Lists active incomplete or pending-finalisation sessions belonging to <paramref name="ownerKey"/>.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="ownerKey">Authenticated administrator owner key.</param>
    /// <returns>Resumable upload sessions owned by the caller.</returns>
    public IReadOnlyList<UploadSessionDto> GetSessionsForOwner(PluginConfiguration configuration, string ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            return Array.Empty<UploadSessionDto>();
        }

        EnsureRecoveredFromDisk(configuration);

        return _sessions.Values
            .Where(h => string.Equals(h.Record.OwnerKey, ownerKey, StringComparison.Ordinal)
                        && h.Record.State is "Uploading" or "Preparing" or "Prepared" or "Publishing" or "Failed" or "Completed")
            .OrderByDescending(h => h.Record.LastActivityUtc)
            .Select(h => ToDto(h.Record))
            .ToList();
    }

    /// <summary>
    /// Creates and persists a new upload batch session using pinned Linux descriptors after full plan and disk validation.
    /// </summary>
    /// <param name="ownerKey">Authenticated owner key.</param>
    /// <param name="request">Session creation request.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Creation outcome containing either the session DTO or sanitized error status.</returns>
    public CreateSessionOutcome CreateSession(
        string ownerKey,
        PlanUploadRequest request,
        PluginConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            return CreateSessionOutcome.Fail(403, "Authenticated administrator user identity is required.");
        }

        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuration);

        _linuxFs.EnsureSupported();
        EnsureRecoveredFromDisk(configuration);

        lock (_createSync)
        {
            if (!_catalogService.TryResolveWritableDestination(configuration, request.DestinationId, out var dest, out var destErr)
                || dest is null)
            {
                return CreateSessionOutcome.Fail(400, destErr);
            }

            if (_receipts.Count + _sessions.Values.Count(h => h.Record.State == "Completed") >= 8192)
            {
                return CreateSessionOutcome.Fail(429, "Completion history capacity reached. Preserve receipts and contact the administrator before accepting more uploads.");
            }

            var activeCount = _sessions.Values.Count(h => h.Record.State is "Uploading" or "Preparing" or "Prepared" or "Publishing");
            var maxConcurrent = Math.Max(1, configuration.MaxConcurrentSessions);
            if (activeCount >= maxConcurrent)
            {
                return CreateSessionOutcome.Fail(429, $"Maximum concurrent upload sessions ({maxConcurrent}) reached. Finish or cancel an active upload first.");
            }

            var reservedBytes = GetReservedRemainingBytes(configuration, dest.FilesystemKey);
            var plan = MovieNamingPlanner.BuildPlan(request, dest, destErr, configuration, reservedBytes, _linuxFs);
            if (!plan.IsValid)
            {
                var status = plan.DestinationCollision ? 409 : (!plan.HasSufficientSpace ? 507 : 400);
                return CreateSessionOutcome.Fail(status, string.Join(" ", plan.Errors));
            }

            if (request.Files.Any(f => f.Fingerprint is null || f.Fingerprint.Length != 64 || !f.Fingerprint.All(Uri.IsHexDigit)))
            {
                return CreateSessionOutcome.Fail(400, "Full-file SHA-256 fingerprints (64 hex characters) are required for all files in a resumable session.");
            }

            var inFlightCollision = _sessions.Values.Any(h =>
                h.Record.State is "Uploading" or "Preparing" or "Prepared" or "Publishing"
                && string.Equals(h.Record.LibraryLocationPath, dest.LocationPath, StringComparison.Ordinal)
                && string.Equals(h.Record.TargetFolderName, plan.FolderName, StringComparison.OrdinalIgnoreCase));

            if (inFlightCollision)
            {
                return CreateSessionOutcome.Fail(409, $"Another active upload is already targeting '{plan.FolderName}'. Rename the destination folder or cancel the conflicting upload.");
            }

            var batchId = Guid.NewGuid().ToString("N");
            var chunkMb = Math.Clamp(configuration.ChunkSizeMiB, 4, 64);
            var chunkBytes = (long)chunkMb * 1024L * 1024L;
            var now = DateTimeOffset.UtcNow;

            using var root = _linuxFs.OpenPinnedRoot(dest.LocationPath);
            using var stagingRoot = OpenOrCreatePluginStagingRoot(root);
            EnsureDotIgnoreMarker(root, stagingRoot);

            using var batchDir = _linuxFs.OpenChildDirectory(root, stagingRoot.Handle, [batchId], createIfMissing: true, createMode: 0x1C0, requireOwnedByCurrentUid: true);
            using var filesDir = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [FilesDirectoryName], createIfMissing: true, createMode: 0x1C0, requireOwnedByCurrentUid: true);

            var inputByKey = request.Files.ToDictionary(f => f.ClientKey, StringComparer.Ordinal);
            var fileRecords = new List<SessionFileRecord>(plan.Files.Count);

            for (var i = 0; i < plan.Files.Count; i++)
            {
                var pf = plan.Files[i];
                var fileId = "f" + i;
                var fingerprint = inputByKey[pf.ClientKey].Fingerprint!.Trim().ToLowerInvariant();
                var partFileName = fileId + ".part";
                var digestFileName = fileId + ".cdig";

                using (_linuxFs.CreateExclusiveFile(filesDir.Handle, partFileName, 0x180))
                {
                }

                using (_linuxFs.CreateExclusiveFile(filesDir.Handle, digestFileName, 0x180))
                {
                }

                fileRecords.Add(new SessionFileRecord
                {
                    FileId = fileId,
                    ClientKey = pf.ClientKey,
                    Role = pf.Role,
                    OriginalFileName = pf.OriginalFileName,
                    TargetFileName = pf.TargetFileName,
                    TotalBytes = pf.SizeBytes,
                    CommittedBytes = 0,
                    CommittedChunkCount = 0,
                    Fingerprint = fingerprint,
                    PartFileName = partFileName,
                    DigestSidecarFileName = digestFileName
                });
            }

            _linuxFs.SyncDescriptor(filesDir.Handle);

            var record = new UploadSessionRecord
            {
                BatchId = batchId,
                OwnerKey = ownerKey,
                DestinationId = dest.DestinationId,
                DestinationName = dest.DisplayName,
                LibraryLocationPath = dest.LocationPath,
                FilesystemKey = root.FilesystemKey,
                RootDeviceMajor = root.Stat.DevMajor,
                RootDeviceMinor = root.Stat.DevMin,
                RootInode = root.Stat.Inode,
                TargetFolderName = plan.FolderName,
                ChunkSizeBytes = chunkBytes,
                State = "Uploading",
                CreatedAtUtc = now,
                LastActivityUtc = now,
                Files = fileRecords
            };

            PersistSessionAtomically(_linuxFs, batchDir.Handle, record);

            var handle = new SessionHandle(record);
            _sessions[batchId] = handle;

            _logger.LogInformation(
                "[MediaUpload] Created batch {BatchId} for destination {DestId} ({FileCount} files, {TotalBytes} bytes).",
                batchId,
                dest.DestinationId,
                record.Files.Count,
                plan.TotalBytes);

            return CreateSessionOutcome.Success(ToDto(record));
        }
    }

    /// <summary>
    /// Looks up a batch session or completion receipt, enforcing strict batch ID syntax and administrator ownership.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="ownerKey">Authenticated caller owner key.</param>
    /// <param name="handle">Resolved active session handle if present.</param>
    /// <param name="receipt">Resolved completion receipt if already completed.</param>
    /// <param name="statusCode">HTTP status code if unavailable.</param>
    /// <param name="error">Sanitized error message.</param>
    /// <returns><c>true</c> if either an active session handle or completion receipt is owned by the caller.</returns>
    public bool TryGetOwnedBatchOrReceipt(
        PluginConfiguration configuration,
        string? batchId,
        string ownerKey,
        out SessionHandle? handle,
        out CompletionReceiptRecord? receipt,
        out int statusCode,
        out string error)
    {
        handle = null;
        receipt = null;

        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            statusCode = 403;
            error = "Authenticated administrator user identity is required.";
            return false;
        }

        if (!IsValidBatchId(batchId))
        {
            statusCode = 404;
            error = "Upload session not found.";
            return false;
        }

        EnsureRecoveredFromDisk(configuration);

        if (_sessions.TryGetValue(batchId!, out var candidate))
        {
            if (!string.Equals(candidate.Record.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                statusCode = 403;
                error = "Upload session belongs to another administrator.";
                return false;
            }

            handle = candidate;
            statusCode = 200;
            error = string.Empty;
            return true;
        }

        if (_receipts.TryGetValue(batchId!, out var rec))
        {
            if (!string.Equals(rec.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                statusCode = 403;
                error = "Upload receipt belongs to another administrator.";
                return false;
            }

            receipt = rec;
            statusCode = 200;
            error = string.Empty;
            return true;
        }

        statusCode = 404;
        error = "Upload session not found.";
        return false;
    }

    /// <summary>
    /// Looks up an active session handle (excluding receipt-only completed sessions) and verifies ownership.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="ownerKey">Caller owner key.</param>
    /// <param name="handle">Resolved handle.</param>
    /// <param name="statusCode">HTTP status code on failure.</param>
    /// <param name="error">Sanitized error message.</param>
    /// <returns><c>true</c> if active handle exists and belongs to caller.</returns>
    public bool TryGetOwnedHandle(
        PluginConfiguration configuration,
        string? batchId,
        string ownerKey,
        out SessionHandle? handle,
        out int statusCode,
        out string error)
    {
        if (TryGetOwnedBatchOrReceipt(configuration, batchId, ownerKey, out handle, out var receipt, out statusCode, out error))
        {
            if (handle is not null)
            {
                return true;
            }

            if (receipt is not null)
            {
                statusCode = 409;
                error = "Upload batch has already completed.";
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Opens pinned root, staging, batch, and optionally <c>files</c> directory descriptors, validating unchanged mount identity.
    /// </summary>
    /// <param name="record">Session record.</param>
    /// <param name="openFilesDir">Whether to open the nested <c>files</c> directory.</param>
    /// <returns>Disposable container holding pinned handles.</returns>
    public PinnedBatchContext OpenPinnedBatchContext(UploadSessionRecord record, bool openFilesDir = false)
    {
        ArgumentNullException.ThrowIfNull(record);

        var root = _linuxFs.OpenPinnedRoot(record.LibraryLocationPath);
        try
        {
            if (root.Stat.Uid != _linuxFs.GetEffectiveUid() || (root.Stat.Mode & 0x12) != 0)
            {
                throw new UnauthorizedAccessException("Upload root permissions are unsafe; staging data preserved.");
            }

            if (root.Stat.DevMajor != record.RootDeviceMajor
                || root.Stat.DevMin != record.RootDeviceMinor
                || root.Stat.Inode != record.RootInode)
            {
                throw new InvalidOperationException("Target storage mount changed or was unmounted since session creation.");
            }

            var stagingRoot = OpenPluginStagingRoot(root, createIfMissing: false);
            try
            {
                var batchDir = _linuxFs.OpenChildDirectory(root, stagingRoot.Handle, [record.BatchId], createIfMissing: false, requireOwnedByCurrentUid: true);
                try
                {
                    PinnedDirectory? filesDir = null;
                    if (openFilesDir)
                    {
                        filesDir = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [FilesDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
                    }

                    return new PinnedBatchContext(root, stagingRoot, batchDir, filesDir);
                }
                catch
                {
                    batchDir.Dispose();
                    throw;
                }
            }
            catch
            {
                stagingRoot.Dispose();
                throw;
            }
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Verifies live filesystem free space, read-only status, and mount identity using pinned descriptors during active transfers.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="handle">Active batch handle.</param>
    /// <param name="requiredAdditionalBytes">Bytes about to be written or checked.</param>
    /// <param name="error">Sanitized error message on failure.</param>
    /// <param name="statusCode">HTTP status code (<c>507</c> or <c>409</c>) on failure.</param>
    /// <returns><c>true</c> when mounted identically, writable, and within free-space reserves.</returns>
    public bool CheckLiveCapacityAndMount(
        PluginConfiguration configuration,
        SessionHandle handle,
        long requiredAdditionalBytes,
        out string error,
        out int statusCode)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(handle);

        var rec = handle.Record;
        try
        {
            using var root = _linuxFs.OpenPinnedRoot(rec.LibraryLocationPath);
            if (root.Stat.DevMajor != rec.RootDeviceMajor
                || root.Stat.DevMin != rec.RootDeviceMinor
                || root.Stat.Inode != rec.RootInode)
            {
                statusCode = 409;
                error = "Storage mount changed while uploading; transfer aborted to prevent misplaced writes.";
                return false;
            }

            var stats = _linuxFs.GetFilesystemStats(root.Handle);
            if (stats.IsReadOnly)
            {
                statusCode = 409;
                error = "Destination storage became read-only during upload.";
                return false;
            }

            var liveAvail = (long)Math.Min((ulong)long.MaxValue, stats.AvailableBytes);
            var reserveBytes = Math.Max(0L, (long)configuration.MinimumFreeSpaceReserveGiB) * 1024L * 1024L * 1024L;
            var remainingAllSessions = GetReservedRemainingBytes(configuration, root.FilesystemKey);

            // Protect configured reserve headroom strictly for this write AND account for concurrent reserved sessions.
            const long extentRoundingToleranceBytes = 4L * 1024L * 1024L;
            if (liveAvail - requiredAdditionalBytes < reserveBytes
                || (liveAvail - reserveBytes + extentRoundingToleranceBytes) < remainingAllSessions)
            {
                statusCode = 507;
                error = $"Insufficient free storage space after preserving {configuration.MinimumFreeSpaceReserveGiB} GiB reserve headroom.";
                return false;
            }

            statusCode = 200;
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Live capacity/mount check failed for batch {BatchId}.", rec.BatchId);
            statusCode = 409;
            error = "Destination storage is currently unavailable or cannot be verified.";
            return false;
        }
    }

    /// <summary>
    /// Persists a committed chunk's 32-byte SHA-256 digest into the file's sidecar log and updates <c>session.json</c> durably.
    /// </summary>
    /// <param name="pinnedContext">Open pinned batch handles (including <see cref="PinnedBatchContext.FilesDir"/>).</param>
    /// <param name="record">Session record.</param>
    /// <param name="file">Updated file record.</param>
    /// <param name="chunkIndex">Zero-based chunk index.</param>
    /// <param name="chunkSha256Bytes">Raw 32-byte chunk SHA-256 digest.</param>
    public void PersistCommittedChunkState(
        PinnedBatchContext pinnedContext,
        UploadSessionRecord record,
        SessionFileRecord file,
        int chunkIndex,
        ReadOnlySpan<byte> chunkSha256Bytes)
    {
        ArgumentNullException.ThrowIfNull(pinnedContext);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(file);

        if (pinnedContext.FilesDir is null)
        {
            throw new InvalidOperationException("Pinned files directory handle is required.");
        }

        if (chunkSha256Bytes.Length != DigestByteLength)
        {
            throw new ArgumentException("SHA-256 digest must be 32 bytes.", nameof(chunkSha256Bytes));
        }

        var euid = _linuxFs.GetEffectiveUid();
        using (var digFile = _linuxFs.OpenExistingRegularFile(pinnedContext.Root, pinnedContext.FilesDir.Handle, file.DigestSidecarFileName, readWrite: true, euid))
        {
            var offset = (long)chunkIndex * DigestByteLength;
            using (var fs = new FileStream(digFile.Handle, FileAccess.ReadWrite, bufferSize: 256, isAsync: false))
            {
                if (fs.Length > offset + DigestByteLength)
                {
                    _linuxFs.Truncate(digFile.Handle, offset + DigestByteLength);
                }

                fs.Seek(offset, SeekOrigin.Begin);
                fs.Write(chunkSha256Bytes);
                fs.Flush(flushToDisk: false);
                _linuxFs.FlushData(digFile.Handle);
            }
        }

        file.CommittedChunkCount = chunkIndex + 1;
        record.LastActivityUtc = DateTimeOffset.UtcNow;
        PersistSessionAtomically(_linuxFs, pinnedContext.BatchDir.Handle, record);
    }

    /// <summary>
    /// Reads verified chunk SHA-256 checkpoints from a file's binary digest sidecar using pinned descriptors.
    /// </summary>
    /// <param name="handle">Owned session handle.</param>
    /// <param name="file">Target file record.</param>
    /// <param name="startChunk">First chunk index to return.</param>
    /// <param name="maxCount">Maximum entries to return.</param>
    /// <returns>Chunk checksum response DTO.</returns>
    public FileChecksumsResponse ReadChunkChecksums(
        SessionHandle handle,
        SessionFileRecord file,
        int startChunk,
        int maxCount)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(file);

        var rec = handle.Record;
        var countLimit = Math.Clamp(maxCount, 1, 2048);
        var startIdx = Math.Max(0, startChunk);
        var totalCommitted = Math.Max(0, file.CommittedChunkCount);
        var entries = new List<ChunkChecksumDto>();

        if (startIdx < totalCommitted)
        {
            var euid = _linuxFs.GetEffectiveUid();
            using var ctx = OpenPinnedBatchContext(rec, openFilesDir: true);
            using var dig = _linuxFs.OpenExistingRegularFile(ctx.Root, ctx.FilesDir!.Handle, file.DigestSidecarFileName, readWrite: false, euid);
            if (dig.Stat.Size < (long)totalCommitted * DigestByteLength)
            {
                throw new InvalidDataException("Committed checksum journal is incomplete.");
            }

            using var part = _linuxFs.OpenExistingRegularFile(ctx.Root, ctx.FilesDir.Handle, file.PartFileName, readWrite: false, euid);
            var verifyBuffer = new byte[128 * 1024];
            var maxOnDisk = totalCommitted;
            var endExclusive = Math.Min(maxOnDisk, startIdx + countLimit);

            if (startIdx < endExclusive)
            {
                using var fs = new FileStream(dig.Handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                fs.Seek((long)startIdx * DigestByteLength, SeekOrigin.Begin);
                var buf = new byte[DigestByteLength];
                var chunkSize = rec.ChunkSizeBytes > 0 ? rec.ChunkSizeBytes : 8L * 1024L * 1024L;

                for (var idx = startIdx; idx < endExclusive; idx++)
                {
                    fs.ReadExactly(buf);
                    var offset = idx * chunkSize;
                    var len = Math.Min(chunkSize, Math.Max(0, file.TotalBytes - offset));
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long verified = 0;
                    while (verified < len)
                    {
                        var read = RandomAccess.Read(part.Handle, verifyBuffer.AsSpan(0, (int)Math.Min(verifyBuffer.Length, len - verified)), offset + verified);
                        if (read == 0)
                        {
                            throw new InvalidDataException("Committed file is shorter than its checksum journal.");
                        }

                        hash.AppendData(verifyBuffer.AsSpan(0, read));
                        verified += read;
                    }

                    if (!CryptographicOperations.FixedTimeEquals(buf, hash.GetHashAndReset()))
                    {
                        throw new InvalidDataException("Staged content checksum mismatch; upload data preserved.");
                    }

                    entries.Add(new ChunkChecksumDto
                    {
                        ChunkIndex = idx,
                        Offset = offset,
                        Length = len,
                        Sha256 = Convert.ToHexString(buf).ToLowerInvariant()
                    });
                }
            }
        }

        return new FileChecksumsResponse
        {
            FileId = file.FileId,
            TotalCommittedChunks = totalCommitted,
            CommittedBytes = file.CommittedBytes,
            Chunks = entries
        };
    }

    /// <summary>
    /// Persists session metadata atomically inside a pinned <paramref name="batchDirHandle"/> using exclusive temp file + <c>fsync</c>.
    /// </summary>
    /// <param name="linuxFs">Linux filesystem abstraction.</param>
    /// <param name="batchDirHandle">Pinned batch directory handle.</param>
    /// <param name="record">Session state to persist.</param>
    public static void PersistSessionAtomically(ILinuxFs linuxFs, SafeFileHandle batchDirHandle, UploadSessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(linuxFs);
        ArgumentNullException.ThrowIfNull(batchDirHandle);
        ArgumentNullException.ThrowIfNull(record);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        linuxFs.WriteAtomicFile(batchDirHandle, SessionFileName, bytes, mode: 0x180, allowOverwrite: true, tempPrefix: ".session");
    }

    /// <summary>
    /// Persists an owner-bound completion receipt inside <c>.grab/jellyfin-media-upload/.receipts</c> prior to staging cleanup.
    /// </summary>
    /// <param name="root">Pinned library root.</param>
    /// <param name="record">Published session record.</param>
    /// <param name="outcome">Finalise outcome response.</param>
    /// <param name="retentionHours">Legacy argument; completion receipts are retained permanently.</param>
    /// <returns>Persisted completion receipt.</returns>
    public CompletionReceiptRecord PersistCompletionReceipt(
        PinnedDirectory root,
        UploadSessionRecord record,
        FinaliseSessionResponse outcome,
        int retentionHours)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(outcome);

        var now = DateTimeOffset.UtcNow;
        var receipt = new CompletionReceiptRecord
        {
            BatchId = record.BatchId,
            OwnerKey = record.OwnerKey,
            DestinationId = record.DestinationId,
            DestinationName = record.DestinationName,
            FolderName = record.TargetFolderName,
            CommitNonce = record.CommitNonce,
            PublishedDirectoryInode = record.StagedDirectoryInode,
            Outcome = outcome,
            PublishedAtUtc = now,
            ExpiresAtUtc = DateTimeOffset.MaxValue
        };

        using var stagingRoot = OpenPluginStagingRoot(root, createIfMissing: true);
        using var receiptsDir = _linuxFs.OpenChildDirectory(root, stagingRoot.Handle, [PathSecurityGuard.ReceiptsDirectoryName], createIfMissing: true, createMode: 0x1C0, requireOwnedByCurrentUid: true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, JsonOptions);
        _linuxFs.WriteAtomicFile(receiptsDir.Handle, record.BatchId + ".json", bytes, mode: 0x180, allowOverwrite: true, tempPrefix: ".rcpt");
        _receipts[record.BatchId] = receipt;
        return receipt;
    }

    /// <summary>
    /// Safely cancels an active or prepared upload session by signalling active writes, acquiring all file locks in order,
    /// checking finalisation boundaries, and deleting staging artifacts descriptor-relatively.
    /// </summary>
    /// <param name="handle">Owned session handle.</param>
    /// <param name="cancellationToken">HTTP request cancellation token.</param>
    /// <returns>Outcome status and sanitized message.</returns>
    public async Task<(bool Ok, int StatusCode, string? Error)> CancelSessionAsync(
        SessionHandle handle,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);

        handle.BeginOperation();
        try
        {
            // Abort any active streaming chunk reads promptly before waiting on per-file locks.
            handle.CancelActiveWrites();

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
                    var rec = handle.Record;
                    if (rec.State is "Preparing" or "Publishing")
                    {
                        return (false, 409, "Upload is currently finalising and cannot be cancelled.");
                    }

                    if (rec.State == "Completed")
                    {
                        return (false, 409, "Upload has already been published to the library.");
                    }

                    if (rec.State == "Cancelled")
                    {
                        return (true, 204, null);
                    }

                    rec.State = "Cancelling";
                    rec.LastActivityUtc = DateTimeOffset.UtcNow;
                    TryPersistSessionQuietly(rec);

                    DeleteBatchArtifacts(handle);
                    rec.State = "Cancelled";

                    _logger.LogInformation("[MediaUpload] Cancelled and purged batch {BatchId}.", rec.BatchId);
                    return (true, 204, null);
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

    /// <summary>
    /// Removes an active session handle from memory and deletes its staging directory via pinned descriptor operations.
    /// </summary>
    /// <param name="handle">Session handle whose staging directory should be purged.</param>
    public void DeleteBatchArtifacts(SessionHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);

        var rec = handle.Record;
        _sessions.TryRemove(rec.BatchId, out _);

        try
        {
            var euid = _linuxFs.GetEffectiveUid();
            using var ctx = OpenPinnedBatchContext(rec);
            var root = ctx.Root;
            var stagingRoot = ctx.StagingRoot;
            if (_linuxFs.StatChildNoFollow(stagingRoot.Handle, rec.BatchId) is not null)
            {
                _linuxFs.DeleteValidatedTree(root, stagingRoot.Handle, rec.BatchId, euid);
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed to remove staging directory for batch {BatchId}.", rec.BatchId);
        }
    }

    /// <summary>
    /// Sweeps abandoned upload batches and expired completion receipts inside <c>.grab/jellyfin-media-upload</c>
    /// without racing active uploads or touching sibling application folders.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Number of abandoned sessions or expired receipts removed.</returns>
    public int SweepAbandonedSessions(PluginConfiguration configuration)
    {
        EnsureRecoveredFromDisk(configuration);

        var ttl = TimeSpan.FromHours(Math.Clamp(configuration.SessionTtlHours, 1, 720));
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - ttl;
        var removed = 0;

        foreach (var kvp in _sessions.ToArray())
        {
            var handle = kvp.Value;
            if (handle.HasActiveOperations)
            {
                continue;
            }

            var acquiredLocks = new List<SemaphoreSlim>(handle.OrderedFileLocks.Count);
            var gotAllLocks = true;
            try
            {
                foreach (var sem in handle.OrderedFileLocks)
                {
                    if (!sem.Wait(0))
                    {
                        gotAllLocks = false;
                        break;
                    }

                    acquiredLocks.Add(sem);
                }

                if (!gotAllLocks || !handle.SyncLock.Wait(0))
                {
                    continue;
                }

                try
                {
                    if (handle.HasActiveOperations)
                    {
                        continue;
                    }

                    if (handle.Record.State is "Preparing" or "Prepared" or "Publishing" or "Cancelling" or "Failed"
                        || (handle.Record.State == "Completed" && !_receipts.ContainsKey(handle.Record.BatchId)))
                    {
                        continue;
                    }

                    if (handle.Record.State is "Completed" or "Cancelled" || handle.Record.LastActivityUtc < cutoff)
                    {
                        DeleteBatchArtifacts(handle);
                        removed++;
                    }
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

        // Sweep expired receipts and orphaned directories strictly beneath plugin staging root on all movie locations.
        var euid = _linuxFs.GetEffectiveUid();
        var seenRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var loc in _catalogService.GetAllMovieLocations(configuration))
        {
            if (!seenRoots.Add(loc.LocationPath))
            {
                continue;
            }

            try
            {
                using var root = _linuxFs.OpenPinnedRoot(loc.LocationPath);
                PinnedDirectory? stagingRoot = null;
                try
                {
                    stagingRoot = OpenPluginStagingRoot(root, createIfMissing: false);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                using (stagingRoot)
                {
                    removed += SweepStagingRootChildren(root, stagingRoot, euid, cutoff, now);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "[MediaUpload] Staging cleanup warning for destination {DestId}.", loc.DestinationId);
            }
        }

        return removed;
    }

    /// <summary>
    /// Maps an internal session record to a safe public DTO.
    /// </summary>
    /// <param name="record">Session record.</param>
    /// <param name="receipt">Optional completion receipt.</param>
    /// <returns>Public DTO without raw host paths or tokens.</returns>
    public static UploadSessionDto ToDto(UploadSessionRecord record, CompletionReceiptRecord? receipt = null)
    {
        ArgumentNullException.ThrowIfNull(record);

        return new UploadSessionDto
        {
            BatchId = record.BatchId,
            DestinationId = record.DestinationId,
            DestinationName = record.DestinationName,
            FolderName = record.TargetFolderName,
            ChunkSizeBytes = record.ChunkSizeBytes,
            State = record.State,
            CanResumeFromStaging = record.State is "Prepared" or "Publishing",
            LastError = record.LastError,
            Outcome = receipt?.Outcome,
            LastActivityUtc = record.LastActivityUtc,
            TotalBytes = record.Files.Sum(f => f.TotalBytes),
            CommittedBytes = record.Files.Sum(f => f.CommittedBytes),
            Files = record.Files.Select(f => new UploadSessionFileDto
            {
                FileId = f.FileId,
                ClientKey = f.ClientKey,
                Role = f.Role,
                OriginalFileName = f.OriginalFileName,
                TargetFileName = f.TargetFileName,
                TotalBytes = f.TotalBytes,
                CommittedBytes = f.CommittedBytes,
                CommittedChunkCount = f.CommittedChunkCount,
                Fingerprint = f.Fingerprint
            }).ToList()
        };
    }

    /// <summary>
    /// Maps a completion receipt into an idempotent <see cref="UploadSessionDto"/> for client reconciliation.
    /// </summary>
    /// <param name="receipt">Persisted completion receipt.</param>
    /// <returns>Completed session summary DTO.</returns>
    public static UploadSessionDto ToCompletedSessionDto(CompletionReceiptRecord receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        return new UploadSessionDto
        {
            BatchId = receipt.BatchId,
            DestinationId = receipt.DestinationId,
            DestinationName = receipt.DestinationName,
            FolderName = receipt.FolderName,
            State = "Completed",
            LastActivityUtc = receipt.PublishedAtUtc,
            Outcome = receipt.Outcome,
            Files = new List<UploadSessionFileDto>()
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var handle in _sessions.Values)
        {
            handle.Dispose();
        }

        _sessions.Clear();
        _receipts.Clear();
    }

    private PinnedDirectory OpenOrCreatePluginStagingRoot(PinnedDirectory root)
    {
        return OpenPluginStagingRoot(root, createIfMissing: true);
    }

    private PinnedDirectory OpenPluginStagingRoot(PinnedDirectory root, bool createIfMissing)
    {
        using var grabDir = _linuxFs.OpenChildDirectory(
            root,
            root.Handle,
            [PathSecurityGuard.StagingRootDirectoryName],
            createIfMissing: createIfMissing,
            createMode: 0x1ED, // 0755 for shared .grab parent if absent
            requireOwnedByCurrentUid: true);

        return _linuxFs.OpenChildDirectory(
            root,
            grabDir.Handle,
            [PathSecurityGuard.PluginStagingNamespace],
            createIfMissing: createIfMissing,
            createMode: 0x1C0, // 0700 restrictive plugin namespace
            requireOwnedByCurrentUid: true);
    }

    private void EnsureDotIgnoreMarker(PinnedDirectory root, PinnedDirectory stagingRoot)
    {
        if (_linuxFs.StatChildNoFollow(stagingRoot.Handle, DotIgnoreFileName) is null)
        {
            using (_linuxFs.CreateExclusiveFile(stagingRoot.Handle, DotIgnoreFileName, 0x180))
            {
            }

            _linuxFs.SyncDescriptor(stagingRoot.Handle);
        }
        else
        {
            var euid = _linuxFs.GetEffectiveUid();
            using var existing = _linuxFs.OpenExistingRegularFile(root, stagingRoot.Handle, DotIgnoreFileName, readWrite: false, euid);
            _ = existing.Stat;
        }
    }

    private void RecoverLocationState(LibraryCatalogService.ResolvedUploadDestination destination, PluginConfiguration configuration)
    {
        try
        {
            var euid = _linuxFs.GetEffectiveUid();
            using var root = _linuxFs.OpenPinnedRoot(destination.LocationPath);
            if (root.Stat.Uid != euid || (root.Stat.Mode & 0x12) != 0)
            {
                throw new UnauthorizedAccessException("Upload root permissions are unsafe; recovery refused without mutation.");
            }

            PinnedDirectory stagingRoot;
            try
            {
                stagingRoot = OpenPluginStagingRoot(root, createIfMissing: false);
            }
            catch (FileNotFoundException)
            {
                return;
            }

            using (stagingRoot)
            {
                foreach (var entry in _linuxFs.EnumerateEntries(stagingRoot.Handle))
                {
                    if (string.Equals(entry.Name, PathSecurityGuard.ReceiptsDirectoryName, StringComparison.Ordinal))
                    {
                        RecoverReceipts(root, stagingRoot, euid);
                        continue;
                    }

                    if (!IsValidBatchId(entry.Name))
                    {
                        continue;
                    }

                    RecoverSingleBatch(root, stagingRoot, entry.Name, destination.LocationPath, euid, configuration);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed scanning staging root for destination {DestId}.", destination.DestinationId);
        }
    }

    private void RecoverReceipts(PinnedDirectory root, PinnedDirectory stagingRoot, uint euid)
    {
        try
        {
            using var receiptsDir = _linuxFs.OpenChildDirectory(root, stagingRoot.Handle, [PathSecurityGuard.ReceiptsDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            var now = DateTimeOffset.UtcNow;

            foreach (var entry in _linuxFs.EnumerateEntries(receiptsDir.Handle))
            {
                if (!entry.Name.EndsWith(".json", StringComparison.Ordinal))
                {
                    continue;
                }

                var stem = entry.Name[..^5];
                if (!IsValidBatchId(stem))
                {
                    continue;
                }

                try
                {
                    var json = _linuxFs.ReadBoundedTextFile(root, receiptsDir.Handle, entry.Name, MaxMetadataFileBytes, euid);
                    var receipt = JsonSerializer.Deserialize<CompletionReceiptRecord>(json, JsonOptions);
                    if (receipt is null
                        || !string.Equals(receipt.BatchId, stem, StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(receipt.OwnerKey)
                        || !receipt.OwnerKey.StartsWith("user:", StringComparison.Ordinal)
                        || receipt.OwnerKey.Length != 37 || !Guid.TryParseExact(receipt.OwnerKey[5..], "N", out _)
                        || receipt.Outcome is null || !receipt.Outcome.FilesFinalised
                        || !PathSecurityGuard.TryValidateSafeSegment(receipt.FolderName, out _))
                    {
                        continue;
                    }

                    _receipts[receipt.BatchId] = receipt;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _logger.LogWarning(ex, "[MediaUpload] Skipping unreadable or oversized receipt entry {ReceiptFile}.", entry.Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Unable to inspect completion receipts directory.");
        }
    }

    private void RecoverSingleBatch(
        PinnedDirectory root,
        PinnedDirectory stagingRoot,
        string batchId,
        string locationPath,
        uint euid,
        PluginConfiguration configuration)
    {
        try
        {
            using var batchDir = _linuxFs.OpenChildDirectory(root, stagingRoot.Handle, [batchId], createIfMissing: false, requireOwnedByCurrentUid: true);
            var sessionJson = _linuxFs.ReadBoundedTextFile(root, batchDir.Handle, SessionFileName, MaxMetadataFileBytes, euid);
            var record = JsonSerializer.Deserialize<UploadSessionRecord>(sessionJson, JsonOptions);

            if (!ValidateRecoveredRecord(record, batchId, locationPath))
            {
                _logger.LogWarning("[MediaUpload] Rejected malformed persisted session metadata for batch {BatchId}.", batchId);
                return;
            }

            if (record!.RootInode != root.Stat.Inode
                || record.RootDeviceMajor != root.Stat.DevMajor || record.RootDeviceMinor != root.Stat.DevMin
                || record.FilesystemKey != root.FilesystemKey)
            {
                _logger.LogWarning("[MediaUpload] Root identity changed for {BatchId}; preserving staging.", batchId);
                return;
            }

            if (record.State is "Cancelled" or "Cancelling")
            {
                _linuxFs.DeleteValidatedTree(root, stagingRoot.Handle, batchId, euid);
                return;
            }

            if (record.State == "Completed")
            {
                // Keep a verified success addressable even when the receipt directory is unavailable.
                _sessions[record.BatchId] = new SessionHandle(record);
                if (!_receipts.ContainsKey(record.BatchId))
                {
                    var outcome = new FinaliseSessionResponse
                    {
                        FilesFinalised = true,
                        DisplayDestination = $"{record.DestinationName} / {record.TargetFolderName}",
                        FinalisedFiles = record.Files.Select(f => f.TargetFileName).ToList(),
                        LibraryRefreshStatus = "Queued",
                        LibraryRefreshMessage = "Upload completed before restart recovery."
                    };
                    PersistCompletionReceipt(root, record, outcome, configuration.SessionTtlHours);
                }

                batchDir.Dispose();
                _linuxFs.DeleteValidatedTree(root, stagingRoot.Handle, batchId, euid);
                _sessions.TryRemove(record.BatchId, out _);
                return;
            }

            if (record.State == "Publishing")
            {
                RecoverPublishingState(root, stagingRoot, batchDir, record, euid, configuration);
                return;
            }

            if (record.State == "Prepared")
            {
                RecoverPreparedState(root, batchDir, record, euid);
                _sessions[record.BatchId] = new SessionHandle(record);
                return;
            }

            if (record.State == "Preparing")
            {
                RecoverPreparingState(root, batchDir, record, euid);
            }
            else if (record.State == "Uploading")
            {
                ReconcileUploadingPartFiles(root, batchDir, record, euid);
            }

            if (record.State is "Uploading" or "Prepared" or "Failed")
            {
                PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
                _sessions[record.BatchId] = new SessionHandle(record);
                _logger.LogInformation("[MediaUpload] Recovered upload session {BatchId} ({State}).", record.BatchId, record.State);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Could not recover session {BatchId}.", batchId);
        }
    }

    private void RecoverPublishingState(
        PinnedDirectory root,
        PinnedDirectory stagingRoot,
        PinnedDirectory batchDir,
        UploadSessionRecord record,
        uint euid,
        PluginConfiguration configuration)
    {
        var stagedExists = _linuxFs.StatChildNoFollow(batchDir.Handle, StagedDirectoryName) is not null;
        if (stagedExists)
        {
            using var stagedParent = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            if (_linuxFs.StatChildNoFollow(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName) is not null)
            {
                // renameat2 did not happen before crash; recover cleanly to Prepared.
                RecoverPreparedState(root, batchDir, record, euid);
                if (record.State == "Prepared")
                {
                    PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
                }

                _sessions[record.BatchId] = new SessionHandle(record);
                return;
            }
        }

        // Staged folder disappeared during Publishing: verify exact inode publication in destination root.
        if (VerifyPublishedMovieMatchesBatch(root, record, euid))
        {
            var outcome = new FinaliseSessionResponse
            {
                FilesFinalised = true,
                DisplayDestination = $"{record.DestinationName} / {record.TargetFolderName}",
                FinalisedFiles = record.Files.Select(f => f.TargetFileName).ToList(),
                LibraryRefreshStatus = "Queued",
                LibraryRefreshMessage = "Published movie verified after server restart."
            };
            record.State = "Completed";
            _sessions[record.BatchId] = new SessionHandle(record);
            PersistCompletionReceipt(root, record, outcome, configuration.SessionTtlHours);
            batchDir.Dispose();
            _linuxFs.DeleteValidatedTree(root, stagingRoot.Handle, record.BatchId, euid);
            _logger.LogInformation("[MediaUpload] Recovered published movie batch {BatchId} as Completed receipt.", record.BatchId);
            _sessions.TryRemove(record.BatchId, out _);
            return;
        }

        record.State = "Failed";
        record.LastError = "Interrupted during publication and target could not be verified automatically.";
        PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
        _sessions[record.BatchId] = new SessionHandle(record);
    }

    private bool VerifyPublishedMovieMatchesBatch(PinnedDirectory root, UploadSessionRecord record, uint euid)
    {
        if (!record.StagedDirectoryInode.HasValue || record.StagedDirectoryInode.Value == 0)
        {
            return false;
        }

        var rootChildStat = _linuxFs.StatChildNoFollow(root.Handle, record.TargetFolderName);
        if (rootChildStat is null || !rootChildStat.Value.IsDirectory || rootChildStat.Value.Inode != record.StagedDirectoryInode.Value)
        {
            return false;
        }

        try
        {
            using var pubDir = _linuxFs.OpenChildDirectory(root, root.Handle, [record.TargetFolderName], createIfMissing: false, requireOwnedByCurrentUid: true);
            foreach (var file in record.Files)
            {
                using var opened = _linuxFs.OpenExistingRegularFile(root, pubDir.Handle, file.TargetFileName, readWrite: false, euid);
                if (opened.Stat.Size != file.TotalBytes)
                {
                    return false;
                }

                if (file.StagedInode.HasValue && opened.Stat.Inode != file.StagedInode.Value)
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

    private void RecoverPreparedState(PinnedDirectory root, PinnedDirectory batchDir, UploadSessionRecord record, uint euid)
    {
        try
        {
            using var stagedParent = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
            using var stagedMovie = _linuxFs.OpenChildDirectory(root, stagedParent.Handle, [string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName], createIfMissing: false, requireOwnedByCurrentUid: true);

            foreach (var file in record.Files)
            {
                using var opened = _linuxFs.OpenExistingRegularFile(root, stagedMovie.Handle, file.TargetFileName, readWrite: false, euid);
                if (opened.Stat.Size != file.TotalBytes)
                {
                    record.State = "Failed";
                    record.LastError = "Prepared staged files failed completeness verification; staging data preserved.";
                    PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
                    return;
                }

                file.CommittedBytes = file.TotalBytes;
                file.StagedInode ??= opened.Stat.Inode;
            }

            record.StagedDirectoryInode ??= stagedMovie.Stat.Inode;
            record.State = "Prepared";
            PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed to verify Prepared staging directory for batch {BatchId}.", record.BatchId);
            record.State = "Failed";
            record.LastError = "Prepared files are missing or inconsistent after restart.";
            PersistSessionAtomically(_linuxFs, batchDir.Handle, record);
        }
    }

    private void RecoverPreparingState(PinnedDirectory root, PinnedDirectory batchDir, UploadSessionRecord record, uint euid)
    {
        try
        {
            using var filesDir = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [FilesDirectoryName], createIfMissing: true, createMode: 0x1C0, requireOwnedByCurrentUid: true);

            if (_linuxFs.StatChildNoFollow(batchDir.Handle, StagedDirectoryName) is not null)
            {
                using var stagedParent = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [StagedDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
                if (_linuxFs.StatChildNoFollow(stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName) is not null)
                {
                    using var stagedMovie = _linuxFs.OpenChildDirectory(root, stagedParent.Handle, [string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName], createIfMissing: false, requireOwnedByCurrentUid: true);
                    foreach (var file in record.Files)
                    {
                        var partMissing = _linuxFs.StatChildNoFollow(filesDir.Handle, file.PartFileName) is null;
                        var stagedPresent = _linuxFs.StatChildNoFollow(stagedMovie.Handle, file.TargetFileName) is not null;
                        if (partMissing && stagedPresent)
                        {
                            _linuxFs.RenameNoReplace(stagedMovie.Handle, file.TargetFileName, filesDir.Handle, file.PartFileName);
                            using var restored = _linuxFs.OpenExistingRegularFile(root, filesDir.Handle, file.PartFileName, readWrite: false, euid);
                            _linuxFs.SetMode(restored.Handle, 0x180);
                        }
                    }

                    if (_linuxFs.EnumerateEntries(stagedMovie.Handle).Count != 0)
                    {
                        throw new InvalidDataException("Interrupted preparation has unresolved files; preserve for inspection.");
                    }

                    _linuxFs.DeleteValidatedTree(root, stagedParent.Handle, string.IsNullOrEmpty(record.PreparedFolderName) ? record.TargetFolderName : record.PreparedFolderName, euid);
                }

                _linuxFs.DeleteValidatedTree(root, batchDir.Handle, StagedDirectoryName, euid);
            }

            ReconcileUploadingPartFiles(root, batchDir, record, euid);
            if (record.Files.All(f => _linuxFs.StatChildNoFollow(filesDir.Handle, f.PartFileName) is not null && f.CommittedBytes == f.TotalBytes))
            {
                record.State = "Uploading";
                record.CommitNonce = string.Empty;
                record.StagedDirectoryInode = null;
                foreach (var f in record.Files)
                {
                    f.StagedInode = null;
                }
            }
            else
            {
                record.State = "Failed";
                record.LastError = "Interrupted during file preparation; surviving staging files were preserved.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed reconciling Preparing batch {BatchId}; preserving data as Failed.", record.BatchId);
            record.State = "Failed";
            record.LastError = "Interrupted during preparation; staging data preserved safely.";
        }
    }

    private void ReconcileUploadingPartFiles(PinnedDirectory root, PinnedDirectory batchDir, UploadSessionRecord record, uint euid)
    {
        using var filesDir = _linuxFs.OpenChildDirectory(root, batchDir.Handle, [FilesDirectoryName], createIfMissing: false, requireOwnedByCurrentUid: true);
        var chunkSize = record.ChunkSizeBytes > 0 ? record.ChunkSizeBytes : 8L * 1024L * 1024L;

        foreach (var file in record.Files)
        {
            if (_linuxFs.StatChildNoFollow(filesDir.Handle, file.PartFileName) is null)
            {
                file.CommittedBytes = 0;
                file.CommittedChunkCount = 0;
                continue;
            }

            using var opened = _linuxFs.OpenExistingRegularFile(root, filesDir.Handle, file.PartFileName, readWrite: true, euid);
            if (opened.Stat.Size > file.CommittedBytes)
            {
                _linuxFs.Truncate(opened.Handle, file.CommittedBytes);
                _linuxFs.FlushData(opened.Handle);
            }
            else if (opened.Stat.Size < file.CommittedBytes)
            {
                file.CommittedBytes = opened.Stat.Size / chunkSize * chunkSize;
                _linuxFs.Truncate(opened.Handle, file.CommittedBytes);
                _linuxFs.FlushData(opened.Handle);
            }

            // Reconcile verified chunk digest sidecar against CommittedBytes.
            if (!string.IsNullOrEmpty(file.DigestSidecarFileName)
                && _linuxFs.StatChildNoFollow(filesDir.Handle, file.DigestSidecarFileName) is not null)
            {
                using var dig = _linuxFs.OpenExistingRegularFile(root, filesDir.Handle, file.DigestSidecarFileName, readWrite: false, euid);
                var digestsOnDisk = (int)(dig.Stat.Size / DigestByteLength);
                var expectedFullChunks = file.CommittedBytes == file.TotalBytes
                    ? (int)((file.TotalBytes + chunkSize - 1) / chunkSize)
                    : (int)(file.CommittedBytes / chunkSize);

                if (digestsOnDisk < expectedFullChunks)
                {
                    // Rewind CommittedBytes cleanly to the last chunk with a persisted digest so resume stays verified.
                    file.CommittedBytes = (long)digestsOnDisk * chunkSize;
                    file.CommittedChunkCount = digestsOnDisk;
                    _linuxFs.Truncate(opened.Handle, file.CommittedBytes);
                    _linuxFs.FlushData(opened.Handle);
                }
                else
                {
                    file.CommittedChunkCount = expectedFullChunks;
                }
            }
            else if (file.CommittedBytes > 0)
            {
                record.State = "Failed";
                record.LastError = "Committed checksum journal is missing; staged data preserved for recovery.";
            }
        }
    }

    private int SweepStagingRootChildren(
        PinnedDirectory root,
        PinnedDirectory stagingRoot,
        uint euid,
        DateTimeOffset cutoff,
        DateTimeOffset now)
    {
        var removed = 0;
        foreach (var entry in _linuxFs.EnumerateEntries(stagingRoot.Handle))
        {
            if (string.Equals(entry.Name, DotIgnoreFileName, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(entry.Name, PathSecurityGuard.ReceiptsDirectoryName, StringComparison.Ordinal))
            {
                // Completion history is permanent: session TTL must not erase published success.
                continue;
            }

            if (!IsValidBatchId(entry.Name) || _sessions.ContainsKey(entry.Name))
            {
                continue;
            }

            var st = _linuxFs.StatChildNoFollow(stagingRoot.Handle, entry.Name);
            if (st is null || !st.Value.IsDirectory || st.Value.IsSymlink)
            {
                continue;
            }

            // Unknown or rejected records are preserved for explicit administrator inspection.
            // A GUID-shaped name and an old mtime do not establish plugin ownership.
        }

        return removed;
    }

    private void TryPersistSessionQuietly(UploadSessionRecord record)
    {
        try
        {
            using var ctx = OpenPinnedBatchContext(record, openFilesDir: false);
            PersistSessionAtomically(_linuxFs, ctx.BatchDir.Handle, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "[MediaUpload] Failed persisting intermediate state for batch {BatchId}.", record.BatchId);
        }
    }

    private static bool ValidateRecoveredRecord(UploadSessionRecord? record, string expectedBatchId, string expectedLocationPath)
    {
        if (record is null
            || !string.Equals(record.BatchId, expectedBatchId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(record.OwnerKey)
            || !record.OwnerKey.StartsWith("user:", StringComparison.Ordinal)
            || record.OwnerKey.Length != 37 || !Guid.TryParseExact(record.OwnerKey[5..], "N", out _)
            || !string.Equals(record.LibraryLocationPath, expectedLocationPath, StringComparison.Ordinal)
            || !PathSecurityGuard.TryValidateSafeSegment(record.TargetFolderName, out _)
            || (!string.IsNullOrEmpty(record.PreparedFolderName) && !PathSecurityGuard.TryValidateSafeSegment(record.PreparedFolderName, out _))
            || record.Files is null
            || record.Files.Count == 0
            || record.Files.Count > 1 + MovieNamingPlanner.MaxSubtitlesPerBatch
            || record.ChunkSizeBytes < 4L * 1024 * 1024
            || record.ChunkSizeBytes > 64L * 1024 * 1024
            || record.ChunkSizeBytes % (1024 * 1024) != 0)
        {
            return false;
        }

        var validStates = new HashSet<string>(StringComparer.Ordinal)
        {
            "Uploading", "Preparing", "Prepared", "Publishing", "Completed", "Cancelling", "Cancelled", "Failed"
        };
        if (!validStates.Contains(record.State))
        {
            return false;
        }

        var seenFileIds = new HashSet<string>(StringComparer.Ordinal);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in record.Files)
        {
            if (file is null
                || string.IsNullOrWhiteSpace(file.FileId)
                || file.FileId != "f" + seenFileIds.Count
                || file.DigestSidecarFileName != file.FileId + ".cdig"
                || file.PartFileName != file.FileId + ".part"
                || file.CommittedChunkCount != (file.CommittedBytes + record.ChunkSizeBytes - 1) / record.ChunkSizeBytes
                || (file.CommittedBytes != file.TotalBytes && file.CommittedBytes % record.ChunkSizeBytes != 0)
                || file.Fingerprint is null || file.Fingerprint.Length != 64 || !file.Fingerprint.All(Uri.IsHexDigit)
                || !seenFileIds.Add(file.FileId)
                || string.IsNullOrWhiteSpace(file.TargetFileName)
                || !PathSecurityGuard.TryValidateSafeSegment(file.TargetFileName, out _)
                || !seenTargets.Add(file.TargetFileName)
                || string.IsNullOrWhiteSpace(file.PartFileName)
                || file.PartFileName.Contains('/', StringComparison.Ordinal)
                || file.PartFileName.Contains("..", StringComparison.Ordinal)
                || file.TotalBytes <= 0 || file.TotalBytes > 4096L * 1024 * 1024 * 1024
                || file.CommittedBytes < 0
                || file.CommittedBytes > file.TotalBytes)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Disposes all pinned directory handles for an active batch operation together.
    /// </summary>
    public sealed class PinnedBatchContext : IDisposable
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PinnedBatchContext"/> class.
        /// </summary>
        /// <param name="root">Pinned authorized root directory.</param>
        /// <param name="stagingRoot">Pinned plugin staging root.</param>
        /// <param name="batchDir">Pinned batch directory.</param>
        /// <param name="filesDir">Optional pinned files directory.</param>
        public PinnedBatchContext(
            PinnedDirectory root,
            PinnedDirectory stagingRoot,
            PinnedDirectory batchDir,
            PinnedDirectory? filesDir)
        {
            Root = root;
            StagingRoot = stagingRoot;
            BatchDir = batchDir;
            FilesDir = filesDir;
        }

        /// <summary>
        /// Gets the pinned authorized library root.
        /// </summary>
        public PinnedDirectory Root { get; }

        /// <summary>
        /// Gets the pinned plugin staging root.
        /// </summary>
        public PinnedDirectory StagingRoot { get; }

        /// <summary>
        /// Gets the pinned batch directory.
        /// </summary>
        public PinnedDirectory BatchDir { get; }

        /// <summary>
        /// Gets the pinned batch <c>files</c> directory when requested.
        /// </summary>
        public PinnedDirectory? FilesDir { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            FilesDir?.Dispose();
            BatchDir.Dispose();
            StagingRoot.Dispose();
            Root.Dispose();
        }
    }

    /// <summary>
    /// Thread-safe runtime handle wrapping a persisted session with bounded per-file locks and cancellation coordination.
    /// </summary>
    public sealed class SessionHandle : IDisposable
    {
        private readonly Dictionary<string, SemaphoreSlim> _fileLocks;
        private readonly List<SemaphoreSlim> _orderedFileLocks;
        private readonly CancellationTokenSource _lifetimeCts = new();
        private int _activeOperations;

        /// <summary>
        /// Initializes a new instance of the <see cref="SessionHandle"/> class.
        /// </summary>
        /// <param name="record">Persisted session metadata.</param>
        public SessionHandle(UploadSessionRecord record)
        {
            Record = record ?? throw new ArgumentNullException(nameof(record));
            _fileLocks = new Dictionary<string, SemaphoreSlim>(record.Files.Count, StringComparer.Ordinal);
            _orderedFileLocks = new List<SemaphoreSlim>(record.Files.Count);

            foreach (var file in record.Files.OrderBy(f => f.FileId, StringComparer.Ordinal))
            {
                var sem = new SemaphoreSlim(1, 1);
                _fileLocks[file.FileId] = sem;
                _orderedFileLocks.Add(sem);
            }
        }

        /// <summary>
        /// Gets the persisted session metadata record.
        /// </summary>
        public UploadSessionRecord Record { get; }

        /// <summary>
        /// Gets the batch-level synchronization lock (always acquired AFTER per-file locks to maintain deadlock-free lock ordering).
        /// </summary>
        public SemaphoreSlim SyncLock { get; } = new(1, 1);

        /// <summary>
        /// Gets ordered per-file locks used by multi-file finalisation and cancellation.
        /// </summary>
        public IReadOnlyList<SemaphoreSlim> OrderedFileLocks => _orderedFileLocks;

        /// <summary>
        /// Gets a cancellation token cancelled whenever the session is cancelled or disposed.
        /// </summary>
        public CancellationToken LifetimeToken => _lifetimeCts.Token;

        /// <summary>
        /// Gets a value indicating whether any chunk, finalise, or cancel operation is currently executing.
        /// </summary>
        public bool HasActiveOperations => Volatile.Read(ref _activeOperations) > 0;

        /// <summary>
        /// Marks an active in-flight operation started.
        /// </summary>
        public void BeginOperation() => Interlocked.Increment(ref _activeOperations);

        /// <summary>
        /// Marks an active in-flight operation finished.
        /// </summary>
        public void EndOperation() => Interlocked.Decrement(ref _activeOperations);

        /// <summary>
        /// Signals all active streaming chunk writes in this batch to abort cleanly.
        /// </summary>
        public void CancelActiveWrites()
        {
            try
            {
                _lifetimeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Looks up a pre-allocated per-file lock without allocating for unknown attacker-supplied file IDs.
        /// </summary>
        /// <param name="fileId">Declared file ID.</param>
        /// <param name="fileLock">Pre-allocated SemaphoreSlim if valid.</param>
        /// <returns><c>true</c> if <paramref name="fileId"/> belongs to this batch.</returns>
        public bool TryGetFileLock(string? fileId, out SemaphoreSlim? fileLock)
        {
            if (string.IsNullOrEmpty(fileId))
            {
                fileLock = null;
                return false;
            }

            return _fileLocks.TryGetValue(fileId, out fileLock);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            CancelActiveWrites();
            _lifetimeCts.Dispose();
            SyncLock.Dispose();
            foreach (var sem in _orderedFileLocks)
            {
                sem.Dispose();
            }
        }
    }

    /// <summary>
    /// Outcome of session creation.
    /// </summary>
    /// <param name="Ok">True when created.</param>
    /// <param name="StatusCode">HTTP status code.</param>
    /// <param name="Session">Created session DTO when <paramref name="Ok"/> is true.</param>
    /// <param name="Error">Sanitized error message on failure.</param>
    public sealed record CreateSessionOutcome(bool Ok, int StatusCode, UploadSessionDto? Session, string? Error)
    {
        /// <summary>
        /// Returns a success outcome.
        /// </summary>
        /// <param name="session">Created session.</param>
        /// <returns>Outcome.</returns>
        public static CreateSessionOutcome Success(UploadSessionDto session) => new(true, 200, session, null);

        /// <summary>
        /// Returns a failure outcome.
        /// </summary>
        /// <param name="statusCode">HTTP status code.</param>
        /// <param name="error">Sanitized error description.</param>
        /// <returns>Outcome.</returns>
        public static CreateSessionOutcome Fail(int statusCode, string error) => new(false, statusCode, null, error);
    }
}
