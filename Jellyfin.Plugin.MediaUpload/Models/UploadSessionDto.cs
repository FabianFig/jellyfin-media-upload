using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Public status summary for an upload session (contains no raw filesystem paths or secrets).
/// </summary>
public sealed class UploadSessionDto
{
    /// <summary>
    /// Gets or sets the batch identifier.
    /// </summary>
    [JsonPropertyName("batchId")]
    public string BatchId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the opaque destination ID.
    /// </summary>
    [JsonPropertyName("destinationId")]
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the destination library display name.
    /// </summary>
    [JsonPropertyName("destinationName")]
    public string DestinationName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target movie folder name.
    /// </summary>
    [JsonPropertyName("folderName")]
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the chunk size in bytes.
    /// </summary>
    [JsonPropertyName("chunkSizeBytes")]
    public long ChunkSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the session state.
    /// </summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the last activity timestamp (UTC).
    /// </summary>
    [JsonPropertyName("lastActivityUtc")]
    public DateTimeOffset LastActivityUtc { get; set; }

    /// <summary>
    /// Gets or sets the total batch bytes.
    /// </summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    /// <summary>
    /// Gets or sets the total durably committed bytes across all files.
    /// </summary>
    [JsonPropertyName("committedBytes")]
    public long CommittedBytes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether staged files are ready to publish without re-uploading chunks.
    /// </summary>
    [JsonPropertyName("canResumeFromStaging")]
    public bool CanResumeFromStaging { get; set; }

    /// <summary>
    /// Gets or sets an optional sanitized status or recovery error message.
    /// </summary>
    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    /// <summary>
    /// Gets or sets the finalized outcome when <see cref="State"/> is <c>Completed</c>.
    /// </summary>
    [JsonPropertyName("outcome")]
    public FinaliseSessionResponse? Outcome { get; set; }

    /// <summary>
    /// Gets or sets per-file session status entries.
    /// </summary>
    [JsonPropertyName("files")]
    public List<UploadSessionFileDto> Files { get; set; } = new();
}
