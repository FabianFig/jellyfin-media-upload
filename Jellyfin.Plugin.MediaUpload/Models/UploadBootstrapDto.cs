using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Upload client runtime settings returned by <c>GET /MediaUpload/Bootstrap</c>.
/// </summary>
public sealed class UploadBootstrapDto
{
    /// <summary>
    /// Gets or sets the configured chunk size in bytes.
    /// </summary>
    [JsonPropertyName("chunkSizeBytes")]
    public long ChunkSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the maximum single-file size in bytes (0 = unlimited).
    /// </summary>
    [JsonPropertyName("maxFileSizeBytes")]
    public long MaxFileSizeBytes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether video normalization is enabled by default.
    /// </summary>
    [JsonPropertyName("defaultNormalizeVideoFilename")]
    public bool DefaultNormalizeVideoFilename { get; set; }

    /// <summary>
    /// Gets or sets the allowed video extensions.
    /// </summary>
    [JsonPropertyName("allowedVideoExtensions")]
    public IReadOnlyList<string> AllowedVideoExtensions { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets the allowed subtitle extensions.
    /// </summary>
    [JsonPropertyName("allowedSubtitleExtensions")]
    public IReadOnlyList<string> AllowedSubtitleExtensions { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets available upload destinations.
    /// </summary>
    [JsonPropertyName("destinations")]
    public IReadOnlyList<UploadDestinationDto> Destinations { get; set; } = Array.Empty<UploadDestinationDto>();
}
