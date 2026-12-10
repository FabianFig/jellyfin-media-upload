using Jellyfin.Plugin.MediaUpload.Services;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public class FilesystemTopologyServiceTests
{
    [Fact]
    public void MatchMountInfoLines_DetectsSharedUnderlyingDeviceAndReadOnlyFlag()
    {
        var lines = new[]
        {
            "708 685 252:0 /srv/jellyfin/config /config rw,relatime - ext4 /dev/mapper/vg-lv rw",
            "713 685 8:32 /media /data/storage-media ro,noatime - ext4 /dev/sdc rw",
            "721 685 8:6 /Movies-Arabic /media/arabicfilms rw,noatime - xfs /dev/sda6 rw",
            "724 685 8:6 /Movies /media/movies rw,noatime - xfs /dev/sda6 rw",
            "725 685 8:6 /Shows /media/shows ro,noatime - xfs /dev/sda6 rw"
        };

        var movies = FilesystemTopologyService.MatchMountInfoLines("/media/movies", lines);
        var arabic = FilesystemTopologyService.MatchMountInfoLines("/media/arabicfilms", lines);
        var shows = FilesystemTopologyService.MatchMountInfoLines("/media/shows", lines);
        var storage = FilesystemTopologyService.MatchMountInfoLines("/data/storage-media/movies", lines);

        Assert.NotNull(movies);
        Assert.NotNull(arabic);
        Assert.NotNull(shows);
        Assert.NotNull(storage);

        Assert.Equal("8:6", movies!.DeviceId);
        Assert.Equal("8:6", arabic!.DeviceId);
        Assert.False(movies.IsReadOnly);
        Assert.False(arabic.IsReadOnly);
        Assert.True(shows!.IsReadOnly);
        Assert.Equal("8:32", storage!.DeviceId);
        Assert.True(storage.IsReadOnly);
    }
}
