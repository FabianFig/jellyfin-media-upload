using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class MovieNamingPlannerTests : IDisposable
{
    private readonly string _libraryRoot;

    public MovieNamingPlannerTests()
    {
        _libraryRoot = Path.Combine(Path.GetTempPath(), "jf-mu-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_libraryRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_libraryRoot))
        {
            Directory.Delete(_libraryRoot, true);
        }
    }

    [Theory]
    [InlineData("Inception.2010.1080p.BluRay.x265-RARBG.mkv", "Inception", 2010, "Inception (2010)")]
    [InlineData("2001.A.Space.Odyssey.1968.BluRay.mp4", "2001 A Space Odyssey", 1968, "2001 A Space Odyssey (1968)")]
    [InlineData("24.Saa'a.Hob.1974.DVDRip.XviD.AC3.avi", "24 Saa'a Hob", 1974, "24 Saa'a Hob (1974)")]
    [InlineData("الناصر.صلاح.الدين.1963.1080p.WEB-DL.mkv", "الناصر صلاح الدين", 1963, "الناصر صلاح الدين (1963)")]
    [InlineData("Star Wars: Episode V (1980) [1080p].mkv", "Star Wars; Episode V", 1980, "Star Wars; Episode V (1980)")]
    [InlineData("Homemade Family Film 1080p.mp4", "Homemade Family Film", null, "Homemade Family Film")]
    public void ParseMovieTitleAndYear_ExtractsTitleAndYearPreservingUnicode(
        string fileName,
        string expectedTitle,
        int? expectedYear,
        string expectedFolder)
    {
        var parsed = MovieNamingPlanner.ParseMovieTitleAndYear(fileName);
        Assert.Equal(expectedTitle, parsed.Title);
        Assert.Equal(expectedYear, parsed.Year);
        Assert.Equal(expectedFolder, parsed.RecommendedFolderName);
    }

    [Fact]
    public void ParseSubtitleMetadata_IsConservativeAndExtractsFlags()
    {
        var enHi = MovieNamingPlanner.ParseSubtitleMetadata("Movie.2020.eng.hi.srt", "Movie.2020.mkv");
        Assert.Equal("en", enHi.Language);
        Assert.Equal("hi", enHi.HearingImpairedFlag);
        Assert.False(enHi.IsForced);

        var arForced = MovieNamingPlanner.ParseSubtitleMetadata("الفيلم.العربي.forced.srt", "Movie.2020.mkv");
        Assert.Equal("ar", arForced.Language);
        Assert.True(arForced.IsForced);

        var ambiguous = MovieNamingPlanner.ParseSubtitleMetadata("It.2017.srt", "It.2017.mkv");
        Assert.Equal(string.Empty, ambiguous.Language);

        var unknown = MovieNamingPlanner.ParseSubtitleMetadata("subtitles_final.srt", "Movie.2020.mkv");
        Assert.Equal(string.Empty, unknown.Language);
    }

    [Fact]
    public void BuildPlan_PreservesVideoFilenameByDefaultAndPairsSubtitlesToEditedVideoStem()
    {
        var dest = CreateDestination();
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };

        var req = new PlanUploadRequest
        {
            DestinationId = dest.DestinationId,
            Files = new List<PlanFileInput>
            {
                new() { ClientKey = "v1", FileName = "Inception.2010.1080p.x265.mkv", SizeBytes = 10_000_000 },
                new() { ClientKey = "s1", FileName = "Inception.2010.eng.srt", SizeBytes = 50_000 },
                new() { ClientKey = "s2", FileName = "Inception.2010.ar.forced.ass", SizeBytes = 40_000 }
            }
        };

        var plan = MovieNamingPlanner.BuildPlan(req, dest, string.Empty, cfg, 0);

        Assert.True(plan.IsValid, string.Join("; ", plan.Errors));
        Assert.Equal("Inception (2010)", plan.FolderName);
        Assert.Equal("Inception.2010.1080p.x265.mkv", plan.Files[0].TargetFileName);
        Assert.Equal("Inception.2010.1080p.x265.en.srt", plan.Files[1].TargetFileName);
        Assert.Equal("Inception.2010.1080p.x265.ar.forced.ass", plan.Files[2].TargetFileName);
    }

    [Fact]
    public void BuildPlan_DetectsDuplicateSubtitlesExistingFolderAndInsufficientSpace()
    {
        var dest = CreateDestination();
        Directory.CreateDirectory(Path.Combine(_libraryRoot, "Inception (2010)"));

        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };
        var req = new PlanUploadRequest
        {
            DestinationId = dest.DestinationId,
            Files = new List<PlanFileInput>
            {
                new() { ClientKey = "v1", FileName = "Inception.2010.mkv", SizeBytes = 500_000_000 },
                new() { ClientKey = "s1", FileName = "sub1.srt", SizeBytes = 1000 },
                new() { ClientKey = "s2", FileName = "sub2.srt", SizeBytes = 1000 }
            }
        };

        var plan = MovieNamingPlanner.BuildPlan(req, dest, string.Empty, cfg, activeOtherReservedBytesOnFs: dest.AvailableBytes);

        Assert.False(plan.IsValid);
        Assert.True(plan.DestinationCollision);
        Assert.False(plan.HasSufficientSpace);
        Assert.Contains(plan.Errors, e => e.Contains("Duplicate subtitle", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("already exists", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.Errors, e => e.Contains("Insufficient disk space", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildPlan_LongUnicodeFilename_ShrinksSharedStemToPreserveAllSubtitleFlagsWithinUtf8Budget()
    {
        var dest = CreateDestination();
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };

        // 115 Arabic characters ~ 230 UTF-8 bytes + extension
        var longArabicStem = string.Concat(Enumerable.Repeat("فيلم", 28)) + ".2025";
        var videoName = longArabicStem + ".mkv";

        var plan = MovieNamingPlanner.BuildPlan(
            new PlanUploadRequest
            {
                DestinationId = dest.DestinationId,
                FolderName = "فيلم طويل (2025)",
                Files =
                [
                    new PlanFileInput { ClientKey = "v1", FileName = videoName, SizeBytes = 10_000 },
                    new PlanFileInput
                    {
                        ClientKey = "s1",
                        FileName = "subs.srt",
                        SizeBytes = 100,
                        Language = "ar",
                        LanguageExplicitlySet = true,
                        IsDefault = true,
                        IsForced = true,
                        HearingImpairedFlag = "sdh"
                    }
                ]
            },
            dest,
            string.Empty,
            cfg,
            0);

        Assert.True(plan.IsValid, string.Join("; ", plan.Errors));
        var plannedVideo = plan.Files.Single(f => f.Role == "video").TargetFileName;
        var plannedSub = plan.Files.Single(f => f.Role == "subtitle").TargetFileName;

        Assert.True(Encoding.UTF8.GetByteCount(plannedVideo) <= PathSecurityGuard.MaxSegmentUtf8Bytes);
        Assert.True(Encoding.UTF8.GetByteCount(plannedSub) <= PathSecurityGuard.MaxSegmentUtf8Bytes);

        var videoStem = Path.GetFileNameWithoutExtension(plannedVideo);
        Assert.Equal($"{videoStem}.ar.default.forced.sdh.srt", plannedSub);
    }

    [Fact]
    public void BuildPlan_ExplicitOverlengthVideoStemWithSubtitleFlags_IsRejectedWithActionableError()
    {
        var dest = CreateDestination();
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };

        var maxRawStem = new string('a', 235);
        var plan = MovieNamingPlanner.BuildPlan(
            new PlanUploadRequest
            {
                DestinationId = dest.DestinationId,
                FolderName = "Long Explicit Stem (2025)",
                VideoFileName = maxRawStem + ".mkv",
                Files =
                [
                    new PlanFileInput { ClientKey = "v1", FileName = "movie.mkv", SizeBytes = 10_000 },
                    new PlanFileInput
                    {
                        ClientKey = "s1",
                        FileName = "sub.srt",
                        SizeBytes = 100,
                        Language = "ar",
                        LanguageExplicitlySet = true,
                        IsForced = true,
                        HearingImpairedFlag = "sdh"
                    }
                ]
            },
            dest,
            string.Empty,
            cfg,
            0);

        Assert.False(plan.IsValid);
        Assert.Contains(plan.Errors, e => e.Contains("stem", StringComparison.OrdinalIgnoreCase) && e.Contains("too long", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildPlan_EnforcesSubtitleCountAndSubtitleByteLimitsAndRejectsNullEntries()
    {
        var dest = CreateDestination();
        var cfg = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 1 };

        var nullPlan = MovieNamingPlanner.BuildPlan(
            new PlanUploadRequest
            {
                DestinationId = dest.DestinationId,
                Files = [null!, new PlanFileInput { ClientKey = "v1", FileName = "Movie.2025.mkv", SizeBytes = 10_000 }]
            },
            dest,
            string.Empty,
            cfg,
            0);
        Assert.False(nullPlan.IsValid);
        Assert.Contains(nullPlan.Errors, e => e.Contains("empty/null", StringComparison.OrdinalIgnoreCase));

        var tooManyFiles = new List<PlanFileInput>
        {
            new() { ClientKey = "v1", FileName = "Movie.2025.mkv", SizeBytes = 10_000 }
        };
        for (var i = 0; i < MovieNamingPlanner.MaxSubtitlesPerBatch + 1; i++)
        {
            tooManyFiles.Add(new PlanFileInput
            {
                ClientKey = "s" + i,
                FileName = $"sub.{i}.srt",
                SizeBytes = 100,
                Language = "en",
                LanguageExplicitlySet = true
            });
        }

        var planCount = MovieNamingPlanner.BuildPlan(
            new PlanUploadRequest { DestinationId = dest.DestinationId, Files = tooManyFiles },
            dest,
            string.Empty,
            cfg,
            0);

        Assert.False(planCount.IsValid);
        Assert.Contains(planCount.Errors, e => e.Contains("maximum of", StringComparison.OrdinalIgnoreCase));

        var oversizedSubPlan = MovieNamingPlanner.BuildPlan(
            new PlanUploadRequest
            {
                DestinationId = dest.DestinationId,
                Files =
                [
                    new PlanFileInput { ClientKey = "v1", FileName = "Movie.2025.mkv", SizeBytes = 10_000 },
                    new PlanFileInput { ClientKey = "s1", FileName = "sub.en.srt", SizeBytes = MovieNamingPlanner.MaxSubtitleFileBytes + 1 }
                ]
            },
            dest,
            string.Empty,
            cfg,
            0);

        Assert.False(oversizedSubPlan.IsValid);
        Assert.Contains(oversizedSubPlan.Errors, e => e.Contains("256 MiB", StringComparison.OrdinalIgnoreCase));
    }

    private LibraryCatalogService.ResolvedUploadDestination CreateDestination()
    {
        using var root = LinuxNativeFs.Instance.OpenPinnedRoot(_libraryRoot);
        return new LibraryCatalogService.ResolvedUploadDestination(
            DestinationId: "dst_test",
            LibraryItemId: "lib1",
            LibraryName: "Movies",
            DisplayName: "Movies",
            LocationPath: _libraryRoot,
            IsMovieLibrary: true,
            Enabled: true,
            IsWritable: true,
            UnwritableReason: null,
            FilesystemKey: root.FilesystemKey,
            DeviceMajor: root.Stat.DevMajor,
            DeviceMinor: root.Stat.DevMin,
            RootInode: root.Stat.Inode,
            AvailableBytes: new DriveInfo(_libraryRoot).AvailableFreeSpace);
    }
}
