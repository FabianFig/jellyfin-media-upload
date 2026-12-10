using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Optional parameters supplied to <c>POST /MediaUpload/Sessions/{batchId}/Finalise</c>.
/// </summary>
public sealed class FinaliseUploadRequest
{
    /// <summary>
    /// Gets or sets an optional replacement folder name when resolving a publication conflict on a prepared batch.
    /// </summary>
    [JsonPropertyName("folderName")]
    public string? FolderName { get; set; }
}
