using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Computes Jellyfin-compatible movie folders, preserved or normalized video filenames,
/// conservative subtitle language/flag mappings within filesystem filename budgets, and pinned collision checks.
/// </summary>
public sealed class MovieNamingPlanner
{
    /// <summary>
    /// Maximum number of accompanying subtitle files permitted in a single movie batch.
    /// </summary>
    public const int MaxSubtitlesPerBatch = 32;

    /// <summary>
    /// Maximum byte size allowed for an individual subtitle file (256 MiB).
    /// </summary>
    public const long MaxSubtitleFileBytes = 256L * 1024L * 1024L;

    /// <summary>
    /// Maximum combined subtitle overhead permitted above a configured movie cap (512 MiB).
    /// </summary>
    public const long MaxBatchSubtitleOverheadBytes = 512L * 1024L * 1024L;

    /// <summary>
    /// Maximum length accepted for request string fields such as filenames, folder names, and client keys.
    /// </summary>
    public const int MaxRequestFieldLength = 512;

    private static readonly Regex ReleaseNoiseTokenRegex = new(
        @"^(?:2160p|1080p|1080i|720p|576p|480p|4k|uhd|hdr10\+?|hdr|dv|dovi|sdr|bluray|blu-ray|bdrip|brrip|remux|webrip|web-dl|webdl|web|hdtv|dvdrip|dsrip|vcdrip|hdrip|cam|ts|tc|x264|x265|h\.?264|h\.?265|hevc|avc|av1|xvid|divx|10bit|8bit|remastered|proper|repack|extended|unrated|directors\.?cut|theatrical|imax|aac|ac3|eac3|ddp5\.?1|dd5\.?1|dts(?:-hd)?|truehd|atmos|flac|mp3|multi|dual|subbed|dubbed)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExplicitLanguageRegex = new(
        @"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?$",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, string> LanguageMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "en", ["eng"] = "en", ["english"] = "en",
        ["ar"] = "ar", ["ara"] = "ar", ["arabic"] = "ar", ["عربي"] = "ar", ["العربي"] = "ar", ["العربية"] = "ar",
        ["fr"] = "fr", ["fre"] = "fr", ["fra"] = "fr", ["french"] = "fr", ["français"] = "fr", ["francais"] = "fr",
        ["es"] = "es", ["spa"] = "es", ["spanish"] = "es", ["español"] = "es", ["espanol"] = "es",
        ["de"] = "de", ["ger"] = "de", ["deu"] = "de", ["german"] = "de", ["deutsch"] = "de",
        ["it"] = "it", ["ita"] = "it", ["italian"] = "it", ["italiano"] = "it",
        ["pt"] = "pt", ["por"] = "pt", ["portuguese"] = "pt", ["português"] = "pt",
        ["ja"] = "ja", ["jpn"] = "ja", ["japanese"] = "ja",
        ["ko"] = "ko", ["kor"] = "ko", ["korean"] = "ko",
        ["zh"] = "zh", ["chi"] = "zh", ["zho"] = "zh", ["chinese"] = "zh",
        ["ru"] = "ru", ["rus"] = "ru", ["russian"] = "ru",
        ["tr"] = "tr", ["tur"] = "tr", ["turkish"] = "tr",
        ["hin"] = "hi", ["hindi"] = "hi",
        ["fa"] = "fa", ["per"] = "fa", ["fas"] = "fa", ["persian"] = "fa", ["farsi"] = "fa",
        ["ur"] = "ur", ["urd"] = "ur", ["urdu"] = "ur",
        ["nl"] = "nl", ["dut"] = "nl", ["nld"] = "nl", ["dutch"] = "nl",
        ["pl"] = "pl", ["pol"] = "pl", ["polish"] = "pl",
        ["sv"] = "sv", ["swe"] = "sv", ["swedish"] = "sv",
        ["no"] = "no", ["nor"] = "no", ["norwegian"] = "no",
        ["da"] = "da", ["dan"] = "da", ["danish"] = "da",
        ["fi"] = "fi", ["fin"] = "fi", ["finnish"] = "fi",
        ["he"] = "he", ["heb"] = "he", ["hebrew"] = "he",
        ["el"] = "el", ["gre"] = "el", ["ell"] = "el", ["greek"] = "el",
        ["cs"] = "cs", ["cze"] = "cs", ["ces"] = "cs", ["czech"] = "cs",
        ["hu"] = "hu", ["hun"] = "hu", ["hungarian"] = "hu",
        ["ro"] = "ro", ["rum"] = "ro", ["ron"] = "ro", ["romanian"] = "ro",
        ["th"] = "th", ["tha"] = "th", ["thai"] = "th",
        ["vi"] = "vi", ["vie"] = "vi", ["vietnamese"] = "vi",
        ["id"] = "id", ["ind"] = "id", ["indonesian"] = "id",
        ["uk"] = "uk", ["ukr"] = "uk", ["ukrainian"] = "uk"
    };

    private static readonly HashSet<string> SafeShortTrailingIsoCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "ar", "fr", "es", "de", "it", "pt", "ja", "ko", "zh", "ru", "tr",
        "fa", "ur", "nl", "pl", "sv", "no", "da", "fi", "he", "el", "cs", "hu",
        "ro", "th", "vi", "id", "uk"
    };

    /// <summary>
    /// Extracts a movie title and optional release year from a raw video filename, preserving Unicode/Arabic characters.
    /// </summary>
    /// <param name="videoFileName">Original video filename.</param>
    /// <returns>Parsed movie title, year, and recommended folder name.</returns>
    public static ParsedMovieInfo ParseMovieTitleAndYear(string videoFileName)
    {
        var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(videoFileName ?? string.Empty));
        var normalizedRaw = stem.Replace('_', ' ').Replace('.', ' ').Trim();
        var maxYear = DateTime.UtcNow.Year + 2;

        var parenMatch = Regex.Match(stem, @"^(?<title>.+?)\s*[\(\[](?<year>(?:18|19|20)\d{2})[\)\]]", RegexOptions.CultureInvariant);
        if (parenMatch.Success
            && int.TryParse(parenMatch.Groups["year"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parenYear)
            && parenYear >= 1888 && parenYear <= maxYear)
        {
            var rawTitle = CleanParsedTitle(parenMatch.Groups["title"].Value);
            if (!string.IsNullOrWhiteSpace(rawTitle))
            {
                var titleMax = PathSecurityGuard.MaxSegmentUtf8Bytes - 8;
                var titleSafe = PathSecurityGuard.SanitizeSegmentPreserveUnicode(rawTitle, "Movie", titleMax);
                return new ParsedMovieInfo(titleSafe, parenYear, $"{titleSafe} ({parenYear})");
            }
        }

        var tokens = Regex.Split(normalizedRaw, @"\s+")
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        var yearIdx = -1;
        int? detectedYear = null;
        for (var i = tokens.Count - 1; i >= 1; i--)
        {
            var tok = tokens[i].Trim('(', ')', '[', ']');
            if (tok.Length == 4
                && int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                && y >= 1888 && y <= maxYear)
            {
                yearIdx = i;
                detectedYear = y;
                break;
            }
        }

        if (yearIdx > 0 && detectedYear.HasValue)
        {
            var titlePart = string.Join(' ', tokens.Take(yearIdx));
            var clean = CleanParsedTitle(titlePart);
            if (!string.IsNullOrWhiteSpace(clean))
            {
                var titleMax = PathSecurityGuard.MaxSegmentUtf8Bytes - 8;
                var safe = PathSecurityGuard.SanitizeSegmentPreserveUnicode(clean, "Movie", titleMax);
                return new ParsedMovieInfo(safe, detectedYear.Value, $"{safe} ({detectedYear.Value})");
            }
        }

        var end = tokens.Count;
        while (end > 1 && ReleaseNoiseTokenRegex.IsMatch(tokens[end - 1].Trim('(', ')', '[', ']', '-')))
        {
            end--;
        }

        var fallbackTitle = CleanParsedTitle(string.Join(' ', tokens.Take(end)));
        var safeTitle = PathSecurityGuard.SanitizeSegmentPreserveUnicode(fallbackTitle, "Movie");
        return new ParsedMovieInfo(safeTitle, null, safeTitle);
    }

    /// <summary>
    /// Parses trailing language and flag metadata from an accompanying subtitle filename without guessing unknown languages.
    /// </summary>
    /// <param name="subtitleFileName">Original subtitle filename.</param>
    /// <param name="originalVideoFileName">Original video filename (to strip shared movie stem prefix).</param>
    /// <returns>Detected language (empty when ambiguous/absent) and subtitle flags.</returns>
    public static DetectedSubtitleInfo ParseSubtitleMetadata(string subtitleFileName, string originalVideoFileName)
    {
        var subName = Path.GetFileName(subtitleFileName ?? string.Empty);
        var subStem = Path.GetFileNameWithoutExtension(subName);
        var videoStem = Path.GetFileNameWithoutExtension(Path.GetFileName(originalVideoFileName ?? string.Empty));

        var remaining = subStem;
        if (!string.IsNullOrEmpty(videoStem)
            && subStem.Length > videoStem.Length
            && subStem.StartsWith(videoStem, StringComparison.OrdinalIgnoreCase))
        {
            remaining = subStem[videoStem.Length..];
        }

        var tokens = Regex.Split(remaining, @"[\.\s_\-\[\]\(\)]+")
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        var isDefault = false;
        var isForced = false;
        var hiFlag = string.Empty;

        while (tokens.Count > 0)
        {
            var last = tokens[^1].ToLowerInvariant();
            if (last is "forced" or "foreign")
            {
                isForced = true;
                tokens.RemoveAt(tokens.Count - 1);
            }
            else if (last == "default")
            {
                isDefault = true;
                tokens.RemoveAt(tokens.Count - 1);
            }
            else if (last is "hi" or "sdh" or "cc")
            {
                if (string.IsNullOrEmpty(hiFlag))
                {
                    hiFlag = last;
                }

                tokens.RemoveAt(tokens.Count - 1);
            }
            else
            {
                break;
            }
        }

        var detectedLang = string.Empty;
        if (tokens.Count > 0)
        {
            var candidate = tokens[^1];
            if (LanguageMap.TryGetValue(candidate, out var canonical)
                && (candidate.Length >= 3 || SafeShortTrailingIsoCodes.Contains(candidate)))
            {
                detectedLang = canonical;
            }
        }

        return new DetectedSubtitleInfo(detectedLang, isDefault, isForced, hiFlag);
    }

    /// <summary>
    /// Formats the canonical subtitle suffix (<c>[.&lt;lang&gt;][.default][.forced][.&lt;hi|sdh|cc&gt;].&lt;ext&gt;</c>) without altering stems.
    /// </summary>
    /// <param name="originalSubtitleFileName">Original subtitle filename.</param>
    /// <param name="language">Resolved canonical language code or empty.</param>
    /// <param name="isDefault">Default flag.</param>
    /// <param name="isForced">Forced flag.</param>
    /// <param name="hearingImpairedFlag">Hearing-impaired flag.</param>
    /// <returns>Sanitized subtitle suffix including leading dot or extension.</returns>
    public static string BuildSubtitleSuffix(
        string originalSubtitleFileName,
        string? language,
        bool isDefault,
        bool isForced,
        string? hearingImpairedFlag)
    {
        var rawExt = Path.GetExtension(Path.GetFileName(originalSubtitleFileName ?? string.Empty)).ToLowerInvariant();
        var subExt = string.IsNullOrEmpty(rawExt) ? ".srt" : rawExt;

        var suffixParts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(language))
        {
            var langTrimmed = language.Trim();
            if (LanguageMap.TryGetValue(langTrimmed, out var mapped))
            {
                suffixParts.Add(mapped);
            }
            else if (ExplicitLanguageRegex.IsMatch(langTrimmed))
            {
                suffixParts.Add(langTrimmed.ToLowerInvariant());
            }
        }

        if (isDefault)
        {
            suffixParts.Add("default");
        }

        if (isForced)
        {
            suffixParts.Add("forced");
        }

        var hi = (hearingImpairedFlag ?? string.Empty).Trim().ToLowerInvariant();
        if (hi is "hi" or "sdh" or "cc")
        {
            suffixParts.Add(hi);
        }

        return (suffixParts.Count > 0 ? "." + string.Join('.', suffixParts) : string.Empty) + subExt;
    }

    /// <summary>
    /// Formats an accompanying subtitle filename anchored to the exact final video stem.
    /// </summary>
    /// <param name="finalVideoFileName">Final video filename.</param>
    /// <param name="originalSubtitleFileName">Original subtitle filename (for extension).</param>
    /// <param name="language">Language code or empty string.</param>
    /// <param name="isDefault">Default flag.</param>
    /// <param name="isForced">Forced flag.</param>
    /// <param name="hearingImpairedFlag">Hearing-impaired flag (<c>hi</c>, <c>sdh</c>, <c>cc</c>, or empty).</param>
    /// <returns>Jellyfin-compatible subtitle filename preserving stem and all tags.</returns>
    public static string BuildSubtitleFileName(
        string finalVideoFileName,
        string originalSubtitleFileName,
        string? language,
        bool isDefault,
        bool isForced,
        string? hearingImpairedFlag)
    {
        var videoStem = Path.GetFileNameWithoutExtension(finalVideoFileName);
        var suffix = BuildSubtitleSuffix(originalSubtitleFileName, language, isDefault, isForced, hearingImpairedFlag);
        var maxStemBytes = Math.Max(16, PathSecurityGuard.MaxSegmentUtf8Bytes - Encoding.UTF8.GetByteCount(suffix));
        var safeStem = PathSecurityGuard.SanitizeSegmentPreserveUnicode(videoStem, "subtitle", maxStemBytes);
        return safeStem + suffix;
    }

    /// <summary>
    /// Validates and plans a movie + subtitles batch upload against configuration, allowlist, shared-stem limits, pinned collisions, and disk capacity.
    /// </summary>
    /// <param name="request">Client plan request.</param>
    /// <param name="destination">Resolved writable destination (or null if invalid).</param>
    /// <param name="destinationError">Destination resolution error if <paramref name="destination"/> is null.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="activeOtherReservedBytesOnFs">Bytes reserved by other active sessions on the same underlying filesystem.</param>
    /// <param name="linuxFs">Optional Linux filesystem abstraction for pinned collision checking.</param>
    /// <returns>Detailed validation and naming plan.</returns>
    public static PlanUploadResponse BuildPlan(
        PlanUploadRequest request,
        LibraryCatalogService.ResolvedUploadDestination? destination,
        string destinationError,
        PluginConfiguration configuration,
        long activeOtherReservedBytesOnFs,
        ILinuxFs? linuxFs = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuration);

        var response = new PlanUploadResponse
        {
            DestinationId = request.DestinationId ?? string.Empty,
            DestinationName = destination?.DisplayName ?? string.Empty
        };

        if (destination is null)
        {
            response.Errors.Add(destinationError);
        }

        if (!ValidateRequestMetadataLengths(request, response.Errors))
        {
            return response;
        }

        var videoExts = PathSecurityGuard.ParseExtensions(configuration.AllowedVideoExtensions);
        var subExts = PathSecurityGuard.ParseExtensions(configuration.AllowedSubtitleExtensions);

        if (request.Files is null || request.Files.Count == 0)
        {
            response.Errors.Add("Select a movie file to upload.");
            return response;
        }

        if (request.Files.Any(f => f is null))
        {
            response.Errors.Add("Batch contains an empty/null file descriptor.");
            return response;
        }

        if (request.Files.Count > 1 + MaxSubtitlesPerBatch)
        {
            response.Errors.Add($"A maximum of 1 movie file and {MaxSubtitlesPerBatch} subtitle files per batch is permitted.");
            return response;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var videos = new List<PlanFileInput>();
        var subtitles = new List<PlanFileInput>();

        foreach (var file in request.Files)
        {
            if (string.IsNullOrWhiteSpace(file.ClientKey)
                || file.ClientKey.Length > 64
                || !seenKeys.Add(file.ClientKey))
            {
                response.Errors.Add("Each file entry requires a unique, bounded clientKey.");
                return response;
            }

            if (string.IsNullOrWhiteSpace(file.FileName)
                || file.FileName.Length > MaxRequestFieldLength
                || file.FileName.Contains('\0', StringComparison.Ordinal))
            {
                response.Errors.Add("Filename is empty, malformed, or exceeds maximum length.");
                continue;
            }

            if (!string.IsNullOrEmpty(file.Fingerprint) && file.Fingerprint.Length > 128)
            {
                response.Errors.Add("File fingerprint exceeds maximum length.");
                continue;
            }

            var leaf = Path.GetFileName(file.FileName);
            if (file.SizeBytes <= 0)
            {
                response.Errors.Add($"File '{leaf}' is empty and cannot be uploaded.");
                continue;
            }

            if (PathSecurityGuard.IsAllowedExtension(leaf, videoExts))
            {
                if (configuration.MaxUploadSizeGiB > 0
                    && file.SizeBytes > (long)configuration.MaxUploadSizeGiB * 1024L * 1024L * 1024L)
                {
                    response.Errors.Add($"Movie file exceeds the {configuration.MaxUploadSizeGiB} GiB maximum file size.");
                    continue;
                }

                videos.Add(file);
            }
            else if (PathSecurityGuard.IsAllowedExtension(leaf, subExts))
            {
                if (file.SizeBytes > MaxSubtitleFileBytes)
                {
                    response.Errors.Add($"Subtitle '{leaf}' exceeds the 256 MiB maximum subtitle size.");
                    continue;
                }

                subtitles.Add(file);
            }
            else
            {
                response.Errors.Add($"File '{leaf}' has an unsupported extension.");
            }
        }

        if (videos.Count == 0)
        {
            response.Errors.Add("Exactly one supported movie video file is required.");
            return response;
        }

        if (videos.Count > 1)
        {
            response.Errors.Add("Only one movie video file per upload batch is supported in v1.");
            return response;
        }

        if (subtitles.Count > MaxSubtitlesPerBatch)
        {
            response.Errors.Add($"At most {MaxSubtitlesPerBatch} subtitle files per batch are supported.");
            return response;
        }

        var videoInput = videos[0];
        var parsed = ParseMovieTitleAndYear(videoInput.FileName);
        response.ExtractedTitle = parsed.Title;
        response.ExtractedYear = parsed.Year;

        var folderName = string.IsNullOrWhiteSpace(request.FolderName)
            ? parsed.RecommendedFolderName
            : request.FolderName.Trim();

        if (!PathSecurityGuard.TryValidateSafeSegment(folderName, out var folderErr))
        {
            response.Errors.Add($"Movie folder name is invalid: {folderErr}");
        }

        response.FolderName = folderName;

        // Resolve canonical subtitle tags/suffixes up front so the shared stem fits video AND all subtitles cleanly within 240 bytes.
        var resolvedSubs = new List<ResolvedSubtitlePlan>(subtitles.Count);
        var maxSubSuffixBytes = 0;

        foreach (var sub in subtitles)
        {
            var detected = ParseSubtitleMetadata(sub.FileName, videoInput.FileName);
            var language = sub.LanguageExplicitlySet ? (sub.Language ?? string.Empty).Trim() : detected.Language;
            var isDefault = sub.IsDefault ?? detected.IsDefault;
            var isForced = sub.IsForced ?? detected.IsForced;
            var hiFlag = sub.HearingImpairedFlag is not null
                ? sub.HearingImpairedFlag.Trim().ToLowerInvariant()
                : detected.HearingImpairedFlag;

            string? subErr = null;
            if (!string.IsNullOrEmpty(language)
                && !LanguageMap.ContainsKey(language)
                && !ExplicitLanguageRegex.IsMatch(language))
            {
                subErr = $"Invalid subtitle language code '{language}'.";
            }

            if (!string.IsNullOrEmpty(hiFlag) && hiFlag is not ("hi" or "sdh" or "cc"))
            {
                subErr ??= "Hearing-impaired flag must be hi, sdh, cc, or empty.";
            }

            var suffix = BuildSubtitleSuffix(sub.FileName, language, isDefault, isForced, hiFlag);
            maxSubSuffixBytes = Math.Max(maxSubSuffixBytes, Encoding.UTF8.GetByteCount(suffix));

            resolvedSubs.Add(new ResolvedSubtitlePlan(
                sub,
                LanguageMap.TryGetValue(language, out var canonicalLang) ? canonicalLang : language.ToLowerInvariant(),
                isDefault,
                isForced,
                hiFlag is "hi" or "sdh" or "cc" ? hiFlag : string.Empty,
                suffix,
                subErr));
        }

        var videoExt = Path.GetExtension(Path.GetFileName(videoInput.FileName)).ToLowerInvariant();
        var videoExtBytes = Encoding.UTF8.GetByteCount(videoExt);
        var maxSharedStemBytes = PathSecurityGuard.MaxSegmentUtf8Bytes - Math.Max(videoExtBytes, maxSubSuffixBytes);

        if (maxSharedStemBytes < 8)
        {
            response.Errors.Add("Combined filename extension and subtitle metadata exceed the maximum supported filename length.");
            return response;
        }

        var normalizeVideo = request.NormalizeVideoFilename ?? configuration.DefaultNormalizeVideoFilename;
        string targetVideoFileName;
        string? videoNameError = null;

        if (!string.IsNullOrWhiteSpace(request.VideoFileName))
        {
            var edited = request.VideoFileName.Trim();
            var editedExt = Path.GetExtension(edited);
            if (string.IsNullOrEmpty(editedExt) || !string.Equals(editedExt, videoExt, StringComparison.OrdinalIgnoreCase))
            {
                edited = Path.GetFileNameWithoutExtension(edited) + videoExt;
            }

            targetVideoFileName = edited;
            var userStem = Path.GetFileNameWithoutExtension(targetVideoFileName);
            var userStemBytes = Encoding.UTF8.GetByteCount(userStem);
            if (userStemBytes > maxSharedStemBytes)
            {
                videoNameError =
                    $"Video filename stem ({userStemBytes} UTF-8 bytes) is too long to match accompanying subtitle tags within the {PathSecurityGuard.MaxSegmentUtf8Bytes}-byte filename limit (max stem: {maxSharedStemBytes} bytes).";
            }
        }
        else if (normalizeVideo)
        {
            var normalizedBase = parsed.Year.HasValue ? $"{parsed.Title} ({parsed.Year.Value})" : parsed.Title;
            var cleanStem = PathSecurityGuard.SanitizeSegmentPreserveUnicode(normalizedBase, "movie", maxSharedStemBytes);
            targetVideoFileName = cleanStem + videoExt;
        }
        else
        {
            var rawLeaf = Path.GetFileName(videoInput.FileName);
            var rawStem = rawLeaf.Length >= videoExt.Length ? rawLeaf[..^videoExt.Length] : rawLeaf;
            var cleanStem = PathSecurityGuard.SanitizeSegmentPreserveUnicode(rawStem, "movie", maxSharedStemBytes);
            targetVideoFileName = cleanStem + videoExt;
        }

        if (videoNameError is null && !PathSecurityGuard.TryValidateSafeSegment(targetVideoFileName, out var vidSegErr))
        {
            videoNameError = $"Video filename is invalid: {vidSegErr}";
        }
        else if (videoNameError is null && !PathSecurityGuard.IsAllowedExtension(targetVideoFileName, videoExts))
        {
            videoNameError = "Video filename must preserve an allowed video extension.";
        }

        if (videoNameError is not null)
        {
            response.Errors.Add(videoNameError);
        }

        var finalVideoStem = Path.GetFileNameWithoutExtension(targetVideoFileName);
        var plannedFiles = new List<PlannedFileDto>(1 + resolvedSubs.Count)
        {
            new()
            {
                ClientKey = videoInput.ClientKey,
                Role = "video",
                OriginalFileName = Path.GetFileName(videoInput.FileName),
                TargetFileName = targetVideoFileName,
                SizeBytes = videoInput.SizeBytes,
                Error = videoNameError
            }
        };

        var seenTargetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetVideoFileName };

        foreach (var rs in resolvedSubs)
        {
            var targetSubName = finalVideoStem + rs.Suffix;
            var subError = rs.ValidationError;

            if (Encoding.UTF8.GetByteCount(targetSubName) > PathSecurityGuard.MaxSegmentUtf8Bytes)
            {
                subError ??= $"Subtitle filename '{targetSubName}' exceeds the {PathSecurityGuard.MaxSegmentUtf8Bytes}-byte filename limit.";
            }
            else if (!PathSecurityGuard.TryValidateSafeSegment(targetSubName, out var subSegErr))
            {
                subError ??= $"Subtitle filename is invalid: {subSegErr}";
            }
            else if (!seenTargetNames.Add(targetSubName))
            {
                subError ??= $"Duplicate subtitle filename '{targetSubName}'. Assign a distinct language or flag.";
            }

            if (subError is not null)
            {
                response.Errors.Add(subError);
            }

            plannedFiles.Add(new PlannedFileDto
            {
                ClientKey = rs.Input.ClientKey,
                Role = "subtitle",
                OriginalFileName = Path.GetFileName(rs.Input.FileName),
                TargetFileName = targetSubName,
                SizeBytes = rs.Input.SizeBytes,
                Language = rs.CanonicalLanguage,
                IsDefault = rs.IsDefault,
                IsForced = rs.IsForced,
                HearingImpairedFlag = rs.HearingImpairedFlag,
                Error = subError
            });
        }

        response.Files = plannedFiles;

        long totalBytes = 0;
        foreach (var pf in plannedFiles)
        {
            try
            {
                totalBytes = checked(totalBytes + pf.SizeBytes);
            }
            catch (OverflowException)
            {
                response.Errors.Add("Total batch byte size exceeds supported 64-bit limits.");
                return response;
            }
        }

        response.TotalBytes = totalBytes;

        if (configuration.MaxUploadSizeGiB > 0)
        {
            var maxBatchBytes = ((long)configuration.MaxUploadSizeGiB * 1024L * 1024L * 1024L) + MaxBatchSubtitleOverheadBytes;
            if (response.TotalBytes > maxBatchBytes)
            {
                response.Errors.Add("Total batch size exceeds maximum configured upload capacity.");
            }
        }

        if (destination is not null)
        {
            response.DisplayDestination = $"{destination.DisplayName} / {folderName}";

            if (PathSecurityGuard.TryValidateSafeSegment(folderName, out _))
            {
                try
                {
                    var fs = linuxFs ?? LinuxNativeFs.Instance;
                    using var root = fs.OpenPinnedRoot(destination.LocationPath);
                    if (fs.StatChildNoFollow(root.Handle, folderName) is not null)
                    {
                        response.DestinationCollision = true;
                        response.Errors.Add($"Destination folder '{folderName}' already exists in '{destination.DisplayName}'. Rename the destination folder or cancel.");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    response.Errors.Add("Unable to verify destination folder availability cleanly.");
                }
            }

            var reserveBytes = Math.Max(0L, (long)configuration.MinimumFreeSpaceReserveGiB) * 1024L * 1024L * 1024L;
            var effectiveFree = destination.AvailableBytes - activeOtherReservedBytesOnFs - reserveBytes;
            response.HasSufficientSpace = effectiveFree >= response.TotalBytes;
            if (!response.HasSufficientSpace)
            {
                response.Errors.Add(
                    $"Insufficient disk space on '{destination.DisplayName}' after reserving {configuration.MinimumFreeSpaceReserveGiB} GiB headroom and active uploads.");
            }
        }

        response.IsValid = response.Errors.Count == 0;
        return response;
    }

    private static bool ValidateRequestMetadataLengths(PlanUploadRequest request, List<string> errors)
    {
        if (request.FolderName is not null && request.FolderName.Length > MaxRequestFieldLength)
        {
            errors.Add("Movie folder name exceeds maximum length.");
            return false;
        }

        if (request.VideoFileName is not null && request.VideoFileName.Length > MaxRequestFieldLength)
        {
            errors.Add("Video filename exceeds maximum length.");
            return false;
        }

        return true;
    }

    private static string CleanParsedTitle(string raw)
    {
        var s = raw.Replace('_', ' ').Replace('.', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '.');
        return s;
    }

    private sealed record ResolvedSubtitlePlan(
        PlanFileInput Input,
        string CanonicalLanguage,
        bool IsDefault,
        bool IsForced,
        string HearingImpairedFlag,
        string Suffix,
        string? ValidationError);

    /// <summary>
    /// Result of parsing a movie title and year.
    /// </summary>
    /// <param name="Title">Cleaned movie title preserving Unicode.</param>
    /// <param name="Year">Detected release year, if found.</param>
    /// <param name="RecommendedFolderName">Recommended folder name (<c>Title (Year)</c> or <c>Title</c>).</param>
    public sealed record ParsedMovieInfo(string Title, int? Year, string RecommendedFolderName);

    /// <summary>
    /// Result of parsing subtitle language and flags.
    /// </summary>
    /// <param name="Language">Detected canonical ISO language code, or empty when unspecified/ambiguous.</param>
    /// <param name="IsDefault">True if <c>default</c> flag detected.</param>
    /// <param name="IsForced">True if <c>forced</c>/<c>foreign</c> flag detected.</param>
    /// <param name="HearingImpairedFlag">Detected <c>hi</c>/<c>sdh</c>/<c>cc</c> flag, or empty.</param>
    public sealed record DetectedSubtitleInfo(string Language, bool IsDefault, bool IsForced, string HearingImpairedFlag);
}
