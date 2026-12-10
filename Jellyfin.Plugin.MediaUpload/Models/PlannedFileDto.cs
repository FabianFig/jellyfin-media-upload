using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Planned file entry returned by <c>POST /MediaUpload/Plan</c>.
/// </summary>
public sealed class PlannedFileDto
{
    /// <summary>
    /// Gets or sets the client correlation key.
    /// </summary>
    [JsonPropertyName("clientKey")]
    public string ClientKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the role (<c>"video"</c> or <c>"subtitle"</c>).
    /// </summary>
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the original local filename.
    /// </summary>
    [JsonPropertyName("originalFileName")]
    public string OriginalFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the planned target filename inside the movie folder.
    /// </summary>
    [JsonPropertyName("targetFileName")]
    public string TargetFileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the byte length.
    /// </summary>
    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the resolved subtitle language code (empty if unspecified).
    /// </summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the subtitle is marked <c>.default</c>.
    /// </summary>
    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the subtitle is marked <c>.forced</c>.
    /// </summary>
    [JsonPropertyName("isForced")]
    public bool IsForced { get; set; }

    /// <summary>
    /// Gets or sets the hearing-impaired flag (<c>""</c>, <c>"hi"</c>, <c>"sdh"</c>, or <c>"cc"</c>).
    /// </summary>
    [JsonPropertyName("hearingImpairedFlag")]
    public string HearingImpairedFlag { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets per-file validation error if invalid or colliding.
    /// </summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }
}
