using System.Diagnostics;
using System.Security.Cryptography;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using Jellyfin.Plugin.MediaUpload.Services;
using Jellyfin.Plugin.MediaUpload.Tests;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using static Jellyfin.Plugin.MediaUpload.Tests.AtomicCommitServiceTests;

if (args[0] == "metadata")
{
    var expectedVersion = args[1];
    var assembly = args[2];
    var assemblyVersion = System.Reflection.AssemblyName.GetAssemblyName(assembly).Version?.ToString();
    var fileVersion = FileVersionInfo.GetVersionInfo(assembly).FileVersion;
    if (assemblyVersion != expectedVersion || fileVersion != expectedVersion)
        throw new InvalidOperationException($"Assembly/package version mismatch: {assemblyVersion}, {fileVersion}, {expectedVersion}");
    Console.WriteLine("ASSEMBLY_PACKAGE_VERSION_OK " + expectedVersion);
    return;
}

var rootPath = Path.GetFullPath(args[0]);
var mode = args[1];
Directory.CreateDirectory(rootPath);
if (mode == "boundary")
{
    var native = LinuxNativeFs.Instance;
    using var pinned = native.OpenPinnedRoot(rootPath);
    var rejected = false;
    try
    {
        using var forbidden = native.OpenChildDirectory(pinned, pinned.Handle, ["boundary"]);
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("Mount boundary was accepted");
    Console.WriteLine("SAME_DEVICE_BIND_MOUNT_REJECTED");
    return;
}
var manager = DispatchProxyHelper.CreateLibraryManager([
    new VirtualFolderInfo { ItemId = "11111111111111111111111111111111", Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [rootPath] }
], _ => null);
var catalog = new LibraryCatalogService(manager, new FilesystemTopologyService());
var config = new PluginConfiguration { MinimumFreeSpaceReserveGiB = 0, TriggerTargetedRefresh = false };
var destination = catalog.GetAdminLocations(config).Single();
catalog.UpdateAllowedDestinations(config, [destination.DestinationId]);
ILinuxFs filesystem = mode == "ReceiptDuringPersistence" ? new ReceiptKillFs(LinuxNativeFs.Instance) : LinuxNativeFs.Instance;
using var store = new UploadSessionStore(catalog, NullLogger<UploadSessionStore>.Instance, filesystem);
const string owner = "user:11111111111111111111111111111111";
if (mode != "recover")
{
    var data = new byte[1024 * 1024];
    new Random(123).NextBytes(data);
    var created = store.CreateSession(owner, new PlanUploadRequest {
        DestinationId = destination.DestinationId, FolderName = "Fault Movie (2026)",
        Files = [new PlanFileInput { ClientKey = "v", FileName = "Fault.2026.mkv", SizeBytes = data.Length, Fingerprint = Convert.ToHexString(SHA256.HashData(data)) },
                 new PlanFileInput { ClientKey = "s", FileName = "Fault.en.srt", SizeBytes = data.Length, Fingerprint = Convert.ToHexString(SHA256.HashData(data)) }]
    }, config);
    if (!created.Ok) throw new InvalidOperationException(created.Error);
    await File.WriteAllTextAsync(Path.Combine(rootPath, "batch-id"), created.Session!.BatchId);
    store.TryGetOwnedHandle(config, created.Session.BatchId, owner, out var handle, out _, out _);
    using (var ctx = store.OpenPinnedBatchContext(handle!.Record, true))
    {
        foreach (var file in handle.Record.Files)
        {
            var write = await ChunkStreamWriter.WriteChunkPinnedAsync(LinuxNativeFs.Instance, ctx.Root, ctx.FilesDir!.Handle,
                file.PartFileName, 0, data.Length, data.Length, data.Length, handle.Record.ChunkSizeBytes,
                Convert.ToHexString(SHA256.HashData(data)), new MemoryStream(data), null, default);
            if (!write.Ok) throw new InvalidOperationException(write.ErrorMessage);
            if (mode == "ChunkDataBeforeMetadata") Process.GetCurrentProcess().Kill();
            file.CommittedBytes = data.Length;
            store.PersistCommittedChunkState(ctx, handle.Record, file, 0, SHA256.HashData(data));
        }
    }
    var fileMoves = 0;
    var publishAttempts = 0;
    using var commit = new AtomicCommitService(store, catalog, manager,
        DispatchProxyHelper.CreateProviderManager((_, _) => { }), DispatchProxyHelper.CreateDirectoryService(),
        NullLogger<AtomicCommitService>.Instance, faultHook: (point, _) => {
            if (mode == "CollisionRename" && point == "AfterPublishingPersistedBeforeRename")
            {
                if (++publishAttempts == 1) Directory.CreateDirectory(Path.Combine(rootPath, "Fault Movie (2026)"));
                else Process.GetCurrentProcess().Kill();
            }
            if ((mode == "PartialPreparation" && point == "BeforePreparingFileMove" && ++fileMoves == 2) || point == mode)
                Process.GetCurrentProcess().Kill();
        });
    await commit.FinaliseAsync(handle!, config);
    if (mode == "CollisionRename") await commit.FinaliseAsync(handle!, config, new FinaliseUploadRequest { FolderName = "Fault Movie Alternative (2026)" });
    throw new InvalidOperationException("Fault point was not reached");
}
var batchId = await File.ReadAllTextAsync(Path.Combine(rootPath, "batch-id"));
if (!store.TryGetOwnedBatchOrReceipt(config, batchId, owner, out var recovered, out var receipt, out _, out var error)) throw new InvalidOperationException(error);
if (receipt is null)
{
    if (recovered!.Record.Files.Any(f => f.CommittedBytes == 0))
    {
        foreach (var file in recovered.Record.Files)
        {
            if (file.CommittedBytes != 0) continue;
            var data = new byte[1024 * 1024]; new Random(123).NextBytes(data);
            using var ctx = store.OpenPinnedBatchContext(recovered.Record, true);
            var write = await ChunkStreamWriter.WriteChunkPinnedAsync(LinuxNativeFs.Instance, ctx.Root, ctx.FilesDir!.Handle,
                file.PartFileName, 0, data.Length, data.Length, data.Length, recovered.Record.ChunkSizeBytes,
                Convert.ToHexString(SHA256.HashData(data)), new MemoryStream(data), null, default);
            if (!write.Ok) throw new InvalidOperationException(write.ErrorMessage);
            file.CommittedBytes = data.Length;
            store.PersistCommittedChunkState(ctx, recovered.Record, file, 0, SHA256.HashData(data));
        }
    }
    using var commit = new AtomicCommitService(store, catalog, manager,
        DispatchProxyHelper.CreateProviderManager((_, _) => { }), DispatchProxyHelper.CreateDirectoryService(),
        NullLogger<AtomicCommitService>.Instance);
    var result = await commit.FinaliseAsync(recovered!, config);
    if (!result.Ok) throw new InvalidOperationException(result.Error);
    if (!(await commit.FinaliseAsync(recovered!, config)).Ok) throw new InvalidOperationException("Replay failed");
}
var expected = new byte[1024 * 1024]; new Random(123).NextBytes(expected);
var published = Path.Combine(rootPath, receipt?.FolderName ?? recovered!.Record.TargetFolderName);
foreach (var file in Directory.GetFiles(published))
    if (!SHA256.HashData(await File.ReadAllBytesAsync(file)).SequenceEqual(SHA256.HashData(expected))) throw new InvalidOperationException("Data loss");
Console.WriteLine($"RECOVERED_OK {rootPath}: owner receipt, replay, exact content");
