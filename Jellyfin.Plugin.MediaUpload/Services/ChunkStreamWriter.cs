using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Streams incoming HTTP chunk bodies directly onto validated pinned Linux descriptors,
/// computing incremental SHA-256 digests and invoking <c>fdatasync</c> before acknowledging committed offsets.
/// </summary>
public sealed class ChunkStreamWriter
{
    private const int BufferSizeBytes = 131072;

    /// <summary>
    /// Parses a standard HTTP <c>Content-Range</c> header of the form <c>bytes start-end/total</c>.
    /// </summary>
    /// <param name="rawHeader">Raw header string.</param>
    /// <param name="start">Parsed 64-bit inclusive start offset.</param>
    /// <param name="endInclusive">Parsed 64-bit inclusive end offset.</param>
    /// <param name="total">Parsed 64-bit total file length.</param>
    /// <returns><c>true</c> if syntactically valid and internally consistent.</returns>
    public static bool TryParseContentRange(string? rawHeader, out long start, out long endInclusive, out long total)
    {
        start = 0;
        endInclusive = 0;
        total = 0;

        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            return false;
        }

        var parts = rawHeader.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var slashSplit = parts[1].Split('/', 2);
        if (slashSplit.Length != 2)
        {
            return false;
        }

        var dashSplit = slashSplit[0].Split('-', 2);
        if (dashSplit.Length != 2)
        {
            return false;
        }

        if (!long.TryParse(dashSplit[0], NumberStyles.None, CultureInfo.InvariantCulture, out start)
            || !long.TryParse(dashSplit[1], NumberStyles.None, CultureInfo.InvariantCulture, out endInclusive)
            || !long.TryParse(slashSplit[1], NumberStyles.None, CultureInfo.InvariantCulture, out total))
        {
            return false;
        }

        return start >= 0 && endInclusive >= start && total > 0 && endInclusive < total;
    }

    /// <summary>
    /// Streams a chunk onto a pinned <c>.part</c> descriptor via <c>openat2</c>, verifies optional chunk SHA-256,
    /// truncates uncommitted tails on interruption, and flushes durably via <c>fdatasync</c>.
    /// </summary>
    /// <param name="linuxFs">Native Linux filesystem abstraction.</param>
    /// <param name="pinnedRoot">Pinned library root.</param>
    /// <param name="filesDirHandle">Pinned batch <c>files</c> directory handle.</param>
    /// <param name="partFileName">Validated single-segment part filename.</param>
    /// <param name="expectedOffset">Expected committed byte offset.</param>
    /// <param name="expectedChunkLength">Expected chunk byte count.</param>
    /// <param name="totalFileBytes">Declared total file length.</param>
    /// <param name="declaredContentLength">Optional HTTP <c>Content-Length</c>.</param>
    /// <param name="maxChunkBytes">Maximum allowed chunk size.</param>
    /// <param name="expectedChunkSha256">Optional client-supplied 64-hex SHA-256 of chunk bytes.</param>
    /// <param name="bodyStream">Incoming HTTP stream.</param>
    /// <param name="logger">Optional server logger for detailed failure diagnostics.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result with committed offset and digest or sanitized error.</returns>
    public static async Task<ChunkWriteResult> WriteChunkPinnedAsync(
        ILinuxFs linuxFs,
        PinnedDirectory pinnedRoot,
        SafeFileHandle filesDirHandle,
        string partFileName,
        long expectedOffset,
        long expectedChunkLength,
        long totalFileBytes,
        long? declaredContentLength,
        long maxChunkBytes,
        string? expectedChunkSha256,
        Stream bodyStream,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(linuxFs);
        ArgumentNullException.ThrowIfNull(pinnedRoot);
        ArgumentNullException.ThrowIfNull(filesDirHandle);
        ArgumentNullException.ThrowIfNull(bodyStream);

        if (expectedOffset < 0 || expectedChunkLength <= 0 || expectedOffset + expectedChunkLength > totalFileBytes)
        {
            return ChunkWriteResult.Fail(400, "Invalid byte range for target file.");
        }

        if (expectedChunkLength > maxChunkBytes)
        {
            return ChunkWriteResult.Fail(413, "Chunk exceeds maximum configured chunk size.");
        }

        if (declaredContentLength.HasValue && declaredContentLength.Value != expectedChunkLength)
        {
            return ChunkWriteResult.Fail(400, "Content-Length does not match Content-Range length.");
        }

        if (string.IsNullOrWhiteSpace(expectedChunkSha256))
        {
            return ChunkWriteResult.Fail(400, "X-MediaUpload-Chunk-Sha256 is required.");
        }

        string? normalizedExpectedSha = null;
        if (!string.IsNullOrWhiteSpace(expectedChunkSha256))
        {
            var trimmed = expectedChunkSha256.Trim();
            if (trimmed.Length != 64 || !IsLowerOrUpperHex(trimmed))
            {
                return ChunkWriteResult.Fail(400, "Invalid X-MediaUpload-Chunk-Sha256 header format.");
            }

            normalizedExpectedSha = trimmed.ToLowerInvariant();
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSizeBytes);
        try
        {
            var euid = linuxFs.GetEffectiveUid();
            using var opened = linuxFs.OpenExistingRegularFile(pinnedRoot, filesDirHandle, partFileName, readWrite: true, euid);

            if (opened.Stat.Size < expectedOffset)
            {
                return ChunkWriteResult.Fail(409, "Partial file on disk is shorter than expected offset.");
            }

            if (opened.Stat.Size > expectedOffset)
            {
                linuxFs.Truncate(opened.Handle, expectedOffset);
                linuxFs.FlushData(opened.Handle);
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(opened.Handle, FileAccess.ReadWrite, bufferSize: 81920, isAsync: false);
            fs.Seek(expectedOffset, SeekOrigin.Begin);

            long written = 0;
            try
            {
                while (written < expectedChunkLength)
                {
                    var remaining = expectedChunkLength - written;
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await bodyStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        RollbackUncommittedTail(linuxFs, fs, opened.Handle, expectedOffset);
                        return ChunkWriteResult.Fail(400, "Unexpected end of request body before declared chunk length completed.");
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hasher.AppendData(buffer.AsSpan(0, read));
                    written += read;
                }

                var extraRead = await bodyStream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                if (extraRead > 0)
                {
                    RollbackUncommittedTail(linuxFs, fs, opened.Handle, expectedOffset);
                    return ChunkWriteResult.Fail(400, "Request body exceeded declared Content-Range byte count.");
                }

                var digestBytes = hasher.GetHashAndReset();
                var actualHex = Convert.ToHexString(digestBytes).ToLowerInvariant();
                if (normalizedExpectedSha is not null && !string.Equals(actualHex, normalizedExpectedSha, StringComparison.Ordinal))
                {
                    RollbackUncommittedTail(linuxFs, fs, opened.Handle, expectedOffset);
                    return ChunkWriteResult.Fail(422, "Uploaded chunk digest mismatch.");
                }

                await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                linuxFs.FlushData(opened.Handle);

                return ChunkWriteResult.Success(expectedOffset + written, digestBytes, actualHex);
            }
            catch (OperationCanceledException)
            {
                RollbackUncommittedTail(linuxFs, fs, opened.Handle, expectedOffset);
                return ChunkWriteResult.Fail(499, "Chunk upload was cancelled.");
            }
            catch (IOException ex)
            {
                logger?.LogWarning(ex, "[MediaUpload] Storage I/O failure writing chunk for {PartFile} at {Offset}.", partFileName, expectedOffset);
                RollbackUncommittedTailSafe(linuxFs, opened.Handle, expectedOffset);
                return ChunkWriteResult.Fail(507, "Disk write error while saving uploaded chunk.");
            }
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning(ex, "[MediaUpload] Path/descriptor validation failure opening part file {PartFile}.", partFileName);
            return ChunkWriteResult.Fail(400, "Staged file failed safety verification.");
        }
        catch (UnauthorizedAccessException ex)
        {
            logger?.LogWarning(ex, "[MediaUpload] Permission/ownership error opening part file {PartFile}.", partFileName);
            return ChunkWriteResult.Fail(403, "Staged file permission check failed.");
        }
        catch (IOException ex)
        {
            logger?.LogWarning(ex, "[MediaUpload] Unable to open or inspect part file {PartFile}.", partFileName);
            return ChunkWriteResult.Fail(507, "Unable to access staged upload file.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Drains up to <paramref name="maxDrainBytes"/> from a rejected request body so HTTP keep-alive stays healthy.
    /// </summary>
    /// <param name="bodyStream">Request body stream.</param>
    /// <param name="maxDrainBytes">Maximum bytes to discard.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task.</returns>
    public static async Task DrainBoundedAsync(Stream bodyStream, long maxDrainBytes, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32768);
        try
        {
            long drained = 0;
            while (drained < maxDrainBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, maxDrainBytes - drained);
                var read = await bodyStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                drained += read;
            }
        }
        catch (IOException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void RollbackUncommittedTail(ILinuxFs linuxFs, FileStream fs, SafeFileHandle handle, long expectedOffset)
    {
        fs.Flush(flushToDisk: false);
        linuxFs.Truncate(handle, expectedOffset);
        linuxFs.FlushData(handle);
    }

    private static void RollbackUncommittedTailSafe(ILinuxFs linuxFs, SafeFileHandle handle, long expectedOffset)
    {
        try
        {
            linuxFs.Truncate(handle, expectedOffset);
            linuxFs.FlushData(handle);
        }
        catch (IOException)
        {
        }
    }

    private static bool IsLowerOrUpperHex(string value)
    {
        foreach (var ch in value)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F')))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Result of a chunk write attempt.
    /// </summary>
    /// <param name="Ok">True when chunk is durably persisted.</param>
    /// <param name="StatusCode">HTTP status code on failure (200 on success).</param>
    /// <param name="NewCommittedBytes">Updated committed byte offset when <paramref name="Ok"/> is true.</param>
    /// <param name="ChunkSha256Bytes">32-byte raw SHA-256 digest of the committed chunk.</param>
    /// <param name="ChunkSha256Hex">64-char hex SHA-256 digest of the committed chunk.</param>
    /// <param name="ErrorMessage">Sanitized error description on failure.</param>
    public sealed record ChunkWriteResult(
        bool Ok,
        int StatusCode,
        long NewCommittedBytes,
        byte[]? ChunkSha256Bytes,
        string? ChunkSha256Hex,
        string? ErrorMessage)
    {
        /// <summary>
        /// Creates a success result.
        /// </summary>
        /// <param name="committedBytes">New committed byte offset.</param>
        /// <param name="sha256Bytes">32-byte chunk digest.</param>
        /// <param name="sha256Hex">Lowercase hex chunk digest.</param>
        /// <returns>Success result.</returns>
        public static ChunkWriteResult Success(long committedBytes, byte[] sha256Bytes, string sha256Hex)
            => new(true, 200, committedBytes, sha256Bytes, sha256Hex, null);

        /// <summary>
        /// Creates a failure result.
        /// </summary>
        /// <param name="statusCode">HTTP status code.</param>
        /// <param name="error">Sanitized error message.</param>
        /// <returns>Failure result.</returns>
        public static ChunkWriteResult Fail(int statusCode, string error)
            => new(false, statusCode, 0, null, null, error);
    }
}
