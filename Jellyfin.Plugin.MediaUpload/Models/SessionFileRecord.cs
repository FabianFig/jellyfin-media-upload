using System.Collections.Generic;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Persisted state of a single file inside an upload session.
/// </summary>
public sealed class SessionFileRecord
{
    /// <summary>
    /// Gets or sets the unique file identifier within the batch.
    /// </summary>
    public string FileId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the client correlation key.
    /// </summary>
    public string ClientKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the role (<c>"video"</c> or <c>"subtitle"</c>).
    /// </summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the original local filename.
    /// </summary>
    public string OriginalFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the planned target filename inside the movie folder.
    /// </summary>
    public string TargetFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the expected total byte length.
    /// </summary>
    public long TotalBytes { get; set; }

    /// <summary>
    /// Gets or sets the number of bytes durably committed to disk.
    /// </summary>
    public long CommittedBytes { get; set; }

    /// <summary>
    /// Gets or sets the local content fingerprint used for reload file verification.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the relative staged partial file name inside the batch <c>files</c> directory.
    /// </summary>
    public string PartFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the relative binary chunk digest log filename inside the batch <c>files</c> directory.
    /// </summary>
    public string DigestSidecarFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the count of committed chunks whose SHA-256 digests are persisted in the sidecar log.
    /// </summary>
    public int CommittedChunkCount { get; set; }

    /// <summary>
    /// Gets or sets the kernel inode bound during finalisation preparation to detect completed publications after crashes.
    /// </summary>
    public ulong? StagedInode { get; set; }
}
