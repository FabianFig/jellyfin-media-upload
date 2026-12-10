using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MediaUpload.Configuration;

/// <summary>
/// Configuration for the Media Upload plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        AllowlistInitialized = false;
        AllowedDestinations = new List<AllowedDestinationConfig>();
        ChunkSizeMiB = 8;
        MaxUploadSizeGiB = 100;
        MinimumFreeSpaceReserveGiB = 20;
        SessionTtlHours = 24;
        MaxConcurrentSessions = 4;
        DefaultNormalizeVideoFilename = false;
        TriggerTargetedRefresh = true;
        AllowedVideoExtensions = ".mkv,.mp4,.avi,.mov,.m4v,.webm,.ts,.m2ts,.mpg,.mpeg,.wmv,.flv,.ogm,.ogv,.divx,.iso,.img";
        AllowedSubtitleExtensions = ".srt,.ass,.ssa,.vtt,.sub,.sup,.mks,.smi,.sami";
    }

    /// <summary>
    /// Gets or sets a value indicating whether the initial writable movie library allowlist has been seeded.
    /// </summary>
    public bool AllowlistInitialized { get; set; }

    /// <summary>
    /// Gets or sets the configured destination allowlist entries.
    /// </summary>
    public List<AllowedDestinationConfig> AllowedDestinations { get; set; }

    /// <summary>
    /// Gets or sets the upload chunk size in MiB (clamped to 4–64 MiB).
    /// </summary>
    public int ChunkSizeMiB { get; set; }

    /// <summary>
    /// Gets or sets the maximum single-file upload size in GiB (0 disables cap; default 100 GiB).
    /// </summary>
    public int MaxUploadSizeGiB { get; set; }

    /// <summary>
    /// Gets or sets the minimum free disk space reserve in GiB preserved on destination filesystems.
    /// </summary>
    public int MinimumFreeSpaceReserveGiB { get; set; }

    /// <summary>
    /// Gets or sets the inactivity expiration window in hours for incomplete upload sessions.
    /// </summary>
    public int SessionTtlHours { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of simultaneous incomplete upload sessions allowed.
    /// </summary>
    public int MaxConcurrentSessions { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether video filenames default to normalized "Title (Year)" instead of preserving the original filename.
    /// </summary>
    public bool DefaultNormalizeVideoFilename { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a targeted Jellyfin library refresh runs after finalisation.
    /// </summary>
    public bool TriggerTargetedRefresh { get; set; }

    /// <summary>
    /// Gets or sets the comma-separated allowlist of video extensions.
    /// </summary>
    public string AllowedVideoExtensions { get; set; }

    /// <summary>
    /// Gets or sets the comma-separated allowlist of subtitle extensions.
    /// </summary>
    public string AllowedSubtitleExtensions { get; set; }
}
