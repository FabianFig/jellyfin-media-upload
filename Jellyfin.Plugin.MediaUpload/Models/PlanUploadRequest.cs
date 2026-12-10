using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Request payload for <c>POST /MediaUpload/Plan</c>.
/// </summary>
public sealed class PlanUploadRequest
{
    /// <summary>
    /// Gets or sets the opaque target destination ID.
    /// </summary>
    [JsonPropertyName("destinationId")]
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the selected files (1 movie + 0..N subtitles).
    /// </summary>
    [JsonPropertyName("files")]
    public List<PlanFileInput> Files { get; set; } = new();

    /// <summary>
    /// Gets or sets an optional user-edited destination movie folder name.
    /// </summary>
    [JsonPropertyName("folderName")]
    public string? FolderName { get; set; }

    /// <summary>
    /// Gets or sets an optional user-edited video filename (stem or full filename).
    /// </summary>
    [JsonPropertyName("videoFileName")]
    public string? VideoFileName { get; set; }

    /// <summary>
    /// Gets or sets an optional override to normalize the video filename to <c>Title (Year).ext</c>.
    /// </summary>
    [JsonPropertyName("normalizeVideoFilename")]
    public bool? NormalizeVideoFilename { get; set; }
}
