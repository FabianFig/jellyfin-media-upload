using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Admin settings view of a discovered library location.
/// </summary>
public sealed class AdminDestinationConfigDto
{
    /// <summary>
    /// Gets or sets the opaque destination ID.
    /// </summary>
    [JsonPropertyName("destinationId")]
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library display name.
    /// </summary>
    [JsonPropertyName("libraryName")]
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the server path (only exposed on admin settings endpoints).
    /// </summary>
    [JsonPropertyName("locationPath")]
    public string LocationPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the library is a movie library.
    /// </summary>
    [JsonPropertyName("isMovieLibrary")]
    public bool IsMovieLibrary { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether uploads are enabled in plugin settings.
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the filesystem path is writable.
    /// </summary>
    [JsonPropertyName("isWritable")]
    public bool IsWritable { get; set; }

    /// <summary>
    /// Gets or sets a sanitized human-readable allowlist and mount status label.
    /// </summary>
    [JsonPropertyName("statusNote")]
    public string? StatusNote { get; set; }

    /// <summary>
    /// Gets or sets an additional sanitized reason explaining why the location is not writable.
    /// </summary>
    [JsonPropertyName("unwritableReason")]
    public string? UnwritableReason { get; set; }
}
