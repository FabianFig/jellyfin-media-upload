using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class LibraryCatalogServiceTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _moviesDir;
    private readonly string _arabicDir;
    private readonly string _showsDir;
    private readonly string _roMoviesDir;

    public LibraryCatalogServiceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "jf-mu-cat-" + Guid.NewGuid().ToString("N"));
        _moviesDir = Path.Combine(_rootDir, "Movies");
        _arabicDir = Path.Combine(_rootDir, "Movies-Arabic");
        _showsDir = Path.Combine(_rootDir, "Shows");
        _roMoviesDir = Path.Combine(_rootDir, "Movies-ReadOnly");
        Directory.CreateDirectory(_moviesDir);
        Directory.CreateDirectory(_arabicDir);
        Directory.CreateDirectory(_showsDir);
        Directory.CreateDirectory(_roMoviesDir);
    }

    public void Dispose()
    {
        try
        {
            if (OperatingSystem.IsLinux() && Directory.Exists(_roMoviesDir))
            {
                File.SetUnixFileMode(_roMoviesDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (IOException)
        {
        }

        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, true);
        }
    }

    [Fact]
    public void GetUploadDestinations_FirstRunLeavesAllDisabledUntilExplicitOptIn()
    {
        var folders = new List<VirtualFolderInfo>
        {
            new() { ItemId = "m1", Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_moviesDir] },
            new() { ItemId = "m2", Name = "Arabic Films", CollectionType = CollectionTypeOptions.movies, Locations = [_arabicDir] },
            new() { ItemId = "s1", Name = "Shows", CollectionType = CollectionTypeOptions.tvshows, Locations = [_showsDir] }
        };

        var libraryManager = FakeLibraryManagerProxy.Create(folders);
        var catalog = new LibraryCatalogService(libraryManager, new FilesystemTopologyService());
        var config = new PluginConfiguration();
        var savedCount = 0;

        // First-run seeding requires explicit opt-in, so no destinations are active initially.
        var initialDests = catalog.GetUploadDestinations(config, _ => savedCount++);
        Assert.Equal(1, savedCount);
        Assert.True(config.AllowlistInitialized);
        Assert.Empty(initialDests);

        // Inventorying all movie locations still finds both movie libraries for recovery/cleanup.
        var allMovieLocs = catalog.GetAllMovieLocations(config);
        Assert.Equal(2, allMovieLocs.Count);
        Assert.All(allMovieLocs, d => Assert.False(d.Enabled));
        Assert.All(allMovieLocs, d => Assert.StartsWith("dst_", d.DestinationId, StringComparison.Ordinal));
        Assert.All(allMovieLocs, d => Assert.DoesNotContain(_rootDir, d.DestinationId, StringComparison.Ordinal));

        // Explicit opt-in enables both writable movie destinations atomically.
        var moviesId = allMovieLocs.First(d => d.LibraryName == "Movies").DestinationId;
        var arabicId = allMovieLocs.First(d => d.LibraryName == "Arabic Films").DestinationId;
        var ok = catalog.TryUpdateSettingsAtomically(
            config,
            new AdminSettingsUpdateRequest
            {
                ChunkSizeMiB = 8,
                MaxUploadSizeGiB = 100,
                MinimumFreeSpaceReserveGiB = 1,
                SessionTtlHours = 24,
                MaxConcurrentSessions = 4,
                AllowedVideoExtensions = ".mkv,.mp4",
                AllowedSubtitleExtensions = ".srt,.ass",
                EnabledDestinationIds = [moviesId, arabicId]
            },
            out var err,
            _ => savedCount++);

        Assert.True(ok, err);
        var enabledDests = catalog.GetUploadDestinations(config, _ => { });
        Assert.Equal(2, enabledDests.Count);
        var rejectedSave = catalog.TryUpdateSettingsAtomically(config, new AdminSettingsUpdateRequest
        {
            ChunkSizeMiB = 16, MaxUploadSizeGiB = 100, MinimumFreeSpaceReserveGiB = 1,
            SessionTtlHours = 24, MaxConcurrentSessions = 4, AllowedVideoExtensions = ".mkv",
            AllowedSubtitleExtensions = ".srt", EnabledDestinationIds = [moviesId]
        }, out _, _ => throw new IOException("Injected settings persistence failure"));
        Assert.False(rejectedSave);
        Assert.Equal(8, config.ChunkSizeMiB);
        Assert.Equal(2, catalog.GetUploadDestinations(config).Count);
        Assert.DoesNotContain(enabledDests, d => d.LibraryName == "Shows");
    }

    [Fact]
    public void TryResolveWritableDestination_AndAtomicSettingsUpdate_EnforceAllowlistAndWritability()
    {
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(_roMoviesDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            if (LinuxNativeFs.Instance.GetEffectiveUid() == 0)
            {
                // Root ignores DAC read-only bits cleanly in tests only if non-root; skip strict DAC check under root
                File.SetUnixFileMode(_roMoviesDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var folders = new List<VirtualFolderInfo>
        {
            new() { ItemId = "m1", Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_moviesDir] },
            new() { ItemId = "s1", Name = "Shows", CollectionType = CollectionTypeOptions.tvshows, Locations = [_showsDir] }
        };

        var libraryManager = FakeLibraryManagerProxy.Create(folders);
        var catalog = new LibraryCatalogService(libraryManager, new FilesystemTopologyService());
        var config = new PluginConfiguration();

        var allAdmin = catalog.GetAdminLocations(config, _ => { });
        var shows = allAdmin.First(x => x.LibraryName == "Shows");
        var movies = allAdmin.First(x => x.LibraryName == "Movies");

        // Trying to enable Shows atomically alongside settings must fail WITHOUT mutating settings.
        var badUpdate = catalog.TryUpdateSettingsAtomically(
            config,
            new AdminSettingsUpdateRequest
            {
                ChunkSizeMiB = 16,
                MaxUploadSizeGiB = 50,
                MinimumFreeSpaceReserveGiB = 5,
                SessionTtlHours = 12,
                MaxConcurrentSessions = 2,
                AllowedVideoExtensions = ".mkv",
                AllowedSubtitleExtensions = ".srt",
                EnabledDestinationIds = [movies.DestinationId, shows.DestinationId]
            },
            out var err);

        Assert.False(badUpdate);
        Assert.Contains("movie", err, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(8, config.ChunkSizeMiB);
        Assert.False(catalog.TryResolveWritableDestination(config, movies.DestinationId, out _, out _));

        // Enabling only Movies succeeds cleanly.
        Assert.True(catalog.TryResolveWritableDestination(config, shows.DestinationId, out _, out var showsErr) == false);
        Assert.Contains("movie", showsErr, StringComparison.OrdinalIgnoreCase);

        catalog.UpdateAllowedDestinations(config, [movies.DestinationId], _ => { });
        Assert.True(catalog.TryResolveWritableDestination(config, movies.DestinationId, out _, out _));

        // Disabling revokes resolution consistently.
        catalog.UpdateAllowedDestinations(config, [], _ => { });
        Assert.False(catalog.TryResolveWritableDestination(config, movies.DestinationId, out _, out var disabledErr));
        Assert.Contains("disabled", disabledErr, StringComparison.OrdinalIgnoreCase);

        // Even if someone forces Shows enabled in XML manually, non-movie library is rejected
        config.AllowedDestinations.First(x => x.DestinationId == shows.DestinationId).Enabled = true;
        Assert.False(catalog.TryResolveWritableDestination(config, shows.DestinationId, out _, out _));
    }

    internal class FakeLibraryManagerProxy : DispatchProxy
    {
        private List<VirtualFolderInfo> _folders = new();

        public static ILibraryManager Create(List<VirtualFolderInfo> folders)
        {
            var proxy = Create<ILibraryManager, FakeLibraryManagerProxy>();
            ((FakeLibraryManagerProxy)(object)proxy)._folders = folders;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ILibraryManager.GetVirtualFolders))
            {
                return _folders;
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
