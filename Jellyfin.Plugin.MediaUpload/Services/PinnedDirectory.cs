using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Pinned directory descriptor bound to a verified filesystem device and inode.
/// </summary>
public sealed class PinnedDirectory : IDisposable
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PinnedDirectory"/> class.
    /// </summary>
    /// <param name="handle">Owned directory file descriptor.</param>
    /// <param name="stat">Verified kernel statx metadata.</param>
    public PinnedDirectory(SafeFileHandle handle, LinuxNativeFs.NativeStatx stat)
    {
        Handle = handle;
        Stat = stat;
    }

    /// <summary>
    /// Gets the owned directory descriptor.
    /// </summary>
    public SafeFileHandle Handle { get; }

    /// <summary>
    /// Gets the kernel statx metadata recorded when opened.
    /// </summary>
    public LinuxNativeFs.NativeStatx Stat { get; }

    /// <summary>
    /// Gets the canonical device identifier string (<c>dev:major:minor</c>).
    /// </summary>
    public string FilesystemKey => $"dev:{Stat.DevMajor}:{Stat.DevMin}";

    /// <inheritdoc />
    public void Dispose()
    {
        Handle.Dispose();
    }
}
