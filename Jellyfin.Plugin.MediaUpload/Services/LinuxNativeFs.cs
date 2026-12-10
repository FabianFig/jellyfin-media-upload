using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Production Linux-native filesystem implementation using <c>openat2</c>, pinned directory descriptors,
/// <c>statx</c>, <c>fstatvfs</c>, <c>fdatasync</c>/<c>fsync</c>, <c>unlinkat</c>, and <c>renameat2(RENAME_NOREPLACE)</c>.
/// Fails closed if native primitives are unavailable.
/// </summary>
public sealed partial class LinuxNativeFs : ILinuxFs
{
    private const long SysOpenAt2 = 437;

    private const int AtFdcwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtRemoveDir = 0x200;
    private const int AtEmptyPath = 0x1000;

    private const uint StatxBasicStats = 0x7FF;
    private const uint RenameNoReplaceFlag = 1;

    private const ulong ResolveNoXdev = 0x01;
    private const ulong ResolveNoSymlinks = 0x04;
    private const ulong ResolveBeneath = 0x08;

    private const uint ModeTypeMask = 0xF000;
    private const uint ModeRegularFile = 0x8000;
    private const uint ModeDirectory = 0x4000;
    private const uint ModeSymlink = 0xA000;

    private const uint OReadOnly = 0x0;
    private const uint OReadWrite = 0x2;
    private const uint OCreat = 0x40;
    private const uint OExcl = 0x80;
    private const uint ONonBlock = 0x800;
    private const uint OCloexec = 0x80000;

    private const ulong StRdOnly = 0x1;

    private const int ErrPerm = 1;
    private const int ErrNoEnt = 2;
    private const int ErrAccess = 13;
    private const int ErrExist = 17;
    private const int ErrXdev = 18;
    private const int ErrNotDir = 20;
    private const int ErrInval = 22;
    private const int ErrRoFs = 30;
    private const int ErrNoSys = 38;
    private const int ErrNotEmpty = 39;
    private const int ErrLoop = 40;
    private const int ErrOpNotSupp = 95;

    private static readonly Lazy<LinuxNativeFs> SharedInstance = new(() => new LinuxNativeFs());

    /// <summary>
    /// Gets the singleton <see cref="LinuxNativeFs"/> instance.
    /// </summary>
    public static LinuxNativeFs Instance => SharedInstance.Value;

    /// <inheritdoc />
    public void EnsureSupported()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new UnsupportedNativeOperationException("Media Upload requires a Linux kernel supporting openat2, statx, and renameat2.");
        }

        _ = GetArchitectureOpenFlags();

        try
        {
            using var probeDir = OpenPinnedRoot("/");
            _ = GetFilesystemStats(probeDir.Handle);
        }
        catch (UnsupportedNativeOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new UnsupportedNativeOperationException("Required Linux kernel primitives (openat2/statx/fstatvfs) are unavailable in this runtime.", ex);
        }
    }

    /// <inheritdoc />
    public uint GetEffectiveUid()
    {
        EnsureLinuxArchitecture();
        return NativeMethods.GetEuid();
    }

    /// <inheritdoc />
    public PinnedDirectory OpenPinnedRoot(string normalizedRootPath)
    {
        EnsureLinuxArchitecture();
        if (string.IsNullOrWhiteSpace(normalizedRootPath) || normalizedRootPath.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Library root path is empty or contains invalid characters.");
        }

        var (oDirectory, oNoFollow) = GetArchitectureOpenFlags();
        var how = new OpenHow
        {
            Flags = OReadOnly | oDirectory | oNoFollow | OCloexec,
            Mode = 0,
            Resolve = ResolveNoSymlinks
        };

        var fd = CallOpenAt2Cwd(normalizedRootPath, ref how);
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var stat = StatHandle(handle);
            if (!stat.IsDirectory)
            {
                throw new InvalidOperationException("Library root path is not a directory.");
            }

            return new PinnedDirectory(handle, stat);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public PinnedDirectory OpenChildDirectory(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        IReadOnlyList<string> relativeSegments,
        bool createIfMissing = false,
        uint createMode = 0x1C0,
        bool requireOwnedByCurrentUid = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(parentFd);
        ArgumentNullException.ThrowIfNull(relativeSegments);
        EnsureLinuxArchitecture();

        var expectedUid = GetEffectiveUid();
        var (oDirectory, oNoFollow) = GetArchitectureOpenFlags();
        var currentHandle = parentFd;
        var ownsCurrent = false;
        NativeStatx currentStat = StatHandle(parentFd);

        try
        {
            foreach (var segment in relativeSegments)
            {
                ValidateRelativeSingleSegment(segment);

                if (createIfMissing)
                {
                    var mk = CallMkdirAt(currentHandle, segment, createMode);
                    if (mk < 0)
                    {
                        var err = Marshal.GetLastPInvokeError();
                        if (err != ErrExist)
                        {
                            throw MapErrno(err, "Unable to create directory beneath authorized root.");
                        }
                    }
                    else
                    {
                        SyncDescriptor(currentHandle);
                    }
                }

                var how = new OpenHow
                {
                    Flags = OReadOnly | oDirectory | oNoFollow | OCloexec,
                    Mode = 0,
                    Resolve = ResolveBeneath | ResolveNoSymlinks | ResolveNoXdev
                };

                var childFd = CallOpenAt2Relative(currentHandle, segment, ref how);
                var childHandle = new SafeFileHandle(childFd, ownsHandle: true);
                try
                {
                    var stat = StatHandle(childHandle);
                    ValidatePinnedChildDirectory(root, stat, expectedUid, requireOwnedByCurrentUid);

                    if (ownsCurrent)
                    {
                        currentHandle.Dispose();
                    }

                    currentHandle = childHandle;
                    currentStat = stat;
                    ownsCurrent = true;
                }
                catch
                {
                    childHandle.Dispose();
                    throw;
                }
            }

            if (!ownsCurrent)
            {
                var dupFd = NativeMethods.Dup(currentHandle);
                if (dupFd < 0)
                {
                    throw MapErrno(Marshal.GetLastPInvokeError(), "Unable to duplicate directory descriptor.");
                }

                var dupHandle = new SafeFileHandle(dupFd, ownsHandle: true);
                return new PinnedDirectory(dupHandle, currentStat);
            }

            ownsCurrent = false;
            return new PinnedDirectory(currentHandle, currentStat);
        }
        catch
        {
            if (ownsCurrent)
            {
                currentHandle.Dispose();
            }

            throw;
        }
    }

    /// <inheritdoc />
    public OpenedFile OpenExistingRegularFile(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        string fileName,
        bool readWrite,
        uint expectedUid)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(fileName);

        var (_, oNoFollow) = GetArchitectureOpenFlags();
        var how = new OpenHow
        {
            Flags = (readWrite ? OReadWrite : OReadOnly) | ONonBlock | oNoFollow | OCloexec,
            Mode = 0,
            Resolve = ResolveBeneath | ResolveNoSymlinks | ResolveNoXdev
        };

        var fd = CallOpenAt2Relative(parentFd, fileName, ref how);
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            var stat = StatHandle(handle);
            ValidatePinnedRegularFile(root, stat, expectedUid);
            return new OpenedFile(handle, stat);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public SafeFileHandle CreateExclusiveFile(SafeFileHandle parentFd, string fileName, uint mode = 0x180)
    {
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(fileName);

        var (_, oNoFollow) = GetArchitectureOpenFlags();
        var how = new OpenHow
        {
            Flags = OReadWrite | OCreat | OExcl | oNoFollow | OCloexec,
            Mode = mode,
            Resolve = ResolveBeneath | ResolveNoSymlinks | ResolveNoXdev
        };

        var fd = CallOpenAt2Relative(parentFd, fileName, ref how);
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    /// <inheritdoc />
    public void WriteAtomicFile(
        SafeFileHandle parentFd,
        string targetFileName,
        ReadOnlySpan<byte> utf8Bytes,
        uint mode = 0x180,
        bool allowOverwrite = true,
        string tempPrefix = ".tmp")
    {
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(targetFileName);

        var tempName = $"{tempPrefix}.{Guid.NewGuid():N}.tmp";
        ValidateRelativeSingleSegment(tempName);

        using (var tmpHandle = CreateExclusiveFile(parentFd, tempName, mode))
        {
            try
            {
                using (var fs = new FileStream(tmpHandle, FileAccess.Write, bufferSize: 4096, isAsync: false))
                {
                    fs.Write(utf8Bytes);
                    fs.Flush(flushToDisk: false);
                    SyncDescriptor(tmpHandle);
                }
            }
            catch
            {
                TryUnlinkUnchecked(parentFd, tempName, 0);
                throw;
            }
        }

        try
        {
            if (allowOverwrite)
            {
                RenameOverwrite(parentFd, tempName, parentFd, targetFileName);
            }
            else
            {
                RenameNoReplace(parentFd, tempName, parentFd, targetFileName);
            }
        }
        catch
        {
            TryUnlinkUnchecked(parentFd, tempName, 0);
            throw;
        }
    }

    /// <inheritdoc />
    public string ReadBoundedTextFile(
        PinnedDirectory root,
        SafeFileHandle parentFd,
        string fileName,
        int maxBytes,
        uint expectedUid)
    {
        using var opened = OpenExistingRegularFile(root, parentFd, fileName, readWrite: false, expectedUid);
        if (opened.Stat.Size > maxBytes)
        {
            throw new InvalidDataException($"Metadata file '{fileName}' exceeds maximum allowed size ({maxBytes} bytes).");
        }

        using var fs = new FileStream(opened.Handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        var buf = new byte[maxBytes + 1];
        var total = 0;
        while (total < buf.Length)
        {
            var n = fs.Read(buf, total, buf.Length - total);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        if (total > maxBytes)
        {
            throw new InvalidDataException($"Metadata file '{fileName}' exceeds maximum allowed size ({maxBytes} bytes).");
        }

        return Encoding.UTF8.GetString(buf, 0, total);
    }

    /// <inheritdoc />
    public IReadOnlyList<DirectoryEntryInfo> EnumerateEntries(SafeFileHandle dirFd)
    {
        ArgumentNullException.ThrowIfNull(dirFd);
        EnsureLinuxArchitecture();

        // A dup shares the directory offset and would make later enumerations appear empty.
        // Open a new description of the same pinned directory instead.
        var (oDirectory, oNoFollow) = GetArchitectureOpenFlags();
        var how = new OpenHow
        {
            Flags = OReadOnly | oDirectory | oNoFollow | OCloexec,
            Resolve = ResolveBeneath | ResolveNoSymlinks | ResolveNoXdev
        };
        var dupFd = CallOpenAt2Relative(dirFd, ".", ref how);

        var dirPtr = NativeMethods.FdOpenDir(dupFd);
        if (dirPtr == IntPtr.Zero)
        {
            var err = Marshal.GetLastPInvokeError();
            _ = NativeMethods.Close(dupFd);
            throw MapErrno(err, "Unable to enumerate directory entries.");
        }

        try
        {
            var list = new List<DirectoryEntryInfo>();
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var ent = NativeMethods.ReadDir(dirPtr);
                if (ent == IntPtr.Zero)
                {
                    var err = Marshal.GetLastPInvokeError();
                    if (err != 0)
                    {
                        throw MapErrno(err, "Error while reading directory entries.");
                    }

                    break;
                }

                var dType = Marshal.ReadByte(ent, 18);
                var name = Marshal.PtrToStringUTF8(ent + 19);
                if (string.IsNullOrEmpty(name) || name is "." or "..")
                {
                    continue;
                }

                if (list.Count >= 16384)
                {
                    throw new InvalidDataException("Directory entry limit exceeded; manual inspection required.");
                }

                list.Add(new DirectoryEntryInfo(name, dType));
            }

            return list;
        }
        finally
        {
            _ = NativeMethods.CloseDir(dirPtr);
        }
    }

    /// <inheritdoc />
    public void RenameNoReplace(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
    {
        ArgumentNullException.ThrowIfNull(oldParentFd);
        ArgumentNullException.ThrowIfNull(newParentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(oldName);
        ValidateRelativeSingleSegment(newName);

        var rc = CallRenameAt2(oldParentFd, oldName, newParentFd, newName, RenameNoReplaceFlag);
        if (rc < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == ErrExist || err == ErrNotEmpty)
            {
                throw new RenameConflictException($"Target '{newName}' already exists.");
            }

            if (err == ErrNoSys || err == ErrOpNotSupp || err == ErrInval)
            {
                throw new UnsupportedNativeOperationException(
                    $"Atomic no-overwrite rename (RENAME_NOREPLACE) is unsupported on the target filesystem (errno {err}).");
            }

            throw MapErrno(err, "Atomic no-overwrite rename failed.");
        }

        SyncDescriptor(newParentFd);
        if (!ReferenceEquals(oldParentFd, newParentFd))
        {
            SyncDescriptor(oldParentFd);
        }
    }

    /// <inheritdoc />
    public void RenameOverwrite(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
    {
        ArgumentNullException.ThrowIfNull(oldParentFd);
        ArgumentNullException.ThrowIfNull(newParentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(oldName);
        ValidateRelativeSingleSegment(newName);

        var rc = CallRenameAt2(oldParentFd, oldName, newParentFd, newName, 0);
        if (rc < 0)
        {
            throw MapErrno(Marshal.GetLastPInvokeError(), "Directory/file rename failed.");
        }

        SyncDescriptor(newParentFd);
        if (!ReferenceEquals(oldParentFd, newParentFd))
        {
            SyncDescriptor(oldParentFd);
        }
    }

    /// <inheritdoc />
    public void DeleteValidatedFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, uint expectedUid)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(fileName);

        using (var opened = OpenExistingRegularFile(root, parentFd, fileName, readWrite: false, expectedUid))
        {
            _ = opened.Stat;
        }

        var rc = CallUnlinkAt(parentFd, fileName, 0);
        if (rc < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err != ErrNoEnt)
            {
                throw MapErrno(err, "Unable to delete staged file.");
            }
        }
        else
        {
            SyncDescriptor(parentFd);
        }
    }

    /// <inheritdoc />
    public void DeleteValidatedTree(PinnedDirectory root, SafeFileHandle parentFd, string dirName, uint expectedUid)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(dirName);

        using (var childDir = OpenChildDirectory(root, parentFd, [dirName], createIfMissing: false, requireOwnedByCurrentUid: true))
        {
            foreach (var entry in EnumerateEntries(childDir.Handle))
            {
                var st = StatChildNoFollow(childDir.Handle, entry.Name);
                if (st is null)
                {
                    continue;
                }

                var childStat = st.Value;
                if (childStat.DevMajor != root.Stat.DevMajor || childStat.DevMin != root.Stat.DevMin)
                {
                    throw new InvalidOperationException("Refused cleanup across filesystem mount boundary.");
                }

                if (childStat.IsSymlink)
                {
                    if (childStat.Uid != expectedUid)
                    {
                        throw new UnauthorizedAccessException("Refused cleanup of unexpected foreign symbolic link.");
                    }

                    var u = CallUnlinkAt(childDir.Handle, entry.Name, 0);
                    if (u < 0 && Marshal.GetLastPInvokeError() != ErrNoEnt)
                    {
                        throw MapErrno(Marshal.GetLastPInvokeError(), "Unable to remove unexpected symlink inside staging.");
                    }

                    continue;
                }

                if (childStat.IsDirectory)
                {
                    DeleteValidatedTree(root, childDir.Handle, entry.Name, expectedUid);
                }
                else if (childStat.IsRegularFile)
                {
                    if (childStat.Uid != expectedUid || childStat.Nlink != 1)
                    {
                        throw new UnauthorizedAccessException("Refused cleanup of file not owned by Jellyfin UID.");
                    }

                    var u = CallUnlinkAt(childDir.Handle, entry.Name, 0);
                    if (u < 0 && Marshal.GetLastPInvokeError() != ErrNoEnt)
                    {
                        throw MapErrno(Marshal.GetLastPInvokeError(), "Unable to remove staged file.");
                    }
                }
                else
                {
                    throw new InvalidOperationException("Refused cleanup of non-regular filesystem object.");
                }
            }
        }

        var rm = CallUnlinkAt(parentFd, dirName, AtRemoveDir);
        if (rm < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err != ErrNoEnt)
            {
                throw MapErrno(err, "Unable to remove validated staging directory.");
            }
        }
        else
        {
            SyncDescriptor(parentFd);
        }
    }

    /// <inheritdoc />
    public NativeStatx StatHandle(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureLinuxArchitecture();
        Span<byte> buf = stackalloc byte[256];
        buf.Clear();

        unsafe
        {
            byte empty = 0;
            fixed (byte* pBuf = buf)
            {
                var rc = NativeMethods.StatxHandle(handle, &empty, AtEmptyPath, StatxBasicStats, pBuf);
                if (rc < 0)
                {
                    throw MapErrno(Marshal.GetLastPInvokeError(), "statx failed on open descriptor.");
                }
            }
        }

        return ParseStatx(buf);
    }

    /// <inheritdoc />
    public NativeStatx? StatChildNoFollow(SafeFileHandle parentFd, string name)
    {
        ArgumentNullException.ThrowIfNull(parentFd);
        EnsureLinuxArchitecture();
        ValidateRelativeSingleSegment(name);

        Span<byte> buf = stackalloc byte[256];
        buf.Clear();
        var rc = CallStatxRelative(parentFd, name, AtSymlinkNoFollow, buf);
        if (rc < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == ErrNoEnt)
            {
                return null;
            }

            throw MapErrno(err, "statx failed on directory entry.");
        }

        return ParseStatx(buf);
    }

    /// <inheritdoc />
    public NativeFsStats GetFilesystemStats(SafeFileHandle dirFd)
    {
        ArgumentNullException.ThrowIfNull(dirFd);
        EnsureLinuxArchitecture();

        Span<byte> buf = stackalloc byte[128];
        buf.Clear();

        unsafe
        {
            fixed (byte* pBuf = buf)
            {
                var rc = NativeMethods.FStatVfs(dirFd, pBuf);
                if (rc < 0)
                {
                    throw MapErrno(Marshal.GetLastPInvokeError(), "fstatvfs failed on directory descriptor.");
                }
            }
        }

        var frsize = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(8, 8));
        var bavail = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32, 8));
        var flags = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(72, 8));
        var isRo = (flags & StRdOnly) != 0;

        ulong availableBytes;
        try
        {
            availableBytes = checked(frsize * bavail);
        }
        catch (OverflowException)
        {
            availableBytes = ulong.MaxValue;
        }

        return new NativeFsStats(availableBytes, isRo);
    }

    /// <inheritdoc />
    public (bool Writable, string? ErrorReason) ProbeWritable(PinnedDirectory root)
    {
        ArgumentNullException.ThrowIfNull(root);
        EnsureLinuxArchitecture();

        var probeName = ".mediaupload-probe-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var probeFd = CreateExclusiveFile(root.Handle, probeName, 0x180))
            {
                using var fs = new FileStream(probeFd, FileAccess.Write, bufferSize: 1, isAsync: false);
                fs.WriteByte(0);
            }

            var rc = CallUnlinkAt(root.Handle, probeName, 0);
            if (rc < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err != ErrNoEnt)
                {
                    throw MapErrno(err, "Unable to clean up write probe file.");
                }
            }

            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            TryUnlinkUnchecked(root.Handle, probeName, 0);
            return (false, "Permission denied for Jellyfin process user.");
        }
        catch (IOException ex)
        {
            TryUnlinkUnchecked(root.Handle, probeName, 0);
            return (false, ex.HResult != 0 ? "Directory is read-only or not writable." : "Directory write probe failed.");
        }
    }

    /// <inheritdoc />
    public void SetMode(SafeFileHandle handle, uint mode)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureLinuxArchitecture();
        if (NativeMethods.FChmod(handle, mode) < 0)
        {
            throw MapErrno(Marshal.GetLastPInvokeError(), "fchmod failed.");
        }
    }

    /// <inheritdoc />
    public void Truncate(SafeFileHandle handle, long length)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureLinuxArchitecture();
        if (NativeMethods.FTruncate(handle, length) < 0)
        {
            throw MapErrno(Marshal.GetLastPInvokeError(), "ftruncate failed.");
        }
    }

    /// <inheritdoc />
    public void FlushData(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureLinuxArchitecture();
        if (NativeMethods.FDataSync(handle) < 0)
        {
            throw MapErrno(Marshal.GetLastPInvokeError(), "fdatasync failed.");
        }
    }

    /// <inheritdoc />
    public void SyncDescriptor(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureLinuxArchitecture();
        if (NativeMethods.FSync(handle) < 0)
        {
            throw MapErrno(Marshal.GetLastPInvokeError(), "fsync failed.");
        }
    }

    private static void ValidateRelativeSingleSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)
            || segment is "." or ".."
            || segment.Contains('\0', StringComparison.Ordinal)
            || segment.Contains('/', StringComparison.Ordinal)
            || segment.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid relative filesystem path segment.");
        }
    }

    private static void ValidatePinnedChildDirectory(
        PinnedDirectory root,
        NativeStatx stat,
        uint expectedUid,
        bool requireOwnedByCurrentUid)
    {
        if (!stat.IsDirectory)
        {
            throw new InvalidOperationException("Target path component is not a directory.");
        }

        if (stat.DevMajor != root.Stat.DevMajor || stat.DevMin != root.Stat.DevMin)
        {
            throw new InvalidOperationException("Path crosses a filesystem mount boundary, which is forbidden.");
        }

        if (requireOwnedByCurrentUid && (stat.Uid != expectedUid || (stat.Mode & 0x12) != 0))
        {
            throw new UnauthorizedAccessException("Staging directory must be owned by Jellyfin and not writable by group or others.");
        }
    }

    private static void ValidatePinnedRegularFile(PinnedDirectory root, NativeStatx stat, uint expectedUid)
    {
        if (!stat.IsRegularFile)
        {
            throw new InvalidOperationException("Target entry is not a regular file.");
        }

        if (stat.Nlink != 1)
        {
            throw new InvalidOperationException("Target file has unexpected hard links (st_nlink != 1).");
        }

        if (stat.Uid != expectedUid || (stat.Mode & 0x12) != 0)
        {
            throw new UnauthorizedAccessException("Target file must be owned by Jellyfin and not writable by group or others.");
        }

        if (stat.DevMajor != root.Stat.DevMajor || stat.DevMin != root.Stat.DevMin)
        {
            throw new InvalidOperationException("Target file resides on an unexpected filesystem device.");
        }
    }

    private static void EnsureLinuxArchitecture()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new UnsupportedNativeOperationException("Media Upload requires a Linux host OS.");
        }

        _ = GetArchitectureOpenFlags();
    }

    private static (ulong ODirectory, ulong ONoFollow) GetArchitectureOpenFlags()
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (0x10000UL, 0x20000UL),
            Architecture.Arm64 => (0x4000UL, 0x8000UL),
            _ => throw new UnsupportedNativeOperationException(
                $"Unsupported CPU architecture '{RuntimeInformation.ProcessArchitecture}' for Linux openat2 flags.")
        };
    }

    private static NativeStatx ParseStatx(ReadOnlySpan<byte> buf)
    {
        var nlink = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(16, 4));
        var uid = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(20, 4));
        var gid = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(24, 4));
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(28, 2));
        var ino = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32, 8));
        var size = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(40, 8));
        var mtimeSec = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(112, 8));
        var devMajor = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(136, 4));
        var devMin = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(140, 4));

        return new NativeStatx(nlink, uid, gid, mode, ino, (long)size, mtimeSec, devMajor, devMin);
    }

    private static Exception MapErrno(int errno, string context)
    {
        return errno switch
        {
            ErrNoSys or ErrOpNotSupp => new UnsupportedNativeOperationException($"{context} (errno {errno}: unsupported)."),
            ErrAccess or ErrPerm => new UnauthorizedAccessException($"{context} (permission denied)."),
            ErrRoFs => new IOException($"{context} (read-only filesystem).", errno),
            ErrLoop => new InvalidOperationException($"{context} (symbolic link traversal blocked)."),
            ErrXdev => new InvalidOperationException($"{context} (cross-device mount crossing blocked)."),
            ErrNotDir => new InvalidOperationException($"{context} (expected directory)."),
            ErrExist => new IOException($"{context} (entry already exists).", errno),
            ErrNoEnt => new FileNotFoundException($"{context} (entry not found)."),
            _ => new IOException($"{context} (errno {errno}).", errno)
        };
    }

    private static unsafe int WithUtf8Path(string value, Func<IntPtr, int> invoke)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length) + 1;
        var rented = maxBytes > 512 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> utf8 = rented is not null ? rented : stackalloc byte[512];
            utf8[Encoding.UTF8.GetBytes(value, utf8)] = 0;
            fixed (byte* pPath = utf8)
            {
                return invoke((IntPtr)pPath);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static unsafe int CallOpenAt2Cwd(string path, ref OpenHow how)
    {
        fixed (OpenHow* pHow = &how)
        {
            var pHowPtr = pHow;
            var fd = WithUtf8Path(path, p =>
            {
                var r = NativeMethods.SyscallOpenAt2Cwd(SysOpenAt2, AtFdcwd, (byte*)p, pHowPtr, (nuint)sizeof(OpenHow));
                return checked((int)r);
            });
            if (fd < 0)
            {
                throw MapErrno(Marshal.GetLastPInvokeError(), "Unable to open authorized directory root");
            }

            return fd;
        }
    }

    private static unsafe int CallOpenAt2Relative(SafeFileHandle dirFd, string segment, ref OpenHow how)
    {
        fixed (OpenHow* pHow = &how)
        {
            var pHowPtr = pHow;
            var fd = WithUtf8Path(segment, p =>
            {
                var r = NativeMethods.SyscallOpenAt2Handle(SysOpenAt2, dirFd, (byte*)p, pHowPtr, (nuint)sizeof(OpenHow));
                return checked((int)r);
            });
            if (fd < 0)
            {
                throw MapErrno(Marshal.GetLastPInvokeError(), $"Unable to open '{segment}' beneath pinned directory");
            }

            return fd;
        }
    }

    private static unsafe int CallMkdirAt(SafeFileHandle dirFd, string segment, uint mode)
    {
        return WithUtf8Path(segment, p => NativeMethods.MkdirAt(dirFd, (byte*)p, mode));
    }

    private static unsafe int CallUnlinkAt(SafeFileHandle dirFd, string segment, int flags)
    {
        return WithUtf8Path(segment, p => NativeMethods.UnlinkAt(dirFd, (byte*)p, flags));
    }

    private static void TryUnlinkUnchecked(SafeFileHandle dirFd, string segment, int flags)
    {
        try
        {
            _ = CallUnlinkAt(dirFd, segment, flags);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static unsafe int CallRenameAt2(SafeFileHandle oldDirFd, string oldName, SafeFileHandle newDirFd, string newName, uint flags)
    {
        return WithUtf8Path(oldName, pOld =>
            WithUtf8Path(newName, pNew =>
                NativeMethods.RenameAt2(oldDirFd, (byte*)pOld, newDirFd, (byte*)pNew, flags)));
    }

    private static unsafe int CallStatxRelative(SafeFileHandle dirFd, string name, int flags, Span<byte> buf)
    {
        fixed (byte* pBuf = buf)
        {
            var pBufPtr = pBuf;
            return WithUtf8Path(name, pPath => NativeMethods.StatxRelative(dirFd, (byte*)pPath, flags, StatxBasicStats, pBufPtr));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    /// <summary>
    /// Kernel statx snapshot for a file or directory descriptor.
    /// </summary>
    /// <param name="Nlink">Hard-link count.</param>
    /// <param name="Uid">Owner UID.</param>
    /// <param name="Gid">Owner GID.</param>
    /// <param name="Mode">POSIX file type and permission mode bits.</param>
    /// <param name="Inode">Filesystem inode number.</param>
    /// <param name="Size">Byte size.</param>
    /// <param name="MtimeSeconds">Last modification epoch seconds.</param>
    /// <param name="DevMajor">Block device major number.</param>
    /// <param name="DevMin">Block device minor number.</param>
    public readonly record struct NativeStatx(
        uint Nlink,
        uint Uid,
        uint Gid,
        ushort Mode,
        ulong Inode,
        long Size,
        long MtimeSeconds,
        uint DevMajor,
        uint DevMin)
    {
        /// <summary>
        /// Gets a value indicating whether the descriptor refers to a regular file.
        /// </summary>
        public bool IsRegularFile => (Mode & ModeTypeMask) == ModeRegularFile;

        /// <summary>
        /// Gets a value indicating whether the descriptor refers to a directory.
        /// </summary>
        public bool IsDirectory => (Mode & ModeTypeMask) == ModeDirectory;

        /// <summary>
        /// Gets a value indicating whether the descriptor refers to a symbolic link.
        /// </summary>
        public bool IsSymlink => (Mode & ModeTypeMask) == ModeSymlink;

        /// <summary>
        /// Gets the canonical <c>dev:major:minor</c> identifier.
        /// </summary>
        public string FilesystemKey => $"dev:{DevMajor}:{DevMin}";
    }

    /// <summary>
    /// Filesystem free-space and read-only status from <c>fstatvfs</c>.
    /// </summary>
    /// <param name="AvailableBytes">Unprivileged available space in bytes.</param>
    /// <param name="IsReadOnly">True if <c>ST_RDONLY</c> is set.</param>
    public readonly record struct NativeFsStats(ulong AvailableBytes, bool IsReadOnly);

    /// <summary>
    /// Directory entry name and kernel <c>d_type</c>.
    /// </summary>
    /// <param name="Name">Entry name.</param>
    /// <param name="TypeHint">Dirent <c>d_type</c> byte.</param>
    public readonly record struct DirectoryEntryInfo(string Name, byte TypeHint);

    /// <summary>
    /// Opened regular file descriptor with verified <c>statx</c> snapshot.
    /// </summary>
    public sealed class OpenedFile : IDisposable
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="OpenedFile"/> class.
        /// </summary>
        /// <param name="handle">Owned descriptor.</param>
        /// <param name="stat">Verified statx metadata.</param>
        public OpenedFile(SafeFileHandle handle, NativeStatx stat)
        {
            Handle = handle;
            Stat = stat;
        }

        /// <summary>
        /// Gets the owned file descriptor.
        /// </summary>
        public SafeFileHandle Handle { get; }

        /// <summary>
        /// Gets the kernel statx snapshot.
        /// </summary>
        public NativeStatx Stat { get; }

        /// <inheritdoc />
        public void Dispose()
        {
            Handle.Dispose();
        }
    }

    /// <summary>
    /// Thrown when <c>renameat2(..., RENAME_NOREPLACE)</c> rejects an existing destination directory or file (<c>EEXIST</c>).
    /// </summary>
    public sealed class RenameConflictException : IOException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="RenameConflictException"/> class.
        /// </summary>
        /// <param name="message">Conflict message.</param>
        public RenameConflictException(string message)
            : base(message, ErrExist)
        {
        }
    }

    /// <summary>
    /// Thrown when required native Linux security/atomicity primitives are unsupported and execution fails closed.
    /// </summary>
    public sealed class UnsupportedNativeOperationException : NotSupportedException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UnsupportedNativeOperationException"/> class.
        /// </summary>
        /// <param name="message">Error message.</param>
        public UnsupportedNativeOperationException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="UnsupportedNativeOperationException"/> class.
        /// </summary>
        /// <param name="message">Error message.</param>
        /// <param name="innerException">Inner exception.</param>
        public UnsupportedNativeOperationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private static unsafe partial class NativeMethods
    {
        [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial long SyscallOpenAt2Cwd(long number, int dirfd, byte* pathname, OpenHow* how, nuint size);

        [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial long SyscallOpenAt2Handle(long number, SafeFileHandle dirfd, byte* pathname, OpenHow* how, nuint size);

        [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int StatxHandle(SafeFileHandle dirfd, byte* pathname, int flags, uint mask, byte* statxbuf);

        [LibraryImport("libc", EntryPoint = "statx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int StatxRelative(SafeFileHandle dirfd, byte* pathname, int flags, uint mask, byte* statxbuf);

        [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int MkdirAt(SafeFileHandle dirfd, byte* pathname, uint mode);

        [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int UnlinkAt(SafeFileHandle dirfd, byte* pathname, int flags);

        [LibraryImport("libc", EntryPoint = "renameat2", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int RenameAt2(SafeFileHandle olddirfd, byte* oldpath, SafeFileHandle newdirfd, byte* newpath, uint flags);

        [LibraryImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int FChmod(SafeFileHandle fd, uint mode);

        [LibraryImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int FTruncate(SafeFileHandle fd, long length);

        [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int FSync(SafeFileHandle fd);

        [LibraryImport("libc", EntryPoint = "fdatasync", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int FDataSync(SafeFileHandle fd);

        [LibraryImport("libc", EntryPoint = "fstatvfs", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int FStatVfs(SafeFileHandle fd, byte* buf);

        [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int Dup(SafeFileHandle fd);

        [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int Close(int fd);

        [LibraryImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial IntPtr FdOpenDir(int fd);

        [LibraryImport("libc", EntryPoint = "readdir", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial IntPtr ReadDir(IntPtr dirp);

        [LibraryImport("libc", EntryPoint = "closedir", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial int CloseDir(IntPtr dirp);

        [LibraryImport("libc", EntryPoint = "geteuid", SetLastError = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static partial uint GetEuid();
    }
}
