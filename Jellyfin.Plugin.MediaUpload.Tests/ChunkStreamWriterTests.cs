using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MediaUpload.Tests;

public sealed class ChunkStreamWriterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ILinuxFs _linuxFs = LinuxNativeFs.Instance;

    public ChunkStreamWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "jf-mu-chunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public void TryParseContentRange_HandlesOffsetsOver4GiB()
    {
        const long start = 5L * 1024L * 1024L * 1024L;
        const long end = start + (8L * 1024L * 1024L) - 1;
        const long total = 20L * 1024L * 1024L * 1024L;

        Assert.True(ChunkStreamWriter.TryParseContentRange($"bytes {start}-{end}/{total}", out var s, out var e, out var t));
        Assert.Equal(start, s);
        Assert.Equal(end, e);
        Assert.Equal(total, t);

        Assert.False(ChunkStreamWriter.TryParseContentRange("bytes -1-5/10", out _, out _, out _));
        Assert.False(ChunkStreamWriter.TryParseContentRange("bytes 10-5/20", out _, out _, out _));
        Assert.False(ChunkStreamWriter.TryParseContentRange("items 0-5/10", out _, out _, out _));
    }

    [Fact]
    public async Task WriteChunkPinnedAsync_VerifiesSha256FlushesAndRollsBackInterruptedOrMismatchedChunks()
    {
        using var root = _linuxFs.OpenPinnedRoot(_tempDir);
        using (_linuxFs.CreateExclusiveFile(root.Handle, "f0.part", 0x180))
        {
        }

        var chunk0 = new byte[1024];
        new Random(42).NextBytes(chunk0);
        var hash0 = Convert.ToHexString(SHA256.HashData(chunk0)).ToLowerInvariant();

        foreach (var invalid in new string?[] { null, "", "bad", new string('z', 64) })
        {
            var rejected = await ChunkStreamWriter.WriteChunkPinnedAsync(_linuxFs, root, root.Handle, "f0.part",
                0, chunk0.Length, 2048, chunk0.Length, 8 * 1024 * 1024, invalid, new MemoryStream(chunk0), null, default);
            Assert.Equal(400, rejected.StatusCode);
            Assert.Equal(0, new FileInfo(Path.Combine(_tempDir, "f0.part")).Length);
        }

        // Valid chunk write with matching SHA-256
        using var ms0 = new MemoryStream(chunk0);
        var ok0 = await ChunkStreamWriter.WriteChunkPinnedAsync(
            _linuxFs,
            root,
            root.Handle,
            "f0.part",
            expectedOffset: 0,
            expectedChunkLength: chunk0.Length,
            totalFileBytes: 2048,
            declaredContentLength: chunk0.Length,
            maxChunkBytes: 8 * 1024 * 1024,
            expectedChunkSha256: hash0,
            bodyStream: ms0,
            logger: NullLogger.Instance,
            cancellationToken: CancellationToken.None);

        Assert.True(ok0.Ok, ok0.ErrorMessage);
        Assert.Equal(1024, ok0.NewCommittedBytes);
        Assert.Equal(hash0, ok0.ChunkSha256Hex);
        Assert.Equal(1024, new FileInfo(Path.Combine(_tempDir, "f0.part")).Length);

        // Mismatched SHA-256 on chunk 1 -> rejected 422 AND uncommitted bytes truncated cleanly back to 1024!
        var chunk1 = new byte[1024];
        new Random(43).NextBytes(chunk1);
        var wrongHash = new string('0', 64);
        using var msWrong = new MemoryStream(chunk1);
        var mismatch = await ChunkStreamWriter.WriteChunkPinnedAsync(
            _linuxFs,
            root,
            root.Handle,
            "f0.part",
            expectedOffset: 1024,
            expectedChunkLength: chunk1.Length,
            totalFileBytes: 2048,
            declaredContentLength: chunk1.Length,
            maxChunkBytes: 8 * 1024 * 1024,
            expectedChunkSha256: wrongHash,
            bodyStream: msWrong,
            logger: NullLogger.Instance,
            cancellationToken: CancellationToken.None);

        Assert.False(mismatch.Ok);
        Assert.Equal(422, mismatch.StatusCode);
        Assert.Equal(1024, new FileInfo(Path.Combine(_tempDir, "f0.part")).Length);

        // Interrupted short body -> rejected 400 AND truncated cleanly back to 1024!
        using var msShort = new MemoryStream(chunk1[..500]);
        var shortRes = await ChunkStreamWriter.WriteChunkPinnedAsync(
            _linuxFs,
            root,
            root.Handle,
            "f0.part",
            expectedOffset: 1024,
            expectedChunkLength: chunk1.Length,
            totalFileBytes: 2048,
            declaredContentLength: chunk1.Length,
            maxChunkBytes: 8 * 1024 * 1024,
            expectedChunkSha256: hash0,
            bodyStream: msShort,
            logger: NullLogger.Instance,
            cancellationToken: CancellationToken.None);

        Assert.False(shortRes.Ok);
        Assert.Equal(400, shortRes.StatusCode);
        Assert.Equal(1024, new FileInfo(Path.Combine(_tempDir, "f0.part")).Length);

        // Complete tail cleanly
        var hash1 = Convert.ToHexString(SHA256.HashData(chunk1)).ToLowerInvariant();
        using var ms1 = new MemoryStream(chunk1);
        var ok1 = await ChunkStreamWriter.WriteChunkPinnedAsync(
            _linuxFs,
            root,
            root.Handle,
            "f0.part",
            expectedOffset: 1024,
            expectedChunkLength: chunk1.Length,
            totalFileBytes: 2048,
            declaredContentLength: chunk1.Length,
            maxChunkBytes: 8 * 1024 * 1024,
            expectedChunkSha256: hash1,
            bodyStream: ms1,
            logger: NullLogger.Instance,
            cancellationToken: CancellationToken.None);

        Assert.True(ok1.Ok, ok1.ErrorMessage);
        Assert.Equal(2048, ok1.NewCommittedBytes);
        var onDisk = await File.ReadAllBytesAsync(Path.Combine(_tempDir, "f0.part"));
        Assert.Equal(chunk0, onDisk[..1024]);
        Assert.Equal(chunk1, onDisk[1024..]);
    }
}
