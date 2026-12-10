using System;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Kernel-verified Linux filesystem abstraction anchored on pinned directory descriptors.
/// </summary>
public interface ILinuxFs
{
    /// <summary>
    /// Verifies native kernel primitives (<c>openat2</c>, <c>renameat2</c>, <c>statx</c>) are supported.
    /// </summary>
    void EnsureSupported();

    /// <summary>
    /// Gets the current process effective UID.
    /// </summary>
    /// <returns>Effective user ID.</returns>
    uint GetEffectiveUid();

    /// <summary>
    /// Opens an authorized root directory via <c>openat2</c> with <c>O_DIRECTORY | O_NOFOLLOW</c> and <c>RESOLVE_NO_SYMLINKS</c>.
    /// </summary>
    /// <param name="normalizedRootPath">Normalized absolute root directory path.</param>
    /// <returns>Pinned root directory descriptor and kernel metadata.</returns>
    PinnedDirectory OpenPinnedRoot(string normalizedRootPath);

    /// <summary>
    /// Opens an existing relative directory strictly beneath <paramref name="parentFd"/>, optionally creating segments via <c>mkdirat</c>.
    /// </summary>
    /// <param name="root">Pinned authorized root descriptor.</param>
    /// <param name="parentFd">Starting directory descriptor (at or beneath <paramref name="root"/>).</param>
    /// <param name="relativeSegments">Single path segments to traverse cleanly without symlinks or mount crossings.</param>
    /// <param name="createIfMissing">Whether to create missing directories with <paramref name="createMode"/>.</param>
    /// <param name="createMode">POSIX permission bits (e.g. <c>0700</c>).</param>
    /// <param name="requireOwnedByCurrentUid">Whether every traversed directory must match process EUID.</param>
    /// <returns>Pinned child directory handle and <c>statx</c> metadata.</returns>
    PinnedDirectory OpenChildDirectory(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        IReadOnlyList<string> relativeSegments,
        bool createIfMissing = false,
        uint createMode = 0x1C0,
        bool requireOwnedByCurrentUid = true);

    /// <summary>
    /// Opens an existing regular file strictly beneath <paramref name="parentFd"/> and validates file type, ownership, device, and <c>st_nlink == 1</c>.
    /// </summary>
    /// <param name="root">Pinned root.</param>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="fileName">Single filename segment.</param>
    /// <param name="readWrite">Whether to open read-write instead of read-only.</param>
    /// <param name="expectedUid">Expected owner UID.</param>
    /// <returns>Validated handle and file metadata.</returns>
    LinuxNativeFs.OpenedFile OpenExistingRegularFile(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        string fileName,
        bool readWrite,
        uint expectedUid);

    /// <summary>
    /// Creates a brand-new regular file exclusively (<c>O_CREAT | O_EXCL</c>) strictly beneath <paramref name="parentFd"/>.
    /// </summary>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="fileName">Single filename segment.</param>
    /// <param name="mode">POSIX permission mode (default <c>0600</c>).</param>
    /// <returns>Exclusive file handle.</returns>
    SafeFileHandle CreateExclusiveFile(SafeFileHandle parentFd, string fileName, uint mode = 0x180);

    /// <summary>
    /// Atomically writes or replaces a file using an exclusive random temporary file, <c>fsync(file)</c>, <c>renameat2</c>, and <c>fsync(dir)</c>.
    /// </summary>
    /// <param name="parentFd">Pinned parent directory descriptor.</param>
    /// <param name="targetFileName">Target filename in <paramref name="parentFd"/>.</param>
    /// <param name="utf8Bytes">Payload bytes to write.</param>
    /// <param name="mode">POSIX permission bits (default <c>0600</c>).</param>
    /// <param name="allowOverwrite">When false, uses <c>RENAME_NOREPLACE</c>.</param>
    /// <param name="tempPrefix">Temporary file prefix.</param>
    void WriteAtomicFile(
        SafeFileHandle parentFd,
        string targetFileName,
        ReadOnlySpan<byte> utf8Bytes,
        uint mode = 0x180,
        bool allowOverwrite = true,
        string tempPrefix = ".tmp");

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> from a validated regular file beneath <paramref name="parentFd"/>.
    /// </summary>
    /// <param name="root">Pinned root.</param>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="fileName">Filename to read.</param>
    /// <param name="maxBytes">Hard maximum byte budget.</param>
    /// <param name="expectedUid">Expected file owner UID.</param>
    /// <returns>UTF-8 string content.</returns>
    string ReadBoundedTextFile(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        string fileName,
        int maxBytes,
        uint expectedUid);

    /// <summary>
    /// Lists child entry names inside <paramref name="dirFd"/> (excluding <c>.</c> and <c>..</c>) via <c>fdopendir</c>/<c>readdir</c>.
    /// </summary>
    /// <param name="dirFd">Pinned directory handle.</param>
    /// <returns>Child entry names and optional <c>d_type</c>.</returns>
    IReadOnlyList<LinuxNativeFs.DirectoryEntryInfo> EnumerateEntries(SafeFileHandle dirFd);

    /// <summary>
    /// Calls <c>renameat2</c> without overwriting any existing destination (always fails on <c>ENOSYS</c>/<c>EOPNOTSUPP</c>/<c>EEXIST</c>).
    /// </summary>
    /// <param name="oldParentFd">Source parent directory descriptor.</param>
    /// <param name="oldName">Source entry name.</param>
    /// <param name="newParentFd">Destination parent directory descriptor.</param>
    /// <param name="newName">Destination entry name.</param>
    void RenameNoReplace(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName);

    /// <summary>
    /// Calls <c>renameat2(..., flags: 0)</c> for intentional intra-staging moves and fsyncs both parent directories.
    /// </summary>
    /// <param name="oldParentFd">Source parent directory descriptor.</param>
    /// <param name="oldName">Source entry name.</param>
    /// <param name="newParentFd">Destination parent directory descriptor.</param>
    /// <param name="newName">Destination entry name.</param>
    void RenameOverwrite(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName);

    /// <summary>
    /// Deletes a single validated regular file beneath <paramref name="parentFd"/>.
    /// </summary>
    /// <param name="root">Pinned root.</param>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="fileName">Filename to delete.</param>
    /// <param name="expectedUid">Expected owner UID.</param>
    void DeleteValidatedFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, uint expectedUid);

    /// <summary>
    /// Recursively deletes a validated plugin-owned subdirectory strictly beneath <paramref name="parentFd"/> without following symlinks or crossing mounts.
    /// </summary>
    /// <param name="root">Pinned root.</param>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="dirName">Subdirectory name to remove.</param>
    /// <param name="expectedUid">Expected owner UID.</param>
    void DeleteValidatedTree(PinnedDirectory root, SafeFileHandle parentFd, string dirName, uint expectedUid);

    /// <summary>
    /// Checks <c>statx</c> directly on an open descriptor.
    /// </summary>
    /// <param name="handle">Open descriptor.</param>
    /// <returns>Statx info.</returns>
    LinuxNativeFs.NativeStatx StatHandle(SafeFileHandle handle);

    /// <summary>
    /// Checks <c>statx</c> on a direct child name without following symlinks (<c>AT_SYMLINK_NOFOLLOW</c>).
    /// </summary>
    /// <param name="parentFd">Pinned parent directory handle.</param>
    /// <param name="name">Direct child entry name.</param>
    /// <returns>Statx info if present, or null when <c>ENOENT</c>.</returns>
    LinuxNativeFs.NativeStatx? StatChildNoFollow(SafeFileHandle parentFd, string name);

    /// <summary>
    /// Reads kernel filesystem capacity and read-only mount status via <c>fstatvfs</c> on a pinned directory descriptor.
    /// </summary>
    /// <param name="dirFd">Pinned directory handle.</param>
    /// <returns>Available bytes and read-only mount bit.</returns>
    LinuxNativeFs.NativeFsStats GetFilesystemStats(SafeFileHandle dirFd);

    /// <summary>
    /// Probes writability of <paramref name="root"/> using an exclusive <c>openat2</c> file + <c>unlinkat</c>.
    /// </summary>
    /// <param name="root">Pinned library root.</param>
    /// <returns>True when writable, or false with sanitized reason.</returns>
    (bool Writable, string? ErrorReason) ProbeWritable(PinnedDirectory root);

    /// <summary>
    /// Changes POSIX mode on an open file or directory descriptor (<c>fchmod</c>).
    /// </summary>
    /// <param name="handle">Open descriptor.</param>
    /// <param name="mode">POSIX mode bits.</param>
    void SetMode(SafeFileHandle handle, uint mode);

    /// <summary>
    /// Truncates an open file descriptor to <paramref name="length"/> (<c>ftruncate</c>).
    /// </summary>
    /// <param name="handle">Open file descriptor.</param>
    /// <param name="length">New length in bytes.</param>
    void Truncate(SafeFileHandle handle, long length);

    /// <summary>
    /// Synchronizes data blocks of an open file descriptor (<c>fdatasync</c>).
    /// </summary>
    /// <param name="handle">Open file descriptor.</param>
    void FlushData(SafeFileHandle handle);

    /// <summary>
    /// Synchronizes file/directory metadata and entries (<c>fsync</c>).
    /// </summary>
    /// <param name="handle">Open descriptor.</param>
    void SyncDescriptor(SafeFileHandle handle);
}
