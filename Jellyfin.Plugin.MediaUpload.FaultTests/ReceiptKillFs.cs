using Jellyfin.Plugin.MediaUpload.Services;
using Microsoft.Win32.SafeHandles;

public sealed class ReceiptKillFs : ILinuxFs
    {
        private readonly ILinuxFs _inner;

        public ReceiptKillFs(ILinuxFs inner)
        {
            _inner = inner;
        }

        public void EnsureSupported() => _inner.EnsureSupported();
        public uint GetEffectiveUid() => _inner.GetEffectiveUid();
        public PinnedDirectory OpenPinnedRoot(string normalizedRootPath) => _inner.OpenPinnedRoot(normalizedRootPath);
        public PinnedDirectory OpenChildDirectory(PinnedDirectory root, SafeFileHandle parentFd, IReadOnlyList<string> relativeSegments, bool createIfMissing = false, uint createMode = 0x1C0, bool requireOwnedByCurrentUid = true)
            => _inner.OpenChildDirectory(root, parentFd, relativeSegments, createIfMissing, createMode, requireOwnedByCurrentUid);
        public LinuxNativeFs.OpenedFile OpenExistingRegularFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, bool readWrite, uint expectedUid)
            => _inner.OpenExistingRegularFile(root, parentFd, fileName, readWrite, expectedUid);
        public SafeFileHandle CreateExclusiveFile(SafeFileHandle parentFd, string fileName, uint mode = 0x180)
            => _inner.CreateExclusiveFile(parentFd, fileName, mode);
        public void WriteAtomicFile(SafeFileHandle parentFd, string targetFileName, ReadOnlySpan<byte> utf8Bytes, uint mode = 0x180, bool allowOverwrite = true, string tempPrefix = ".tmp")
        {
            if (tempPrefix == ".rcpt")
            {
                using var handle = _inner.CreateExclusiveFile(parentFd, ".rcpt-fault-exclusive.tmp");
                using var stream = new FileStream(handle, FileAccess.Write);
                stream.Write(utf8Bytes[..(utf8Bytes.Length / 2)]);
                stream.Flush();
                _inner.SyncDescriptor(handle);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            }
            _inner.WriteAtomicFile(parentFd, targetFileName, utf8Bytes, mode, allowOverwrite, tempPrefix);
        }
        public string ReadBoundedTextFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, int maxBytes, uint expectedUid)
            => _inner.ReadBoundedTextFile(root, parentFd, fileName, maxBytes, expectedUid);
        public IReadOnlyList<LinuxNativeFs.DirectoryEntryInfo> EnumerateEntries(SafeFileHandle dirFd) => _inner.EnumerateEntries(dirFd);
        public void RenameOverwrite(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
            => _inner.RenameOverwrite(oldParentFd, oldName, newParentFd, newName);
        public void DeleteValidatedFile(PinnedDirectory root, SafeFileHandle parentFd, string fileName, uint expectedUid)
            => _inner.DeleteValidatedFile(root, parentFd, fileName, expectedUid);
        public void DeleteValidatedTree(PinnedDirectory root, SafeFileHandle parentFd, string dirName, uint expectedUid)
            => _inner.DeleteValidatedTree(root, parentFd, dirName, expectedUid);
        public LinuxNativeFs.NativeStatx StatHandle(SafeFileHandle handle) => _inner.StatHandle(handle);
        public LinuxNativeFs.NativeStatx? StatChildNoFollow(SafeFileHandle parentFd, string name) => _inner.StatChildNoFollow(parentFd, name);
        public LinuxNativeFs.NativeFsStats GetFilesystemStats(SafeFileHandle dirFd) => _inner.GetFilesystemStats(dirFd);
        public (bool Writable, string? ErrorReason) ProbeWritable(PinnedDirectory root) => _inner.ProbeWritable(root);
        public void SetMode(SafeFileHandle handle, uint mode) => _inner.SetMode(handle, mode);
        public void Truncate(SafeFileHandle handle, long length) => _inner.Truncate(handle, length);
        public void FlushData(SafeFileHandle handle) => _inner.FlushData(handle);
        public void SyncDescriptor(SafeFileHandle handle) => _inner.SyncDescriptor(handle);

        public void RenameNoReplace(SafeFileHandle oldParentFd, string oldName, SafeFileHandle newParentFd, string newName)
        {
            _inner.RenameNoReplace(oldParentFd, oldName, newParentFd, newName);
        }
    }

