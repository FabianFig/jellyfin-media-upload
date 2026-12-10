using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Atomic administrative settings and destination allowlist update payload.
/// </summary>
public sealed class AdminSettingsUpdateRequest
{
    /// <summary>
    /// Gets or sets the configured chunk size in MiB (4–64).
    /// </summary>
    [JsonPropertyName("chunkSizeMiB")]
    public int ChunkSizeMiB { get; set; }

    /// <summary>
    /// Gets or sets the maximum single-file size in GiB (0 = unlimited).
    /// </summary>
    [JsonPropertyName("maxUploadSizeGiB")]
    public int MaxUploadSizeGiB { get; set; }

    /// <summary>
    /// Gets or sets the minimum free disk space reserve in GiB.
    /// </summary>
    [JsonPropertyName("minimumFreeSpaceReserveGiB")]
    public int MinimumFreeSpaceReserveGiB { get; set; }

    /// <summary>
    /// Gets or sets the session inactivity TTL in hours (1–720).
    /// </summary>
    [JsonPropertyName("sessionTtlHours")]
    public int SessionTtlHours { get; set; }

    /// <summary>
    /// Gets or sets the maximum concurrent sessions (1–16).
    /// </summary>
    [JsonPropertyName("maxConcurrentSessions")]
    public int MaxConcurrentSessions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether video filenames normalize by default.
    /// </summary>
    [JsonPropertyName("defaultNormalizeVideoFilename")]
    public bool DefaultNormalizeVideoFilename { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether targeted library refresh runs after finalisation.
    /// </summary>
    [JsonPropertyName("triggerTargetedRefresh")]
    public bool TriggerTargetedRefresh { get; set; }

    /// <summary>
    /// Gets or sets allowed comma-separated video extensions.
    /// </summary>
    [JsonPropertyName("allowedVideoExtensions")]
    public string AllowedVideoExtensions { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets allowed comma-separated subtitle extensions.
    /// </summary>
    [JsonPropertyName("allowedSubtitleExtensions")]
    public string AllowedSubtitleExtensions { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets explicitly enabled destination IDs.
    /// </summary>
    [JsonPropertyName("enabledDestinationIds")]
    public List<string> EnabledDestinationIds { get; set; } = new();
}
