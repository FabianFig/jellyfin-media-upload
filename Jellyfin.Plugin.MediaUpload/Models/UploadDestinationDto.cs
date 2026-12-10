using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Upload destination summary returned to the upload UI (contains no raw filesystem paths).
/// </summary>
public sealed class UploadDestinationDto
{
    /// <summary>
    /// Gets or sets the opaque server-generated destination identifier.
    /// </summary>
    [JsonPropertyName("destinationId")]
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the library display label.
    /// </summary>
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin library name.
    /// </summary>
    [JsonPropertyName("libraryName")]
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the destination is writable.
    /// </summary>
    [JsonPropertyName("isWritable")]
    public bool IsWritable { get; set; }

    /// <summary>
    /// Gets or sets the reason if the destination is not writable.
    /// </summary>
    [JsonPropertyName("unwritableReason")]
    public string? UnwritableReason { get; set; }

    /// <summary>
    /// Gets or sets the available free bytes on the underlying filesystem.
    /// </summary>
    [JsonPropertyName("availableBytes")]
    public long AvailableBytes { get; set; }

    /// <summary>
    /// Gets or sets the effective free bytes after subtracting active session reservations and reserve floor.
    /// </summary>
    [JsonPropertyName("effectiveAvailableBytes")]
    public long EffectiveAvailableBytes { get; set; }
}
