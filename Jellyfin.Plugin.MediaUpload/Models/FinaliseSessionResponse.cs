using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Result returned after completing a batch finalisation.
/// </summary>
public sealed class FinaliseSessionResponse
{
    /// <summary>
    /// Gets or sets a value indicating whether all files were safely committed to the destination movie folder.
    /// </summary>
    [JsonPropertyName("filesFinalised")]
    public bool FilesFinalised { get; set; }

    /// <summary>
    /// Gets or sets the relative destination display path (e.g. <c>Movies / Inception (2010)</c>).
    /// </summary>
    [JsonPropertyName("displayDestination")]
    public string DisplayDestination { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the finalized filenames inside the movie folder.
    /// </summary>
    [JsonPropertyName("finalisedFiles")]
    public List<string> FinalisedFiles { get; set; } = new();

    /// <summary>
    /// Gets or sets the library indexing status (<c>Queued</c>, <c>Triggered</c>, <c>Skipped</c>, or <c>Warning</c>).
    /// </summary>
    [JsonPropertyName("libraryRefreshStatus")]
    public string LibraryRefreshStatus { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an informative library refresh message (failures never indicate file loss).
    /// </summary>
    [JsonPropertyName("libraryRefreshMessage")]
    public string? LibraryRefreshMessage { get; set; }
}
