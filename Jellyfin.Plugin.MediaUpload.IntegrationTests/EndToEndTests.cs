using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.MediaUpload.IntegrationTests;

public sealed class EndToEndTests : IDisposable
{
    private static readonly string? BaseUrl = Environment.GetEnvironmentVariable("JELLYFIN_TEST_URL");
    private static readonly string AdminUser = Environment.GetEnvironmentVariable("JELLYFIN_ADMIN_USER") ?? "testadmin";
    private static string AdminPass => Environment.GetEnvironmentVariable("JELLYFIN_ADMIN_PASS") ?? throw new InvalidOperationException("JELLYFIN_ADMIN_PASS is required.");
    private static readonly string ViewerUser = Environment.GetEnvironmentVariable("JELLYFIN_VIEWER_USER") ?? "testviewer";
    private static string ViewerPass => Environment.GetEnvironmentVariable("JELLYFIN_VIEWER_PASS") ?? throw new InvalidOperationException("JELLYFIN_VIEWER_PASS is required.");
    private static readonly string MoviesDir = Environment.GetEnvironmentVariable("JELLYFIN_TEST_MOVIES_DIR") ?? string.Empty;
    private static readonly string ArabicDir = Environment.GetEnvironmentVariable("JELLYFIN_TEST_ARABIC_DIR") ?? string.Empty;
    private static readonly string ContainerMoviesDir = Environment.GetEnvironmentVariable("JELLYFIN_CONTAINER_MOVIES_DIR") ?? "/media/movies";
    private static readonly string SampleVideoPath = Environment.GetEnvironmentVariable("JELLYFIN_SAMPLE_VIDEO") ?? string.Empty;
    private static readonly string RestartStateFile = Environment.GetEnvironmentVariable("JELLYFIN_RESTART_STATE_FILE") ?? string.Empty;
    private static readonly bool RunLarge4GiBTest = string.Equals(Environment.GetEnvironmentVariable("JELLYFIN_LARGE_TEST"), "1", StringComparison.Ordinal);

    private readonly ITestOutputHelper _output;
    private readonly HttpClient _http;

    public EndToEndTests(ITestOutputHelper output)
    {
        _output = output;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    [Fact]
    public async Task Unauthenticated_And_NonAdmin_Requests_Are_Denied()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return;
        }

        foreach (var path in new[] { "MediaUpload/Bootstrap", "MediaUpload/Settings", "MediaUpload/Sessions" })
        {
            var resp = await _http.GetAsync(Combine(BaseUrl, path));
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        var unauthPost = await _http.PostAsJsonAsync(Combine(BaseUrl, "MediaUpload/Plan"), new { destinationId = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthPost.StatusCode);

        var (viewerToken, _) = await AuthenticateAsync(BaseUrl, ViewerUser, ViewerPass);
        using var viewerBoot = NewAuthRequest(HttpMethod.Get, Combine(BaseUrl, "MediaUpload/Bootstrap"), viewerToken);
        var viewerResp = await _http.SendAsync(viewerBoot);
        Assert.Equal(HttpStatusCode.Forbidden, viewerResp.StatusCode);

        using var viewerPlan = NewAuthRequest(HttpMethod.Post, Combine(BaseUrl, "MediaUpload/Plan"), viewerToken);
        viewerPlan.Content = JsonContent.Create(new { destinationId = "x", files = Array.Empty<object>() });
        var viewerPlanResp = await _http.SendAsync(viewerPlan);
        Assert.Equal(HttpStatusCode.Forbidden, viewerPlanResp.StatusCode);
    }

    [Fact]
    public async Task Admin_Bootstrap_Excludes_Shows_And_ReadOnly_Storage()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            return;
        }

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        using var req = NewAuthRequest(HttpMethod.Get, Combine(BaseUrl, "MediaUpload/Bootstrap"), adminToken);
        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var dests = doc.RootElement.GetProperty("destinations").EnumerateArray().ToList();

        Assert.Contains(dests, d => d.GetProperty("libraryName").GetString() == "Movies" && d.GetProperty("isWritable").GetBoolean());
        Assert.Contains(dests, d => d.GetProperty("libraryName").GetString() == "Arabic Films" && d.GetProperty("isWritable").GetBoolean());
        Assert.DoesNotContain(dests, d => d.GetProperty("libraryName").GetString() == "Shows");
        Assert.Single(dests, d => d.GetProperty("libraryName").GetString() == "Movies");
    }

    [Fact]
    public async Task Malicious_Filenames_And_Symlink_Escapes_Are_Rejected()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(MoviesDir))
        {
            return;
        }

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        var moviesDestId = await GetDestinationIdAsync(BaseUrl, adminToken, "Movies");

        foreach (var badFolder in new[] { "../escape", "sub/dir", ".grab", "bad.part" })
        {
            var plan = await PostPlanAsync(BaseUrl, adminToken, new
            {
                destinationId = moviesDestId,
                folderName = badFolder,
                files = new[] { new { clientKey = "v0", fileName = "Test.2024.mkv", sizeBytes = 1024 } }
            });
            Assert.False(plan.GetProperty("isValid").GetBoolean());
        }

        // Plant a symlink inside Movies pointing outside the library root (using container-valid target /tmp)
        var linkName = "SymlinkEscape_" + Guid.NewGuid().ToString("N")[..6];
        var linkPath = Path.Combine(MoviesDir, linkName);
        Directory.CreateSymbolicLink(linkPath, "/tmp");

        try
        {
            var plan = await PostPlanAsync(BaseUrl, adminToken, new
            {
                destinationId = moviesDestId,
                folderName = linkName,
                files = new[] { new { clientKey = "v0", fileName = "Test.2024.mkv", sizeBytes = 1024 } }
            });
            Assert.False(plan.GetProperty("isValid").GetBoolean());

            // Also test symlink inside a nested folder or destination file path via CreateSession
            var createReq = NewAuthRequest(HttpMethod.Post, Combine(BaseUrl, "MediaUpload/Sessions"), adminToken);
            createReq.Content = JsonContent.Create(new
            {
                destinationId = moviesDestId,
                folderName = linkName,
                files = new[] { new { clientKey = "v0", fileName = "Test.2024.mkv", sizeBytes = 1024 } }
            });
            var createResp = await _http.SendAsync(createReq);
            Assert.False(createResp.IsSuccessStatusCode);
            _ = ContainerMoviesDir;
        }
        finally
        {
            if (Directory.Exists(linkPath) || File.Exists(linkPath))
            {
                Directory.Delete(linkPath);
            }
        }
    }

    [Fact]
    public async Task Real_Movie_With_Unicode_And_Subtitles_Uploads_Indexes_And_Rejects_Collision()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(SampleVideoPath))
        {
            return;
        }

        var (adminToken, adminUserId) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        var arabicDestId = await GetDestinationIdAsync(BaseUrl, adminToken, "Arabic Films");

        var videoBytes = await File.ReadAllBytesAsync(SampleVideoPath);
        var enSubBytes = Encoding.UTF8.GetBytes("1\n00:00:00,100 --> 00:00:01,500\nHello world\n");
        var arSubBytes = Encoding.UTF8.GetBytes("1\n00:00:00,100 --> 00:00:01,500\nمرحبا بالعالم\n");

        var rawVideoName = "الناصر.صلاح.الدين.1963.1080p.mp4";
        var createPayload = new
        {
            destinationId = arabicDestId,
            files = new object[]
            {
                new { clientKey = "v0", fileName = rawVideoName, sizeBytes = videoBytes.LongLength, fingerprint = ComputeFingerprint(videoBytes) },
                new { clientKey = "s0", fileName = "sub.en.srt", sizeBytes = enSubBytes.LongLength, fingerprint = ComputeFingerprint(enSubBytes) },
                new { clientKey = "s1", fileName = "sub.ar.forced.srt", sizeBytes = arSubBytes.LongLength, fingerprint = ComputeFingerprint(arSubBytes) }
            }
        };

        var session = await CreateSessionAsync(BaseUrl, adminToken, createPayload);
        var batchId = session.GetProperty("batchId").GetString()!;
        var files = session.GetProperty("files").EnumerateArray().ToList();

        await UploadAllChunksAsync(BaseUrl, adminToken, batchId, files[0].GetProperty("fileId").GetString()!, videoBytes, 8 * 1024 * 1024);
        await UploadAllChunksAsync(BaseUrl, adminToken, batchId, files[1].GetProperty("fileId").GetString()!, enSubBytes, 8 * 1024 * 1024);
        await UploadAllChunksAsync(BaseUrl, adminToken, batchId, files[2].GetProperty("fileId").GetString()!, arSubBytes, 8 * 1024 * 1024);

        var fin = await FinaliseAsync(BaseUrl, adminToken, batchId);
        Assert.True(fin.GetProperty("filesFinalised").GetBoolean());

        var expectedFolder = Path.Combine(ArabicDir, "الناصر صلاح الدين (1963)");
        Assert.True(File.Exists(Path.Combine(expectedFolder, "الناصر.صلاح.الدين.1963.1080p.mp4")));
        Assert.True(File.Exists(Path.Combine(expectedFolder, "الناصر.صلاح.الدين.1963.1080p.en.srt")));
        Assert.True(File.Exists(Path.Combine(expectedFolder, "الناصر.صلاح.الدين.1963.1080p.ar.forced.srt")));

        // Verify duplicate upload collides with 409
        using var collisionReq = NewAuthRequest(HttpMethod.Post, Combine(BaseUrl, "MediaUpload/Sessions"), adminToken);
        collisionReq.Content = JsonContent.Create(createPayload);
        var collisionResp = await _http.SendAsync(collisionReq);
        Assert.Equal(HttpStatusCode.Conflict, collisionResp.StatusCode);

        // Verify Jellyfin indexes the newly uploaded movie and external subtitle tracks
        var foundMovie = false;
        var hasSubStream = false;
        for (var attempt = 0; attempt < 35; attempt++)
        {
            using var itemsReq = NewAuthRequest(
                HttpMethod.Get,
                Combine(BaseUrl, $"Users/{adminUserId}/Items?Recursive=true&IncludeItemTypes=Movie&Fields=MediaStreams,Path"),
                adminToken);
            var itemsResp = await _http.SendAsync(itemsReq);
            itemsResp.EnsureSuccessStatusCode();
            var itemsDoc = JsonDocument.Parse(await itemsResp.Content.ReadAsStringAsync());

            foreach (var item in itemsDoc.RootElement.GetProperty("Items").EnumerateArray())
            {
                var p = item.TryGetProperty("Path", out var pathProp) ? pathProp.GetString() ?? string.Empty : string.Empty;
                if (p.Contains("الناصر صلاح الدين (1963)", StringComparison.Ordinal))
                {
                    foundMovie = true;
                    if (item.TryGetProperty("MediaStreams", out var streams))
                    {
                        var subCount = streams.EnumerateArray().Count(s => s.GetProperty("Type").GetString() == "Subtitle");
                        if (subCount >= 2)
                        {
                            hasSubStream = true;
                        }
                    }
                }
            }

            if (foundMovie && hasSubStream)
            {
                break;
            }

            await Task.Delay(1000);
        }

        var refreshStatus = fin.TryGetProperty("libraryRefreshStatus", out var rsProp) ? rsProp.GetString() : null;
        var refreshMsg = fin.TryGetProperty("libraryRefreshMessage", out var rmProp) ? rmProp.GetString() : null;
        Assert.True(foundMovie, $"Uploaded movie was not indexed in Jellyfin after finalisation. RefreshStatus={refreshStatus}, RefreshMessage={refreshMsg}");
        Assert.True(hasSubStream, $"Uploaded external subtitle streams were not attached by Jellyfin. RefreshStatus={refreshStatus}, RefreshMessage={refreshMsg}");
    }

    [Fact]
    public async Task Cancel_And_Lost_Response_Duplicate_Chunk_Work_Through_Nginx()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(MoviesDir))
        {
            return;
        }

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        var moviesDestId = await GetDestinationIdAsync(BaseUrl, adminToken, "Movies");

        // 1. Cancellation cleanup
        var cancelSess = await CreateSessionAsync(BaseUrl, adminToken, new
        {
            destinationId = moviesDestId,
            folderName = "Cancel Test (2025)",
            files = new[] { new { clientKey = "v0", fileName = "Cancel.Test.2025.mkv", sizeBytes = 4 * 1024 * 1024, fingerprint = ComputeFingerprint(new byte[4 * 1024 * 1024]) } }
        });
        var cancelBatchId = cancelSess.GetProperty("batchId").GetString()!;
        var cancelFileId = cancelSess.GetProperty("files")[0].GetProperty("fileId").GetString()!;
        await UploadSingleChunkAsync(BaseUrl, adminToken, cancelBatchId, cancelFileId, 0, new byte[1024 * 1024], 4 * 1024 * 1024);

        var stagedDir = Path.Combine(MoviesDir, ".grab", "jellyfin-media-upload", cancelBatchId);
        Assert.True(Directory.Exists(stagedDir));

        using var delReq = NewAuthRequest(HttpMethod.Delete, Combine(BaseUrl, $"MediaUpload/Sessions/{cancelBatchId}"), adminToken);
        var delResp = await _http.SendAsync(delReq);
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        Assert.False(Directory.Exists(stagedDir));

        // 2. Lost HTTP response / duplicate chunk recovery
        const int totalLen = 16 * 1024 * 1024;
        var fullData = new byte[totalLen];
        new Random(99).NextBytes(fullData);
        const int chunkSize = 8 * 1024 * 1024;

        var session = await CreateSessionAsync(BaseUrl, adminToken, new
        {
            destinationId = moviesDestId,
            folderName = "Duplicate Chunk Test (2025)",
            files = new[] { new { clientKey = "v0", fileName = "Duplicate.Chunk.2025.mkv", sizeBytes = (long)totalLen, fingerprint = ComputeFingerprint(fullData) } }
        });
        var batchId = session.GetProperty("batchId").GetString()!;
        var fileId = session.GetProperty("files")[0].GetProperty("fileId").GetString()!;

        var r0 = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, 0, fullData[..chunkSize], totalLen);
        Assert.Equal(HttpStatusCode.OK, r0.StatusCode);

        var dup = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, 0, fullData[..chunkSize], totalLen);
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        var dupDoc = JsonDocument.Parse(await dup.Content.ReadAsStringAsync());
        Assert.Equal(chunkSize, dupDoc.RootElement.GetProperty("committedBytes").GetInt64());
        Assert.True(dupDoc.RootElement.GetProperty("alreadyCommitted").GetBoolean());

        var r1 = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, chunkSize, fullData[chunkSize..], totalLen);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        var fin = await FinaliseAsync(BaseUrl, adminToken, batchId);
        Assert.True(fin.GetProperty("filesFinalised").GetBoolean());
    }

    [Fact]
    public async Task RestartRecovery_Part1_UploadFirstChunk()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(RestartStateFile))
        {
            return;
        }

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        var moviesDestId = await GetDestinationIdAsync(BaseUrl, adminToken, "Movies");

        const int totalLen = 16 * 1024 * 1024;
        const int chunkSize = 8 * 1024 * 1024;
        var fullData = new byte[totalLen];
        new Random(42).NextBytes(fullData);

        var session = await CreateSessionAsync(BaseUrl, adminToken, new
        {
            destinationId = moviesDestId,
            folderName = "Server Restart Recovery (2025)",
            files = new[]
            {
                new
                {
                    clientKey = "v0",
                    fileName = "Server.Restart.Recovery.2025.mkv",
                    sizeBytes = (long)totalLen,
                    fingerprint = ComputeFingerprint(fullData)
                }
            }
        });

        var batchId = session.GetProperty("batchId").GetString()!;
        var fileId = session.GetProperty("files")[0].GetProperty("fileId").GetString()!;

        var r0 = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, 0, fullData[..chunkSize], totalLen);
        Assert.Equal(HttpStatusCode.OK, r0.StatusCode);

        var stateJson = JsonSerializer.Serialize(new
        {
            batchId,
            fileId,
            chunkSize,
            totalLen,
            expectedHash = Convert.ToHexString(SHA256.HashData(fullData))
        });
        await File.WriteAllTextAsync(RestartStateFile, stateJson);
    }

    [Fact]
    public async Task RestartRecovery_Part2_VerifyRecoveredAndComplete()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(RestartStateFile))
        {
            return;
        }

        Assert.True(File.Exists(RestartStateFile), "Restart state file from Part 1 is missing.");

        var state = JsonDocument.Parse(await File.ReadAllTextAsync(RestartStateFile)).RootElement;
        var batchId = state.GetProperty("batchId").GetString()!;
        var fileId = state.GetProperty("fileId").GetString()!;
        var chunkSize = state.GetProperty("chunkSize").GetInt32();
        var totalLen = state.GetProperty("totalLen").GetInt32();
        var expectedHash = state.GetProperty("expectedHash").GetString()!;

        var fullData = new byte[totalLen];
        new Random(42).NextBytes(fullData);

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        using var getReq = NewAuthRequest(HttpMethod.Get, Combine(BaseUrl, $"MediaUpload/Sessions/{batchId}"), adminToken);
        var getResp = await _http.SendAsync(getReq);
        getResp.EnsureSuccessStatusCode();
        var recoveredDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
        Assert.Equal(chunkSize, recoveredDoc.RootElement.GetProperty("committedBytes").GetInt64());

        var r1 = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, chunkSize, fullData[chunkSize..], totalLen);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        var fin = await FinaliseAsync(BaseUrl, adminToken, batchId);
        Assert.True(fin.GetProperty("filesFinalised").GetBoolean());

        var committedFile = Path.Combine(MoviesDir, "Server Restart Recovery (2025)", "Server.Restart.Recovery.2025.mkv");
        var actualHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(committedFile)));
        Assert.Equal(expectedHash, actualHash);
    }

    [Fact]
    public async Task Large_Over_4GiB_Chunked_Upload_Through_Nginx_Succeeds()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || !RunLarge4GiBTest)
        {
            return;
        }

        const long totalSize = (4L * 1024L * 1024L * 1024L) + (200L * 1024L * 1024L); // 4.2 GiB
        const int chunkSize = 8 * 1024 * 1024; // 8 MiB

        var (adminToken, _) = await AuthenticateAsync(BaseUrl, AdminUser, AdminPass);
        var moviesDestId = await GetDestinationIdAsync(BaseUrl, adminToken, "Movies");

        var commitmentBuffer = new byte[chunkSize];
        Array.Fill(commitmentBuffer, (byte)0x4A);
        using var commitment = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long pos = 0, index = 0; pos < totalSize; pos += chunkSize, index++)
        {
            commitmentBuffer[0] = (byte)(index & 0xFF);
            commitment.AppendData(commitmentBuffer.AsSpan(0, (int)Math.Min(chunkSize, totalSize - pos)));
        }
        var fingerprint = Convert.ToHexString(commitment.GetHashAndReset());
        var session = await CreateSessionAsync(BaseUrl, adminToken, new
        {
            destinationId = moviesDestId,
            folderName = "Large Transfer 4GiB Test (2026)",
            files = new[]
            {
                new { clientKey = "v0", fileName = "Large.Transfer.4GiB.Test.2026.mkv", sizeBytes = totalSize, fingerprint }
            }
        });
        var batchId = session.GetProperty("batchId").GetString()!;
        var fileId = session.GetProperty("files")[0].GetProperty("fileId").GetString()!;

        var chunkBuf = new byte[chunkSize];
        Array.Fill(chunkBuf, (byte)0x4A);

        var sw = Stopwatch.StartNew();
        long offset = 0;
        var chunkIdx = 0;

        while (offset < totalSize)
        {
            var len = (int)Math.Min(chunkSize, totalSize - offset);
            chunkBuf[0] = (byte)(chunkIdx & 0xFF);
            var slice = len == chunkSize ? chunkBuf : chunkBuf[..len];
            var resp = await UploadSingleChunkAsync(BaseUrl, adminToken, batchId, fileId, offset, slice, totalSize);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            offset += len;
            chunkIdx++;
        }

        sw.Stop();
        var throughputMiBps = (totalSize / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;

        var finSw = Stopwatch.StartNew();
        var fin = await FinaliseAsync(BaseUrl, adminToken, batchId);
        finSw.Stop();
        Assert.True(fin.GetProperty("filesFinalised").GetBoolean());

        var finalPath = Path.Combine(MoviesDir, "Large Transfer 4GiB Test (2026)", "Large.Transfer.4GiB.Test.2026.mkv");
        Assert.True(File.Exists(finalPath));
        Assert.Equal(totalSize, new FileInfo(finalPath).Length);

        File.Delete(finalPath);
        Directory.Delete(Path.GetDirectoryName(finalPath)!);

        _output.WriteLine(
            $"LARGE_TEST_METRICS: sizeBytes={totalSize}, chunks={chunkIdx}, elapsedSec={sw.Elapsed.TotalSeconds:F2}, " +
            $"throughputMiBps={throughputMiBps:F2}, finaliseMs={finSw.ElapsedMilliseconds}");
    }

    private async Task<(string Token, string UserId)> AuthenticateAsync(string url, string username, string password)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Combine(url, "Users/AuthenticateByName"));
        req.Headers.Add("Authorization", "MediaBrowser Client=\"MediaUploadTest\", Device=\"Integration\", DeviceId=\"int-test-1\", Version=\"1.0.0\"");
        req.Content = JsonContent.Create(new { Username = username, Pw = password });
        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("AccessToken").GetString()!;
        var userId = doc.RootElement.GetProperty("User").GetProperty("Id").GetString()!;
        return (token, userId);
    }

    private async Task<string> GetDestinationIdAsync(string url, string token, string libraryName)
    {
        using var req = NewAuthRequest(HttpMethod.Get, Combine(url, "MediaUpload/Bootstrap"), token);
        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var match = doc.RootElement.GetProperty("destinations").EnumerateArray()
            .First(d => d.GetProperty("libraryName").GetString() == libraryName);
        return match.GetProperty("destinationId").GetString()!;
    }

    private async Task<JsonElement> PostPlanAsync(string url, string token, object payload)
    {
        using var req = NewAuthRequest(HttpMethod.Post, Combine(url, "MediaUpload/Plan"), token);
        req.Content = JsonContent.Create(payload);
        var resp = await _http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<JsonElement> CreateSessionAsync(string url, string token, object payload)
    {
        using var req = NewAuthRequest(HttpMethod.Post, Combine(url, "MediaUpload/Sessions"), token);
        req.Content = JsonContent.Create(payload);
        var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"CreateSession failed ({resp.StatusCode}): {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task UploadAllChunksAsync(string url, string token, string batchId, string fileId, byte[] bytes, int chunkSize)
    {
        long offset = 0;
        while (offset < bytes.LongLength)
        {
            var len = (int)Math.Min(chunkSize, bytes.LongLength - offset);
            var slice = bytes[(int)offset..((int)offset + len)];
            var resp = await UploadSingleChunkAsync(url, token, batchId, fileId, offset, slice, bytes.LongLength);
            Assert.True(resp.IsSuccessStatusCode, $"Chunk upload failed ({resp.StatusCode}): {await resp.Content.ReadAsStringAsync()}");
            offset += len;
        }
    }

    private async Task<HttpResponseMessage> UploadSingleChunkAsync(
        string url,
        string token,
        string batchId,
        string fileId,
        long start,
        byte[] chunkBytes,
        long total)
    {
        using var req = NewAuthRequest(HttpMethod.Patch, Combine(url, $"MediaUpload/Sessions/{batchId}/Files/{fileId}"), token);
        var content = new ByteArrayContent(chunkBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + chunkBytes.Length - 1, total);
        req.Content = content;
        req.Headers.Add("X-MediaUpload-Chunk-Sha256", ComputeFingerprint(chunkBytes));
        return await _http.SendAsync(req);
    }

    private async Task<JsonElement> FinaliseAsync(string url, string token, string batchId)
    {
        using var req = NewAuthRequest(HttpMethod.Post, Combine(url, $"MediaUpload/Sessions/{batchId}/Finalise"), token);
        var resp = await _http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"Finalise failed ({resp.StatusCode}): {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static HttpRequestMessage NewAuthRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("Authorization", $"MediaBrowser Token=\"{token}\"");
        return req;
    }

    private static string Combine(string baseUrl, string rel) =>
        baseUrl.TrimEnd('/') + "/" + rel.TrimStart('/');

    private static string ComputeFingerprint(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }
}
