using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Input description for a local file selected by the user.
/// </summary>
public sealed class PlanFileInput
{
    /// <summary>
    /// Gets or sets a client-local correlation key.
    /// </summary>
    [JsonPropertyName("clientKey")]
    public string ClientKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the original local filename.
    /// </summary>
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the byte length of the local file.
    /// </summary>
    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets an optional explicit subtitle language code override (empty = auto/unspecified).
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user explicitly specified <see cref="Language"/> (including clearing it to empty).
    /// </summary>
    [JsonPropertyName("languageExplicitlySet")]
    public bool LanguageExplicitlySet { get; set; }

    /// <summary>
    /// Gets or sets an optional override for the <c>default</c> subtitle flag.
    /// </summary>
    [JsonPropertyName("isDefault")]
    public bool? IsDefault { get; set; }

    /// <summary>
    /// Gets or sets an optional override for the <c>forced</c> subtitle flag.
    /// </summary>
    [JsonPropertyName("isForced")]
    public bool? IsForced { get; set; }

    /// <summary>
    /// Gets or sets an optional override for the hearing-impaired flag (<c>""</c>, <c>"hi"</c>, <c>"sdh"</c>, or <c>"cc"</c>).
    /// </summary>
    [JsonPropertyName("hearingImpairedFlag")]
    public string? HearingImpairedFlag { get; set; }

    /// <summary>
    /// Gets or sets an optional local SHA-256 fingerprint (used at session creation for reload verification).
    /// </summary>
    [JsonPropertyName("fingerprint")]
    public string? Fingerprint { get; set; }
}
