namespace Jellyfin.Plugin.MediaUpload.Configuration;

/// <summary>
/// Represents an explicitly configured library destination location.
/// </summary>
public class AllowedDestinationConfig
{
    /// <summary>
    /// Gets or sets the opaque server-generated destination identifier.
    /// </summary>
    public string DestinationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin virtual folder item identifier.
    /// </summary>
    public string LibraryItemId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display name of the Jellyfin library.
    /// </summary>
    public string LibraryName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the server filesystem path for this library location.
    /// </summary>
    public string LocationPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether uploads to this destination are enabled.
    /// </summary>
    public bool Enabled { get; set; }
}
