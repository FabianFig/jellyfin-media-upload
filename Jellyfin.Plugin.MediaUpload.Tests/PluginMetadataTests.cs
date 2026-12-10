using Jellyfin.Plugin.MediaUpload.Configuration;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public class PluginMetadataTests
{
    [Fact]
    public void ConfigurationDefaults_MatchApprovedSpecification()
    {
        var cfg = new PluginConfiguration();

        Assert.False(cfg.AllowlistInitialized);
        Assert.Empty(cfg.AllowedDestinations);
        Assert.Equal(8, cfg.ChunkSizeMiB);
        Assert.Equal(100, cfg.MaxUploadSizeGiB);
        Assert.Equal(20, cfg.MinimumFreeSpaceReserveGiB);
        Assert.Equal(24, cfg.SessionTtlHours);
        Assert.False(cfg.DefaultNormalizeVideoFilename);
        Assert.True(cfg.TriggerTargetedRefresh);
        Assert.Contains(".mkv", cfg.AllowedVideoExtensions, StringComparison.Ordinal);
        Assert.Contains(".srt", cfg.AllowedSubtitleExtensions, StringComparison.Ordinal);
    }
}
