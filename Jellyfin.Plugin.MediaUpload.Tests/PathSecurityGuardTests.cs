using System;
using System.IO;
using Jellyfin.Plugin.MediaUpload.Services;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class PathSecurityGuardTests : IDisposable
{
    private readonly string _tempDir;

    public PathSecurityGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "jf-mu-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".grab")]
    [InlineData(".ignore")]
    [InlineData(".hidden")]
    [InlineData("foo/bar")]
    [InlineData("foo\\bar")]
    [InlineData("foo\0bar")]
    [InlineData("bad.")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("movie.mkv.part")]
    [InlineData("bad<name>")]
    [InlineData("bad:name")]
    [InlineData("bad*name?")]
    public void TryValidateSafeSegment_RejectsMaliciousOrReservedNames(string candidate)
    {
        Assert.False(PathSecurityGuard.TryValidateSafeSegment(candidate, out _));
    }

    [Theory]
    [InlineData("Inception (2010)")]
    [InlineData("الناصر صلاح الدين (1963)")]
    [InlineData("Star Wars; Episode V - The Empire Strikes Back (1980)")]
    [InlineData("24.Saa'a.Hob.1974.DVDRip.avi")]
    public void TryValidateSafeSegment_AcceptsValidUnicodeAndReleaseNames(string candidate)
    {
        Assert.True(PathSecurityGuard.TryValidateSafeSegment(candidate, out var err), err);
    }

    [Fact]
    public void SanitizeSegmentPreserveUnicode_PreservesArabicWithoutTransliteration()
    {
        var result = PathSecurityGuard.SanitizeSegmentPreserveUnicode("فيلم: عربي/جديد (2024)", "Movie");
        Assert.Equal("فيلم; عربي جديد (2024)", result);
    }

    [Fact]
    public void ResolveContainedNoSymlinks_RejectsSymlinkDirectoryEscape()
    {
        var outside = Path.Combine(Path.GetTempPath(), "jf-mu-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var linkPath = Path.Combine(_tempDir, "escape-link");
            Directory.CreateSymbolicLink(linkPath, outside);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                PathSecurityGuard.ResolveContainedNoSymlinks(_tempDir, "escape-link", "movie.mkv"));
            Assert.Contains("symbolic link", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(outside))
            {
                Directory.Delete(outside, true);
            }
        }
    }

    [Fact]
    public void ResolveContainedNoSymlinks_RejectsTraversal()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PathSecurityGuard.ResolveContainedNoSymlinks(_tempDir, "..", "etc", "passwd"));
    }

    [Fact]
    public void ResolvePluginStagingRoot_TargetsOwnedNamespaceInsideDotGrab()
    {
        var staging = PathSecurityGuard.ResolvePluginStagingRoot(_tempDir);
        Assert.Equal(Path.Combine(_tempDir, ".grab", "jellyfin-media-upload"), staging);
    }
}
