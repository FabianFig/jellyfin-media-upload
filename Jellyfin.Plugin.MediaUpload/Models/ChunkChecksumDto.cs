using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Server-verified chunk SHA-256 checkpoint entry for resume verification.
/// </summary>
public sealed class ChunkChecksumDto
{
    /// <summary>
    /// Gets or sets the zero-based chunk index.
    /// </summary>
    [JsonPropertyName("chunkIndex")]
    public int ChunkIndex { get; set; }

    /// <summary>
    /// Gets or sets the byte start offset of this chunk.
    /// </summary>
    [JsonPropertyName("offset")]
    public long Offset { get; set; }

    /// <summary>
    /// Gets or sets the byte length of this chunk.
    /// </summary>
    [JsonPropertyName("length")]
    public long Length { get; set; }

    /// <summary>
    /// Gets or sets the lowercase hex SHA-256 digest persisted on commit.
    /// </summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}
