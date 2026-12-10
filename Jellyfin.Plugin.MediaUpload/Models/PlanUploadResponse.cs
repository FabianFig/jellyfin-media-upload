using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Plan preview and validation result returned by <c>POST /MediaUpload/Plan</c>.
/// </summary>
public sealed class PlanUploadResponse
{
    /// <summary>
    /// Gets or sets a value indicating whether the batch plan is valid and ready to upload.
    /// </summary>
    [JsonPropertyName("isValid")]
    public bool IsValid { get; set; }

    /// <summary>
    /// Gets or sets the opaque destination ID.
    /// </summary>
    [JsonPropertyName("destinationId")]
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library display name.
    /// </summary>
    [JsonPropertyName("destinationName")]
    public string DestinationName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the parsed movie title.
    /// </summary>
    [JsonPropertyName("extractedTitle")]
    public string ExtractedTitle { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the parsed release year, if detected.
    /// </summary>
    [JsonPropertyName("extractedYear")]
    public int? ExtractedYear { get; set; }

    /// <summary>
    /// Gets or sets the resolved movie folder name.
    /// </summary>
    [JsonPropertyName("folderName")]
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the relative display path (e.g. <c>Movies / Inception (2010)</c>).
    /// </summary>
    [JsonPropertyName("displayDestination")]
    public string DisplayDestination { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total batch size in bytes.
    /// </summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the destination folder already exists on disk.
    /// </summary>
    [JsonPropertyName("destinationCollision")]
    public bool DestinationCollision { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether enough disk space is available after reserves.
    /// </summary>
    [JsonPropertyName("hasSufficientSpace")]
    public bool HasSufficientSpace { get; set; }

    /// <summary>
    /// Gets or sets the validation errors blocking upload.
    /// </summary>
    [JsonPropertyName("errors")]
    public List<string> Errors { get; set; } = new();

    /// <summary>
    /// Gets or sets the planned files.
    /// </summary>
    [JsonPropertyName("files")]
    public List<PlannedFileDto> Files { get; set; } = new();
}
