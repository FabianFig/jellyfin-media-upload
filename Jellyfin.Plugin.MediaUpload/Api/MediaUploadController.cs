using System;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaUpload.Api;

/// <summary>
/// Authenticated administrator-only API controller for Media Upload.
/// Strictly requires an identifiable interactive Jellyfin administrator user (rejecting generic API keys).
/// </summary>
[ApiController]
[Route("MediaUpload")]
[Authorize(Policy = RequiresElevationPolicy)]
[Produces(MediaTypeNames.Application.Json)]
public sealed class MediaUploadController : ControllerBase
{
    private const string RequiresElevationPolicy = "RequiresElevation";

    private readonly LibraryCatalogService _catalogService;
    private readonly UploadSessionStore _sessionStore;
    private readonly AtomicCommitService _commitService;
    private readonly IUserManager _userManager;
    private readonly ILinuxFs _linuxFs;
    private readonly ILogger<MediaUploadController> _logger;
    private Func<PluginConfiguration> _configProvider = static () => Plugin.Instance?.Configuration ?? new PluginConfiguration();
    private Action<PluginConfiguration> _configSaver = SavePluginConfig;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaUploadController"/> class.
    /// </summary>
    /// <param name="catalogService">Library catalog service.</param>
    /// <param name="sessionStore">Persistent session store.</param>
    /// <param name="commitService">Atomic publication and refresh service.</param>
    /// <param name="userManager">Jellyfin user manager.</param>
    /// <param name="linuxFs">Linux-native filesystem abstraction.</param>
    /// <param name="logger">Logger.</param>
    public MediaUploadController(
        LibraryCatalogService catalogService,
        UploadSessionStore sessionStore,
        AtomicCommitService commitService,
        IUserManager userManager,
        ILinuxFs linuxFs,
        ILogger<MediaUploadController> logger)
    {
        _catalogService = catalogService;
        _sessionStore = sessionStore;
        _commitService = commitService;
        _userManager = userManager;
        _linuxFs = linuxFs;
        _logger = logger;
    }

    internal void OverrideConfigurationAccessForTests(
        Func<PluginConfiguration> provider,
        Action<PluginConfiguration> saver)
    {
        _configProvider = provider;
        _configSaver = saver;
    }

    /// <summary>
    /// Returns upload runtime limits, enabled movie destinations, and resumable sessions belonging to the authenticated admin user.
    /// </summary>
    /// <returns>Bootstrap configuration payload.</returns>
    [HttpGet("Bootstrap")]
    public ActionResult<UploadBootstrapDto> GetBootstrap()
    {
        if (!TryAuthorizeAdminUser(out _, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        var destinations = _catalogService.GetUploadDestinations(cfg, _configSaver);
        var chunkMb = Math.Clamp(cfg.ChunkSizeMiB, 4, 64);

        return Ok(new UploadBootstrapDto
        {
            ChunkSizeBytes = (long)chunkMb * 1024L * 1024L,
            MaxFileSizeBytes = cfg.MaxUploadSizeGiB > 0 ? (long)cfg.MaxUploadSizeGiB * 1024L * 1024L * 1024L : 0,
            DefaultNormalizeVideoFilename = cfg.DefaultNormalizeVideoFilename,
            AllowedVideoExtensions = PathSecurityGuard.ParseExtensions(cfg.AllowedVideoExtensions).Order().ToList(),
            AllowedSubtitleExtensions = PathSecurityGuard.ParseExtensions(cfg.AllowedSubtitleExtensions).Order().ToList(),
            Destinations = destinations.Select(d =>
            {
                var reserved = _sessionStore.GetReservedRemainingBytes(cfg, d.FilesystemKey);
                var reserveBytes = Math.Max(0L, (long)cfg.MinimumFreeSpaceReserveGiB) * 1024L * 1024L * 1024L;
                var usable = Math.Max(0, d.AvailableBytes - reserved - reserveBytes);

                return new UploadDestinationDto
                {
                    DestinationId = d.DestinationId,
                    LibraryName = d.LibraryName,
                    DisplayName = d.DisplayName,
                    IsWritable = d.IsWritable,
                    UnwritableReason = d.UnwritableReason,
                    AvailableBytes = d.AvailableBytes,
                    EffectiveAvailableBytes = usable
                };
            }).ToList()
        });
    }

    /// <summary>
    /// Returns plugin configuration and discovered library locations with explicit enablement and writability diagnostics.
    /// </summary>
    /// <returns>Admin settings snapshot.</returns>
    [HttpGet("Settings")]
    public ActionResult<AdminSettingsSnapshotDto> GetSettings()
    {
        if (!TryAuthorizeAdminUser(out _, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        return Ok(BuildSettingsSnapshot(cfg));
    }

    /// <summary>
    /// Atomically validates and saves all plugin settings alongside the explicit movie destination allowlist.
    /// </summary>
    /// <param name="request">Combined settings and allowlist update request.</param>
    /// <returns>Updated settings snapshot.</returns>
    [HttpPut("Settings")]
    public ActionResult<AdminSettingsSnapshotDto> UpdateSettings([FromBody] AdminSettingsUpdateRequest? request)
    {
        if (!TryAuthorizeAdminUser(out _, out var deny))
        {
            return deny!;
        }

        if (request is null)
        {
            return BadRequest(new { error = "Settings payload is required." });
        }

        var cfg = _configProvider();
        if (!_catalogService.TryUpdateSettingsAtomically(cfg, request, out var err, _configSaver))
        {
            return BadRequest(new { error = err });
        }

        return Ok(BuildSettingsSnapshot(cfg));
    }

    /// <summary>
    /// Previews and validates a movie upload plan without writing any staging files.
    /// </summary>
    /// <param name="request">Plan request payload.</param>
    /// <returns>Validated plan summary including collision and disk-space status.</returns>
    [HttpPost("Plan")]
    public ActionResult<PlanUploadResponse> PlanUpload([FromBody] PlanUploadRequest? request)
    {
        if (!TryAuthorizeAdminUser(out _, out var deny))
        {
            return deny!;
        }

        if (request is null)
        {
            return BadRequest(new { error = "Upload plan request is required." });
        }

        var cfg = _configProvider();
        _catalogService.TryResolveWritableDestination(cfg, request.DestinationId, out var dest, out var destErr);
        var reserved = dest is not null ? _sessionStore.GetReservedRemainingBytes(cfg, dest.FilesystemKey) : 0;

        try
        {
            var plan = MovieNamingPlanner.BuildPlan(request, dest, destErr, cfg, reserved);
            return Ok(plan);
        }
        catch (LinuxNativeFs.UnsupportedNativeOperationException ex)
        {
            _logger.LogError(ex, "[MediaUpload] Unsupported native Linux operation while planning upload.");
            return StatusCode(500, new { error = "Server filesystem does not support required secure descriptor checks." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "[MediaUpload] Filesystem inspection failure while planning upload.");
            return StatusCode(500, new { error = "Unable to inspect target destination availability." });
        }
    }

    /// <summary>
    /// Allocates and persists a new crash-consistent upload session inside destination staging.
    /// </summary>
    /// <param name="request">Validated upload plan input with file fingerprints.</param>
    /// <returns>Created session metadata.</returns>
    [HttpPost("Sessions")]
    public ActionResult<UploadSessionDto> CreateSession([FromBody] PlanUploadRequest? request)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        if (request is null)
        {
            return BadRequest(new { error = "Upload session payload is required." });
        }

        var cfg = _configProvider();
        try
        {
            var outcome = _sessionStore.CreateSession(ownerKey, request, cfg);
            if (!outcome.Ok)
            {
                return StatusCode(outcome.StatusCode, new { error = outcome.Error });
            }

            return Ok(outcome.Session);
        }
        catch (LinuxNativeFs.UnsupportedNativeOperationException ex)
        {
            _logger.LogError(ex, "[MediaUpload] Unsupported native filesystem primitive creating session.");
            return StatusCode(500, new { error = "Server filesystem does not support required secure staging operations." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogError(ex, "[MediaUpload] Failed creating upload session.");
            return StatusCode(500, new { error = "Unable to allocate staging directory on target destination." });
        }
    }

    /// <summary>
    /// Lists incomplete or pending-finalisation upload batches owned by the authenticated administrator.
    /// </summary>
    /// <returns>List of owned resumable sessions.</returns>
    [HttpGet("Sessions")]
    public ActionResult<object> ListSessions()
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        var list = _sessionStore.GetSessionsForOwner(cfg, ownerKey);
        return Ok(new { sessions = list });
    }

    /// <summary>
    /// Retrieves current batch state or completed outcome receipt for an owned session.
    /// </summary>
    /// <param name="batchId">Batch identifier.</param>
    /// <returns>Session or completed receipt summary.</returns>
    [HttpGet("Sessions/{batchId}")]
    public async Task<ActionResult<UploadSessionDto>> GetSession(string batchId)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        if (!_sessionStore.TryGetOwnedBatchOrReceipt(cfg, batchId, ownerKey, out var handle, out var receipt, out var status, out var error))
        {
            return StatusCode(status, new { error });
        }

        if (receipt is not null)
        {
            return Ok(UploadSessionStore.ToCompletedSessionDto(receipt));
        }

        await handle!.SyncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return Ok(UploadSessionStore.ToDto(handle.Record));
        }
        finally
        {
            handle.SyncLock.Release();
        }
    }

    /// <summary>
    /// Returns paginated server-persisted chunk SHA-256 digests so a reloaded client can verify reselected local files before resuming.
    /// </summary>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="fileId">File identifier within the batch.</param>
    /// <param name="startChunk">Starting chunk index (default 0).</param>
    /// <param name="maxCount">Maximum digest entries to return (1-2048).</param>
    /// <returns>Paginated committed chunk digests.</returns>
    [HttpGet("Sessions/{batchId}/Files/{fileId}/Checksums")]
    public async Task<ActionResult<FileChecksumsResponse>> GetFileChunkChecksums(
        string batchId,
        string fileId,
        [FromQuery] int startChunk = 0,
        [FromQuery] int maxCount = 512)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        if (!_sessionStore.TryGetOwnedHandle(cfg, batchId, ownerKey, out var handle, out var status, out var error))
        {
            return StatusCode(status, new { error });
        }

        if (!handle!.TryGetFileLock(fileId, out var fileLock) || fileLock is null)
        {
            return NotFound(new { error = "File entry not found in session." });
        }

        await fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await handle.SyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var file = handle.Record.Files.FirstOrDefault(f => string.Equals(f.FileId, fileId, StringComparison.Ordinal));
                if (file is null)
                {
                    return NotFound(new { error = "File entry not found in session." });
                }

                return Ok(_sessionStore.ReadChunkChecksums(handle, file, startChunk, maxCount));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogError(ex, "[MediaUpload] Failed reading chunk digest sidecar for batch {BatchId} file {FileId}.", batchId, fileId);
                return StatusCode(500, new { error = "Unable to read committed chunk digests for session." });
            }
            finally
            {
                handle.SyncLock.Release();
            }
        }
        finally
        {
            fileLock.Release();
        }
    }

    /// <summary>
    /// Streams a raw HTTP chunk onto pinned staged storage with <c>fdatasync</c>, optional SHA-256 verification, and persistent digest logging.
    /// </summary>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="fileId">File identifier.</param>
    /// <param name="cancellationToken">Request cancellation token.</param>
    /// <returns>Committed offset and SHA-256 digest summary.</returns>
    [HttpPatch("Sessions/{batchId}/Files/{fileId}")]
    [HttpPut("Sessions/{batchId}/Files/{fileId}")]
    [HttpPut("Sessions/{batchId}/Files/{fileId}/Chunk")]
    [DisableRequestSizeLimit]
    public async Task<ActionResult<object>> UploadChunk(string batchId, string fileId, CancellationToken cancellationToken)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        if (!_sessionStore.TryGetOwnedHandle(cfg, batchId, ownerKey, out var handle, out var status, out var error))
        {
            return StatusCode(status, new { error });
        }

        if (!handle!.TryGetFileLock(fileId, out var fileLock) || fileLock is null)
        {
            return NotFound(new { error = "File entry not found in session." });
        }

        var hasOffsetHeader = Request.Headers.TryGetValue("X-MediaUpload-Offset", out var rawOffset)
            && !string.IsNullOrWhiteSpace(rawOffset);
        var hasLengthHeader = Request.Headers.TryGetValue("X-MediaUpload-Length", out var rawLength)
            && !string.IsNullOrWhiteSpace(rawLength);
        var hasContentRange = Request.Headers.TryGetValue("Content-Range", out var rawRange)
            && !string.IsNullOrWhiteSpace(rawRange);

        long offset;
        long declaredChunkLength;

        if (hasContentRange)
        {
            if (!ChunkStreamWriter.TryParseContentRange(rawRange.ToString(), out var rangeStart, out var rangeEnd, out var rangeTotal))
            {
                return BadRequest(new { error = "Invalid Content-Range header." });
            }

            var targetFile = handle.Record.Files.FirstOrDefault(f => string.Equals(f.FileId, fileId, StringComparison.Ordinal));
            if (targetFile is not null && rangeTotal != targetFile.TotalBytes)
            {
                return BadRequest(new { error = "Content-Range total size disagrees with session." });
            }

            offset = rangeStart;
            declaredChunkLength = rangeEnd - rangeStart + 1;

            if (hasOffsetHeader && (!long.TryParse(rawOffset.ToString(), out var hdrOff) || hdrOff != offset))
            {
                return BadRequest(new { error = "X-MediaUpload-Offset disagrees with Content-Range." });
            }

            if (hasLengthHeader && (!long.TryParse(rawLength.ToString(), out var hdrLen) || hdrLen != declaredChunkLength))
            {
                return BadRequest(new { error = "X-MediaUpload-Length disagrees with Content-Range." });
            }
        }
        else if (hasOffsetHeader && hasLengthHeader)
        {
            if (!long.TryParse(rawOffset.ToString(), out offset) || offset < 0)
            {
                return BadRequest(new { error = "Valid non-negative X-MediaUpload-Offset header is required." });
            }

            if (!long.TryParse(rawLength.ToString(), out declaredChunkLength) || declaredChunkLength <= 0)
            {
                return BadRequest(new { error = "Valid positive X-MediaUpload-Length header is required." });
            }
        }
        else
        {
            return BadRequest(new { error = "Content-Range header or X-MediaUpload-Offset/Length headers are required." });
        }

        string? expectedSha256 = null;
        if (Request.Headers.TryGetValue("X-MediaUpload-Chunk-Sha256", out var rawHash) && !string.IsNullOrWhiteSpace(rawHash))
        {
            expectedSha256 = rawHash.ToString().Trim();
        }

        var maxChunkBytes = (long)Math.Clamp(cfg.ChunkSizeMiB, 4, 64) * 1024L * 1024L;
        if (handle.Record.ChunkSizeBytes > 0)
        {
            maxChunkBytes = Math.Max(maxChunkBytes, handle.Record.ChunkSizeBytes);
        }

        if (declaredChunkLength > maxChunkBytes || (Request.ContentLength.HasValue && Request.ContentLength.Value > maxChunkBytes))
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Chunk exceeds configured maximum chunk size." });
        }

        handle.BeginOperation();
        try
        {
            if (handle.LifetimeToken.IsCancellationRequested)
            {
                return Conflict(new { error = "Upload session is cancelling or closed." });
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.LifetimeToken);
            try
            {
                await fileLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (handle.LifetimeToken.IsCancellationRequested)
            {
                return Conflict(new { error = "Upload session was cancelled." });
            }

            try
            {
                string partFileName;
                long totalFileBytes;
                long currentCommitted;
                long sessionChunkSize;

                await handle.SyncLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                try
                {
                    var rec = handle.Record;
                    if (rec.State != "Uploading")
                    {
                        return Conflict(new { error = $"Upload session is '{rec.State}' and no longer accepting chunks." });
                    }

                    if (!_catalogService.TryResolveWritableDestination(cfg, rec.DestinationId, out _, out var revErr))
                    {
                        return StatusCode(409, new { error = revErr });
                    }

                    var file = rec.Files.FirstOrDefault(f => string.Equals(f.FileId, fileId, StringComparison.Ordinal));
                    if (file is null)
                    {
                        return NotFound(new { error = "File entry not found in session." });
                    }

                    sessionChunkSize = rec.ChunkSizeBytes > 0 ? rec.ChunkSizeBytes : maxChunkBytes;
                    if (offset < file.CommittedBytes)
                    {
                        return Conflict(new
                        {
                            error = "Chunk offset was already committed.",
                            committedBytes = file.CommittedBytes,
                            alreadyCommitted = true
                        });
                    }

                    if (offset > file.CommittedBytes)
                    {
                        return Conflict(new
                        {
                            error = "Chunk offset is ahead of committed file progress.",
                            committedBytes = file.CommittedBytes,
                            alreadyCommitted = false
                        });
                    }

                    if (offset % sessionChunkSize != 0)
                    {
                        return Conflict(new
                        {
                            error = "Chunk offset does not align to session chunk boundary.",
                            committedBytes = file.CommittedBytes,
                            alreadyCommitted = false
                        });
                    }

                    var remaining = file.TotalBytes - offset;
                    if (remaining <= 0)
                    {
                        return Conflict(new
                        {
                            error = "File has already received all bytes.",
                            committedBytes = file.CommittedBytes,
                            alreadyCommitted = true
                        });
                    }

                    if (declaredChunkLength > remaining || (declaredChunkLength < sessionChunkSize && offset + declaredChunkLength != file.TotalBytes))
                    {
                        return BadRequest(new { error = "Chunk length does not match expected boundary for file tail." });
                    }

                    if (!_sessionStore.CheckLiveCapacityAndMount(cfg, handle, declaredChunkLength, out var capErr, out var capStatus))
                    {
                        return StatusCode(capStatus, new { error = capErr });
                    }

                    partFileName = file.PartFileName;
                    totalFileBytes = file.TotalBytes;
                    currentCommitted = file.CommittedBytes;
                }
                finally
                {
                    handle.SyncLock.Release();
                }

                UploadSessionStore.PinnedBatchContext pinnedCtx;
                try
                {
                    pinnedCtx = _sessionStore.OpenPinnedBatchContext(handle.Record, openFilesDir: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _logger.LogError(ex, "[MediaUpload] Pinned staging directory check failed on chunk write for batch {BatchId}.", batchId);
                    return StatusCode(409, new { error = "Staging directory or destination mount is unavailable." });
                }

                using (pinnedCtx)
                {
                    var writeResult = await ChunkStreamWriter.WriteChunkPinnedAsync(
                        _linuxFs,
                        pinnedCtx.Root,
                        pinnedCtx.FilesDir!.Handle,
                        partFileName,
                        offset,
                        declaredChunkLength,
                        totalFileBytes,
                        Request.ContentLength,
                        sessionChunkSize,
                        expectedSha256,
                        Request.Body,
                        _logger,
                        linkedCts.Token).ConfigureAwait(false);

                    if (!writeResult.Ok)
                    {
                        return StatusCode(writeResult.StatusCode, new { error = writeResult.ErrorMessage });
                    }

                    await handle.SyncLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (handle.LifetimeToken.IsCancellationRequested || handle.Record.State != "Uploading")
                        {
                            return Conflict(new { error = "Upload session is no longer active." });
                        }

                        var file = handle.Record.Files.FirstOrDefault(f => string.Equals(f.FileId, fileId, StringComparison.Ordinal));
                        if (file is null || file.CommittedBytes != currentCommitted)
                        {
                            return Conflict(new { error = "Session file state changed unexpectedly." });
                        }

                        var chunkIdx = (int)(offset / sessionChunkSize);
                        var previousCommitted = file.CommittedBytes;
                        try
                        {
                            file.CommittedBytes = writeResult.NewCommittedBytes;
                            _sessionStore.PersistCommittedChunkState(
                                pinnedCtx,
                                handle.Record,
                                file,
                                chunkIdx,
                                writeResult.ChunkSha256Bytes!);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                        {
                            file.CommittedBytes = previousCommitted;
                            file.CommittedChunkCount = chunkIdx;
                            _logger.LogError(ex, "[MediaUpload] Failed persisting committed metadata for batch {BatchId} file {FileId}.", batchId, fileId);
                            return StatusCode(500, new { error = "Failed durably persisting committed chunk metadata." });
                        }

                        var batchCommitted = handle.Record.Files.Sum(f => f.CommittedBytes);
                        return Ok(new
                        {
                            committedBytes = file.CommittedBytes,
                            fileCommittedBytes = file.CommittedBytes,
                            committedChunkCount = file.CommittedChunkCount,
                            sessionCommittedBytes = batchCommitted,
                            totalBytes = file.TotalBytes,
                            chunkSha256 = writeResult.ChunkSha256Hex,
                            alreadyCommitted = false
                        });
                    }
                    finally
                    {
                        handle.SyncLock.Release();
                    }
                }
            }
            finally
            {
                fileLock.Release();
            }
        }
        finally
        {
            handle.EndOperation();
        }
    }

    /// <summary>
    /// Finalises a completed upload batch into its destination library directory and verifies Jellyfin discovery.
    /// Safe to retry idempotently after lost responses or naming conflict overrides.
    /// </summary>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="request">Optional folder rename payload to resolve a <c>409</c> collision.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Publication outcome DTO.</returns>
    [HttpPost("Sessions/{batchId}/Finalise")]
    public async Task<ActionResult<FinaliseSessionResponse>> FinaliseSession(
        string batchId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FinaliseUploadRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        if (!_sessionStore.TryGetOwnedBatchOrReceipt(cfg, batchId, ownerKey, out var handle, out var receipt, out var status, out var error))
        {
            return StatusCode(status, new { error });
        }

        if (receipt is not null)
        {
            return Ok(receipt.Outcome);
        }

        var outcome = await _commitService.FinaliseAsync(handle!, cfg, request, cancellationToken).ConfigureAwait(false);
        if (!outcome.Ok)
        {
            return StatusCode(outcome.StatusCode, new { error = outcome.Error });
        }

        return Ok(outcome.Response);
    }

    /// <summary>
    /// Cancels an active or prepared session, aborting in-flight chunk writes and removing staging files cleanly.
    /// </summary>
    /// <param name="batchId">Batch identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>204 No Content on successful cancellation.</returns>
    [HttpDelete("Sessions/{batchId}")]
    public async Task<IActionResult> CancelSession(string batchId, CancellationToken cancellationToken)
    {
        if (!TryAuthorizeAdminUser(out var ownerKey, out var deny))
        {
            return deny!;
        }

        var cfg = _configProvider();
        if (!_sessionStore.TryGetOwnedHandle(cfg, batchId, ownerKey, out var handle, out var status, out var error))
        {
            return StatusCode(status, new { error });
        }

        var (ok, cancelStatus, cancelError) = await _sessionStore.CancelSessionAsync(handle!, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return StatusCode(cancelStatus, new { error = cancelError });
        }

        return NoContent();
    }

    private AdminSettingsSnapshotDto BuildSettingsSnapshot(PluginConfiguration cfg)
    {
        var locations = _catalogService.GetAdminLocations(cfg, _configSaver);
        return new AdminSettingsSnapshotDto
        {
            ChunkSizeMiB = cfg.ChunkSizeMiB,
            MaxUploadSizeGiB = cfg.MaxUploadSizeGiB,
            MinimumFreeSpaceReserveGiB = cfg.MinimumFreeSpaceReserveGiB,
            SessionTtlHours = cfg.SessionTtlHours,
            MaxConcurrentSessions = cfg.MaxConcurrentSessions,
            DefaultNormalizeVideoFilename = cfg.DefaultNormalizeVideoFilename,
            TriggerTargetedRefresh = cfg.TriggerTargetedRefresh,
            AllowedVideoExtensions = cfg.AllowedVideoExtensions,
            AllowedSubtitleExtensions = cfg.AllowedSubtitleExtensions,
            Locations = locations.Select(l => new AdminDestinationConfigDto
            {
                DestinationId = l.DestinationId,
                LibraryName = l.LibraryName,
                LocationPath = l.LocationPath,
                IsMovieLibrary = l.IsMovieLibrary,
                Enabled = l.Enabled,
                IsWritable = l.IsWritable,
                UnwritableReason = l.UnwritableReason,
                StatusNote = FormatStatusNote(l)
            }).ToList()
        };
    }

    private static string FormatStatusNote(LibraryCatalogService.ResolvedUploadDestination location)
    {
        if (!location.IsMovieLibrary)
        {
            return "Non-movie library (always excluded)";
        }

        if (!location.IsWritable)
        {
            return $"Read-only / unavailable ({location.UnwritableReason ?? "not writable"})";
        }

        return location.Enabled
            ? "Enabled (writable)"
            : "Disabled (writable — enable in allowlist to accept uploads)";
    }

    private bool TryAuthorizeAdminUser(out string ownerKey, out ActionResult? failureResult)
    {
        ownerKey = string.Empty;

        if (User?.Identity?.IsAuthenticated != true)
        {
            failureResult = Unauthorized();
            return false;
        }

        if (string.Equals(User.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase))
        {
            failureResult = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Generic API key authentication is rejected for Media Upload. Sign in through the Jellyfin web interface as an administrator." });
            return false;
        }

        var rawUserId = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(rawUserId, out var userGuid) || userGuid == Guid.Empty)
        {
            failureResult = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "An identifiable administrator user session is required." });
            return false;
        }

        var user = _userManager.GetUserById(userGuid);
        if (user is null)
        {
            failureResult = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Authenticated administrator user could not be verified." });
            return false;
        }

        var isDisabled = user.Permissions.Any(p => p.Kind == PermissionKind.IsDisabled && p.Value);
        var isAdmin = user.Permissions.Any(p => p.Kind == PermissionKind.IsAdministrator && p.Value);
        if (isDisabled || !isAdmin)
        {
            failureResult = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Active Jellyfin administrator privileges are required." });
            return false;
        }

        ownerKey = UploadSessionStore.GetOwnerKey(User);
        if (string.IsNullOrEmpty(ownerKey))
        {
            failureResult = StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Unable to bind upload ownership to authenticated administrator." });
            return false;
        }

        failureResult = null;
        return true;
    }

    private static void SavePluginConfig(PluginConfiguration cfg)
    {
        Plugin.Instance?.UpdateConfiguration(cfg);
    }
}
