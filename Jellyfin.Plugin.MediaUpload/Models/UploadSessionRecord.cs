using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Crash-consistently persisted upload batch metadata (<c>session.json</c>).
/// </summary>
public sealed class UploadSessionRecord
{
    /// <summary>
    /// Gets or sets the durable staging folder name, independent of publication collision overrides.
    /// </summary>
    public string PreparedFolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the batch session identifier.
    /// </summary>
    public string BatchId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the hashed/opaque owner key (user ID or hashed API key).
    /// </summary>
    public string OwnerKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the opaque destination identifier.
    /// </summary>
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the destination display name.
    /// </summary>
    public string DestinationName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library root path on the server.
    /// </summary>
    public string LibraryLocationPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the shared underlying filesystem key.
    /// </summary>
    public string FilesystemKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the validated target movie folder name.
    /// </summary>
    public string TargetFolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the configured chunk size in bytes for this batch.
    /// </summary>
    public long ChunkSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the lifecycle state (<c>Uploading</c>, <c>Preparing</c>, <c>Prepared</c>, <c>Publishing</c>, <c>Completed</c>, <c>Cancelling</c>, <c>Cancelled</c>, <c>Failed</c>).
    /// </summary>
    public string State { get; set; } = "Uploading";

    /// <summary>
    /// Gets or sets the finalisation commit nonce generated when preparing publication.
    /// </summary>
    public string CommitNonce { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the staged movie directory inode captured prior to publication.
    /// </summary>
    public ulong? StagedDirectoryInode { get; set; }

    /// <summary>
    /// Gets or sets the pinned root device major ID captured at creation.
    /// </summary>
    public uint RootDeviceMajor { get; set; }

    /// <summary>
    /// Gets or sets the pinned root device minor ID captured at creation.
    /// </summary>
    public uint RootDeviceMinor { get; set; }

    /// <summary>
    /// Gets or sets the pinned root directory inode captured at creation.
    /// </summary>
    public ulong RootInode { get; set; }

    /// <summary>
    /// Gets or sets an informative error summary persisted if recovery/finalisation fails.
    /// </summary>
    public string? LastError { get; set; }

    /// <summary>
    /// Gets or sets the creation timestamp (UTC).
    /// </summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the last activity timestamp (UTC).
    /// </summary>
    public DateTimeOffset LastActivityUtc { get; set; }

    /// <summary>
    /// Gets or sets the files belonging to this batch.
    /// </summary>
    public List<SessionFileRecord> Files { get; set; } = new();
}
