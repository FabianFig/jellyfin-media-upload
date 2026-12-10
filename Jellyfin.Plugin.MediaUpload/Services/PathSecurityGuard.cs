using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Enforces path containment, filename sanitization, extension allowlists, and symlink/reparse-point safety.
/// </summary>
public sealed class PathSecurityGuard
{
    /// <summary>
    /// Plugin-owned staging directory name inside Jellyfin's ignored <c>.grab</c> directory.
    /// </summary>
    public const string StagingRootDirectoryName = ".grab";

    /// <summary>
    /// Plugin-specific subdirectory inside <see cref="StagingRootDirectoryName"/> so sibling apps are never touched.
    /// </summary>
    public const string PluginStagingNamespace = "jellyfin-media-upload";

    /// <summary>
    /// Plugin-owned completion receipt directory inside <see cref="PluginStagingNamespace"/>.
    /// </summary>
    public const string ReceiptsDirectoryName = ".receipts";

    /// <summary>
    /// Maximum UTF-8 byte length for a single directory or file name (below 255-byte ext4/XFS limit).
    /// </summary>
    public const int MaxSegmentUtf8Bytes = 240;

    private static readonly HashSet<string> ReservedSegmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".",
        "..",
        ".grab",
        ".ignore",
        ".receipts",
        ".DS_Store",
        "Thumbs.db",
        "desktop.ini"
    };

    private static readonly char[] ForbiddenWindowsAndSmbChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// <summary>
    /// Normalizes a root directory path and verifies it is absolute and non-empty.
    /// </summary>
    /// <param name="rawRoot">Raw path string.</param>
    /// <returns>Canonicalized absolute root path without trailing separator (except filesystem root).</returns>
    public static string NormalizeDirectoryRoot(string rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot) || rawRoot.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Directory root cannot be empty or contain null bytes.");
        }

        if (!Path.IsPathRooted(rawRoot))
        {
            throw new InvalidOperationException("Directory root must be an absolute path.");
        }

        var full = Path.GetFullPath(rawRoot);
        var pathRoot = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(pathRoot) && string.Equals(full, pathRoot, StringComparison.Ordinal))
        {
            return full;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Validates a user-supplied single path segment (folder name or file name) strictly without silently rewriting traversal attempts.
    /// </summary>
    /// <param name="segment">Candidate folder or file name.</param>
    /// <param name="error">Validation error message if invalid.</param>
    /// <returns><c>true</c> if safe; otherwise <c>false</c>.</returns>
    public static bool TryValidateSafeSegment(string? segment, out string error)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            error = "Name cannot be empty.";
            return false;
        }

        if (segment.Contains('\0', StringComparison.Ordinal))
        {
            error = "Name contains invalid null characters.";
            return false;
        }

        if (segment.Contains('/', StringComparison.Ordinal) || segment.Contains('\\', StringComparison.Ordinal))
        {
            error = "Name cannot contain path separators.";
            return false;
        }

        var trimmed = segment.Trim();
        if (!string.Equals(trimmed, segment, StringComparison.Ordinal))
        {
            error = "Name cannot start or end with whitespace.";
            return false;
        }

        if (trimmed.StartsWith('.'))
        {
            error = "Hidden dot-prefixed names are not allowed.";
            return false;
        }

        if (trimmed.EndsWith('.'))
        {
            error = "Name cannot end with a dot.";
            return false;
        }

        if (ReservedSegmentNames.Contains(trimmed))
        {
            error = $"'{trimmed}' is a reserved name.";
            return false;
        }

        if (trimmed.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".muppart", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".cdig", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            error = "Temporary partial file suffixes are reserved.";
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch)
                || Array.IndexOf(invalid, ch) >= 0
                || Array.IndexOf(ForbiddenWindowsAndSmbChars, ch) >= 0)
            {
                error = $"Name contains unsupported character '{ch}'.";
                return false;
            }
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxSegmentUtf8Bytes)
        {
            error = $"Name exceeds the {MaxSegmentUtf8Bytes}-byte filesystem limit.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Sanitizes an untrusted folder or filename stem while preserving Arabic and all other Unicode scripts.
    /// </summary>
    /// <param name="rawName">Untrusted input text.</param>
    /// <param name="fallback">Fallback text if input becomes empty.</param>
    /// <param name="maxUtf8Bytes">Maximum allowed UTF-8 byte count.</param>
    /// <returns>Safe sanitized string.</returns>
    public static string SanitizeSegmentPreserveUnicode(string? rawName, string fallback, int maxUtf8Bytes = MaxSegmentUtf8Bytes)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length);

        foreach (var ch in rawName)
        {
            if (ch == '\0' || char.IsControl(ch))
            {
                continue;
            }

            if (ch == ':')
            {
                sb.Append(';');
                continue;
            }

            if (Array.IndexOf(invalid, ch) >= 0 || Array.IndexOf(ForbiddenWindowsAndSmbChars, ch) >= 0)
            {
                sb.Append(' ');
                continue;
            }

            sb.Append(ch);
        }

        var collapsed = CollapseWhitespace(sb.ToString()).Trim(' ', '.');
        if (string.IsNullOrEmpty(collapsed) || ReservedSegmentNames.Contains(collapsed))
        {
            collapsed = fallback;
        }

        while (collapsed.StartsWith('.'))
        {
            collapsed = collapsed[1..].TrimStart();
        }

        if (string.IsNullOrEmpty(collapsed) || ReservedSegmentNames.Contains(collapsed))
        {
            collapsed = fallback;
        }

        return TruncateToUtf8Bytes(collapsed, maxUtf8Bytes, fallback);
    }

    /// <summary>
    /// Sanitizes a full filename (including extension) while preserving extension and respecting UTF-8 byte bounds.
    /// </summary>
    /// <param name="rawFileName">Raw filename from client.</param>
    /// <param name="fallbackStem">Fallback stem if empty.</param>
    /// <returns>Sanitized filename with original extension preserved.</returns>
    public static string SanitizeFileNamePreserveUnicode(string? rawFileName, string fallbackStem = "movie")
    {
        var leaf = Path.GetFileName(rawFileName ?? string.Empty);
        var ext = Path.GetExtension(leaf);
        var cleanExt = string.Empty;

        if (!string.IsNullOrEmpty(ext) && ext.Length <= 16 && !ext.Contains(' ', StringComparison.Ordinal))
        {
            var extBody = SanitizeSegmentPreserveUnicode(ext.TrimStart('.'), string.Empty, 15).ToLowerInvariant();
            if (!string.IsNullOrEmpty(extBody))
            {
                cleanExt = "." + extBody;
            }
        }

        var rawStem = ext.Length > 0 && leaf.Length >= ext.Length ? leaf[..^ext.Length] : leaf;
        var stemMaxBytes = Math.Max(32, MaxSegmentUtf8Bytes - Encoding.UTF8.GetByteCount(cleanExt));
        var cleanStem = SanitizeSegmentPreserveUnicode(rawStem, fallbackStem, stemMaxBytes);
        return cleanStem + cleanExt;
    }

    /// <summary>
    /// Resolves a candidate path inside <paramref name="rootPath"/> and verifies no symlink/reparse point exists along the path.
    /// </summary>
    /// <param name="rootPath">Authorized root directory.</param>
    /// <param name="relativeSegments">Relative segments beneath <paramref name="rootPath"/>.</param>
    /// <returns>Resolved canonical path strictly within <paramref name="rootPath"/>.</returns>
    public static string ResolveContainedNoSymlinks(string rootPath, params string[] relativeSegments)
    {
        var rootFull = NormalizeDirectoryRoot(rootPath);
        EnsureDirectoryItselfNotSymlink(rootFull);

        var combined = rootFull;
        foreach (var seg in relativeSegments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg.Contains('\0', StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Path contains an empty or invalid segment.");
            }

            combined = Path.Combine(combined, seg);
        }

        var full = Path.GetFullPath(combined);
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        if (!full.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved path escapes the authorized library directory.");
        }

        EnsureNoSymlinkComponents(rootFull, full);
        return full;
    }

    /// <summary>
    /// Returns the plugin-owned staging base path (<c>&lt;root&gt;/.grab/jellyfin-media-upload</c>) after symlink verification.
    /// </summary>
    /// <param name="libraryRoot">Verified library root path.</param>
    /// <returns>Absolute path to the plugin-owned staging directory.</returns>
    public static string ResolvePluginStagingRoot(string libraryRoot)
    {
        return ResolveContainedNoSymlinks(libraryRoot, StagingRootDirectoryName, PluginStagingNamespace);
    }

    /// <summary>
    /// Ensures neither the library root itself nor any existing component between root and target is a symbolic link or reparse point.
    /// </summary>
    /// <param name="rootFull">Normalized library root.</param>
    /// <param name="targetFull">Canonical target path within root.</param>
    public static void EnsureNoSymlinkComponents(string rootFull, string targetFull)
    {
        EnsureDirectoryItselfNotSymlink(rootFull);

        var current = targetFull;
        while (!string.Equals(current, rootFull, StringComparison.Ordinal))
        {
            if (Directory.Exists(current))
            {
                var di = new DirectoryInfo(current);
                if (IsLink(di))
                {
                    throw new InvalidOperationException($"Path component '{current}' is a symbolic link, which is forbidden.");
                }
            }
            else if (File.Exists(current))
            {
                var fi = new FileInfo(current);
                if (IsLink(fi))
                {
                    throw new InvalidOperationException($"File '{current}' is a symbolic link, which is forbidden.");
                }
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }
    }

    /// <summary>
    /// Parses a comma-separated extension list into a normalized lowercase set including leading dots.
    /// </summary>
    /// <param name="csv">Comma-separated extension string.</param>
    /// <returns>Case-insensitive set of extensions starting with a dot.</returns>
    public static HashSet<string> ParseExtensions(string? csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv))
        {
            return set;
        }

        foreach (var raw in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = raw.Trim().TrimStart('.').ToLowerInvariant();
            if (!string.IsNullOrEmpty(cleaned) && !cleaned.Contains('/', StringComparison.Ordinal) && !cleaned.Contains('\\', StringComparison.Ordinal))
            {
                set.Add("." + cleaned);
            }
        }

        return set;
    }

    /// <summary>
    /// Checks whether a filename has an extension in the given allowlist.
    /// </summary>
    /// <param name="fileName">File name to inspect.</param>
    /// <param name="allowed">Allowed dot-prefixed extensions.</param>
    /// <returns><c>true</c> if allowed.</returns>
    public static bool IsAllowedExtension(string fileName, IReadOnlySet<string> allowed)
    {
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && allowed.Contains(ext.ToLowerInvariant());
    }

    private static void EnsureDirectoryItselfNotSymlink(string rootFull)
    {
        if (Directory.Exists(rootFull))
        {
            var di = new DirectoryInfo(rootFull);
            if (IsLink(di))
            {
                throw new InvalidOperationException("Library root directory cannot be a symbolic link.");
            }
        }
    }

    private static bool IsLink(FileSystemInfo info)
    {
        return info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static string CollapseWhitespace(string input)
    {
        var sb = new StringBuilder(input.Length);
        var prevSpace = false;
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Sanitizes an untrusted stem and truncates safely on UTF-8 rune boundaries to at most <paramref name="maxBytes"/>.
    /// </summary>
    /// <param name="value">Input string.</param>
    /// <param name="maxBytes">Byte limit.</param>
    /// <param name="fallback">Fallback text if truncated empty.</param>
    /// <returns>Truncated string within <paramref name="maxBytes"/> UTF-8 bytes.</returns>
    public static string TruncateToUtf8Bytes(string value, int maxBytes, string fallback)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
            {
                break;
            }

            sb.Append(rune.ToString());
            bytes += runeBytes;
        }

        var trimmed = sb.ToString().Trim(' ', '.');
        return string.IsNullOrEmpty(trimmed) ? fallback : trimmed;
    }
}
