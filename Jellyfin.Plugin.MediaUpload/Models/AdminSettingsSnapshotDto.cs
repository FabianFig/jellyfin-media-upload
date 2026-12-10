using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.MediaUpload.Models;

/// <summary>
/// Full administrative settings snapshot returned by <c>GET /MediaUpload/Settings</c>.
/// </summary>
public sealed class AdminSettingsSnapshotDto
{
    /// <summary>
    /// Gets or sets the configured chunk size in MiB.
    /// </summary>
    [JsonPropertyName("chunkSizeMiB")]
    public int ChunkSizeMiB { get; set; }

    /// <summary>
    /// Gets or sets the maximum upload file size in GiB.
    /// </summary>
    [JsonPropertyName("maxUploadSizeGiB")]
    public int MaxUploadSizeGiB { get; set; }

    /// <summary>
    /// Gets or sets the minimum free disk space reserve in GiB.
    /// </summary>
    [JsonPropertyName("minimumFreeSpaceReserveGiB")]
    public int MinimumFreeSpaceReserveGiB { get; set; }

    /// <summary>
    /// Gets or sets the session expiration TTL in hours.
    /// </summary>
    [JsonPropertyName("sessionTtlHours")]
    public int SessionTtlHours { get; set; }

    /// <summary>
    /// Gets or sets the maximum concurrent sessions allowed.
    /// </summary>
    [JsonPropertyName("maxConcurrentSessions")]
    public int MaxConcurrentSessions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether video filenames default to normalized <c>Title (Year)</c>.
    /// </summary>
    [JsonPropertyName("defaultNormalizeVideoFilename")]
    public bool DefaultNormalizeVideoFilename { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether targeted library refresh is enabled.
    /// </summary>
    [JsonPropertyName("triggerTargetedRefresh")]
    public bool TriggerTargetedRefresh { get; set; }

    /// <summary>
    /// Gets or sets the comma-separated video extensions allowlist.
    /// </summary>
    [JsonPropertyName("allowedVideoExtensions")]
    public string AllowedVideoExtensions { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the comma-separated subtitle extensions allowlist.
    /// </summary>
    [JsonPropertyName("allowedSubtitleExtensions")]
    public string AllowedSubtitleExtensions { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets all discovered Jellyfin library locations and their allowlist status.
    /// </summary>
    [JsonPropertyName("locations")]
    public IReadOnlyList<AdminDestinationConfigDto> Locations { get; set; } = Array.Empty<AdminDestinationConfigDto>();
}
