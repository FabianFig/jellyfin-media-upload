using System;
using System.Diagnostics;
using System.IO;
using Jellyfin.Plugin.MediaUpload.Services;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class LinuxNativeFsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "mu-native-" + Guid.NewGuid().ToString("N"));
    public LinuxNativeFsTests() => Directory.CreateDirectory(_path);
    public void Dispose() => Directory.Delete(_path, true);

    [Fact]
    public void PinnedRoot_SurvivesPathReplacement_AndRejectsSymlinkAndHardlink()
    {
        var fs = LinuxNativeFs.Instance;
        var anchor = Path.Combine(_path, "anchor");
        Directory.CreateDirectory(anchor);
        using var root = fs.OpenPinnedRoot(anchor);
        Directory.Move(anchor, anchor + "-original");
        Directory.CreateDirectory(anchor);
        using (fs.CreateExclusiveFile(root.Handle, "proof")) { }
        Assert.True(File.Exists(Path.Combine(anchor + "-original", "proof")));
        Assert.False(File.Exists(Path.Combine(anchor, "proof")));
        File.CreateSymbolicLink(Path.Combine(anchor + "-original", "link"), "/etc/passwd");
        Assert.ThrowsAny<Exception>(() => fs.OpenExistingRegularFile(root, root.Handle, "link", false, fs.GetEffectiveUid()));
        using var process = Process.Start("ln", [Path.Combine(anchor + "-original", "proof"), Path.Combine(anchor + "-original", "hard")])!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.Throws<InvalidOperationException>(() => fs.OpenExistingRegularFile(root, root.Handle, "hard", false, fs.GetEffectiveUid()));
    }

    [Fact]
    public void Fifo_IsRejectedWithoutBlocking()
    {
        using var process = Process.Start("mkfifo", [Path.Combine(_path, "fifo")])!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        var fs = LinuxNativeFs.Instance;
        using var root = fs.OpenPinnedRoot(_path);
        Assert.Throws<InvalidOperationException>(() => fs.OpenExistingRegularFile(root, root.Handle, "fifo", false, fs.GetEffectiveUid()));
    }

    [Fact]
    public void GroupWritableRootAndStaging_AreRefusedWithoutChangingPermissions()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        Assert.False(new FilesystemTopologyService().InspectPath(_path).IsWritable);
        var fs = LinuxNativeFs.Instance;
        using var root = fs.OpenPinnedRoot(_path);
        Directory.CreateDirectory(Path.Combine(_path, "unsafe"));
        File.SetUnixFileMode(Path.Combine(_path, "unsafe"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
        Assert.Throws<UnauthorizedAccessException>(() => fs.OpenChildDirectory(root, root.Handle, ["unsafe"]));
        Assert.True((File.GetUnixFileMode(_path) & UnixFileMode.GroupWrite) != 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoReplace_PreservesEmptyAndPopulatedConcurrentDestination(bool populated)
    {
        var fs = LinuxNativeFs.Instance;
        using var root = fs.OpenPinnedRoot(_path);
        Directory.CreateDirectory(Path.Combine(_path, "source"));
        Directory.CreateDirectory(Path.Combine(_path, "target"));
        if (populated) File.WriteAllText(Path.Combine(_path, "target", "existing"), "preserve");
        Assert.Throws<LinuxNativeFs.RenameConflictException>(() => fs.RenameNoReplace(root.Handle, "source", root.Handle, "target"));
        Assert.True(Directory.Exists(Path.Combine(_path, "source")));
        if (populated) Assert.Equal("preserve", File.ReadAllText(Path.Combine(_path, "target", "existing")));
    }
}
