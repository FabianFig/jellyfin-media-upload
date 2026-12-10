using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Paginated response of server-verified chunk digests for a resumable session file.
/// </summary>
public sealed class FileChecksumsResponse
{
    /// <summary>
    /// Gets or sets the file identifier.
    /// </summary>
    [JsonPropertyName("fileId")]
    public string FileId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets total committed chunks verified on disk.
    /// </summary>
    [JsonPropertyName("totalCommittedChunks")]
    public int TotalCommittedChunks { get; set; }

    /// <summary>
    /// Gets or sets total committed bytes.
    /// </summary>
    [JsonPropertyName("committedBytes")]
    public long CommittedBytes { get; set; }

    /// <summary>
    /// Gets or sets the chunk digest entries for the requested page.
    /// </summary>
    [JsonPropertyName("chunks")]
    public IReadOnlyList<ChunkChecksumDto> Chunks { get; set; } = Array.Empty<ChunkChecksumDto>();
}
