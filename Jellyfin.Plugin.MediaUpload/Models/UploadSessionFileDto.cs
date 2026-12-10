using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Public status summary of a single file inside an upload session.
/// </summary>
public sealed class UploadSessionFileDto
{
    /// <summary>
    /// Gets or sets the server-generated file ID.
    /// </summary>
    [JsonPropertyName("fileId")]
    public string FileId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the client correlation key.
    /// </summary>
    [JsonPropertyName("clientKey")]
    public string ClientKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the role (<c>"video"</c> or <c>"subtitle"</c>).
    /// </summary>
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the original local filename.
    /// </summary>
    [JsonPropertyName("originalFileName")]
    public string OriginalFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target filename inside the movie folder.
    /// </summary>
    [JsonPropertyName("targetFileName")]
    public string TargetFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total byte length.
    /// </summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    /// <summary>
    /// Gets or sets the committed byte count on disk.
    /// </summary>
    [JsonPropertyName("committedBytes")]
    public long CommittedBytes { get; set; }

    /// <summary>
    /// Gets or sets the number of committed chunks whose digests exist on disk.
    /// </summary>
    [JsonPropertyName("committedChunkCount")]
    public int CommittedChunkCount { get; set; }

    /// <summary>
    /// Gets or sets the client-provided local content fingerprint.
    /// </summary>
    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = string.Empty;
}
