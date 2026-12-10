using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Provides kernel-verified filesystem device identification, read-only mount detection,
/// descriptor-relative writability probing, and free-space checks.
/// </summary>
public sealed class FilesystemTopologyService
{
    private const string ProcMountInfoPath = "/proc/self/mountinfo";
    private readonly ILinuxFs _linuxFs;

    /// <summary>
    /// Initializes a new instance of the <see cref="FilesystemTopologyService"/> class using <see cref="LinuxNativeFs.Instance"/>.
    /// </summary>
    public FilesystemTopologyService()
        : this(LinuxNativeFs.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FilesystemTopologyService"/> class with a custom native filesystem implementation.
    /// </summary>
    /// <param name="linuxFs">Linux-native filesystem abstraction.</param>
    public FilesystemTopologyService(ILinuxFs linuxFs)
    {
        _linuxFs = linuxFs ?? throw new ArgumentNullException(nameof(linuxFs));
    }

    /// <summary>
    /// Resolves filesystem identity, device/inode pinning metadata, read-only status, and available capacity using pinned descriptors.
    /// </summary>
    /// <param name="directoryPath">Directory path to inspect.</param>
    /// <returns>Filesystem descriptor containing sanitized reasons if unwritable.</returns>
    public FilesystemProbeResult InspectPath(string directoryPath)
    {
        _linuxFs.EnsureSupported();

        var fullPath = PathSecurityGuard.NormalizeDirectoryRoot(directoryPath);
        try
        {
            using var root = _linuxFs.OpenPinnedRoot(fullPath);
            var stats = _linuxFs.GetFilesystemStats(root.Handle);
            var mountInfo = TryMatchMountInfo(fullPath);
            var isRo = stats.IsReadOnly || (mountInfo?.IsReadOnly ?? false);
            var fsKey = mountInfo is not null && !string.IsNullOrWhiteSpace(mountInfo.DeviceId)
                ? "dev:" + mountInfo.DeviceId
                : root.FilesystemKey;
            var avail = (long)Math.Min((ulong)long.MaxValue, stats.AvailableBytes);

            if (isRo)
            {
                return new FilesystemProbeResult(
                    fsKey,
                    root.Stat.DevMajor,
                    root.Stat.DevMin,
                    root.Stat.Inode,
                    IsReadOnlyMount: true,
                    IsWritable: false,
                    AvailableBytes: avail,
                    Reason: "Mounted read-only.");
            }

            if (root.Stat.Uid != _linuxFs.GetEffectiveUid() || (root.Stat.Mode & 0x12) != 0)
            {
                return new FilesystemProbeResult(
                    fsKey,
                    root.Stat.DevMajor,
                    root.Stat.DevMin,
                    root.Stat.Inode,
                    IsReadOnlyMount: false,
                    IsWritable: false,
                    AvailableBytes: avail,
                    Reason: "Upload root must be owned by Jellyfin and not writable by group or others.");
            }

            var (writable, probeError) = _linuxFs.ProbeWritable(root);
            return new FilesystemProbeResult(
                fsKey,
                root.Stat.DevMajor,
                root.Stat.DevMin,
                root.Stat.Inode,
                IsReadOnlyMount: false,
                IsWritable: writable,
                AvailableBytes: avail,
                Reason: probeError);
        }
        catch (LinuxNativeFs.UnsupportedNativeOperationException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            return new FilesystemProbeResult("missing:" + fullPath, 0, 0, 0, false, false, 0, "Directory does not exist.");
        }
        catch (UnauthorizedAccessException)
        {
            return new FilesystemProbeResult("denied:" + fullPath, 0, 0, 0, false, false, 0, "Permission denied for Jellyfin process user.");
        }
        catch (InvalidOperationException ex)
        {
            var reason = ex.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase)
                ? "Library root cannot be a symbolic link."
                : "Directory cannot be used safely as an upload root.";
            return new FilesystemProbeResult("invalid:" + fullPath, 0, 0, 0, false, false, 0, reason);
        }
        catch (IOException)
        {
            return new FilesystemProbeResult("ioerror:" + fullPath, 0, 0, 0, false, false, 0, "Directory is unavailable or read-only.");
        }
    }

    /// <summary>
    /// Parses <c>/proc/self/mountinfo</c> lines and returns the deepest matching mount entry for <paramref name="fullPath"/>.
    /// </summary>
    /// <param name="fullPath">Normalized path to match.</param>
    /// <param name="mountInfoLines">Lines from mountinfo.</param>
    /// <returns>Matching mount entry or <c>null</c>.</returns>
    public static MountInfoEntry? MatchMountInfoLines(string fullPath, IEnumerable<string> mountInfoLines)
    {
        MountInfoEntry? best = null;
        var bestLen = -1;

        foreach (var line in mountInfoLines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split(' ');
            if (parts.Length < 6)
            {
                continue;
            }

            var deviceId = parts[2];
            var mountPoint = UnescapeMountPoint(parts[4]);
            var mountOptions = parts[5].Split(',', StringSplitOptions.RemoveEmptyEntries);
            var isRo = mountOptions.Contains("ro", StringComparer.OrdinalIgnoreCase);

            if (!IsPathUnderOrEqual(fullPath, mountPoint))
            {
                continue;
            }

            if (mountPoint.Length > bestLen)
            {
                bestLen = mountPoint.Length;
                best = new MountInfoEntry(deviceId, mountPoint, isRo);
            }
        }

        return best;
    }

    private static MountInfoEntry? TryMatchMountInfo(string fullPath)
    {
        try
        {
            if (!File.Exists(ProcMountInfoPath))
            {
                return null;
            }

            return MatchMountInfoLines(fullPath, File.ReadLines(ProcMountInfoPath));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsPathUnderOrEqual(string fullPath, string mountPoint)
    {
        if (string.Equals(mountPoint, "/", StringComparison.Ordinal))
        {
            return fullPath.StartsWith('/');
        }

        if (string.Equals(fullPath, mountPoint, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = mountPoint.EndsWith('/') ? mountPoint : mountPoint + '/';
        return fullPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string UnescapeMountPoint(string raw)
    {
        return raw
            .Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal);
    }

    /// <summary>
    /// Parsed mountinfo entry.
    /// </summary>
    /// <param name="DeviceId">Kernel <c>major:minor</c> block device identifier.</param>
    /// <param name="MountPoint">Mount point path.</param>
    /// <param name="IsReadOnly">Whether the mount has the <c>ro</c> option.</param>
    public sealed record MountInfoEntry(string DeviceId, string MountPoint, bool IsReadOnly);

    /// <summary>
    /// Filesystem probe summary for a library location.
    /// </summary>
    /// <param name="FilesystemKey">Shared underlying filesystem identifier.</param>
    /// <param name="DeviceMajor">Block device major number.</param>
    /// <param name="DeviceMinor">Block device minor number.</param>
    /// <param name="RootInode">Root directory inode number.</param>
    /// <param name="IsReadOnlyMount">True if mounted read-only.</param>
    /// <param name="IsWritable">True if probe write succeeded.</param>
    /// <param name="AvailableBytes">Free bytes reported by filesystem.</param>
    /// <param name="Reason">Sanitized reason if not writable.</param>
    public sealed record FilesystemProbeResult(
        string FilesystemKey,
        uint DeviceMajor,
        uint DeviceMinor,
        ulong RootInode,
        bool IsReadOnlyMount,
        bool IsWritable,
        long AvailableBytes,
        string? Reason);
}
