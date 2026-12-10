using Jellyfin.Plugin.MediaUpload.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.MediaUpload;

/// <summary>
/// Registers plugin singleton services with Jellyfin's dependency injection container.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ILinuxFs>(LinuxNativeFs.Instance);
        serviceCollection.AddSingleton<FilesystemTopologyService>();
        serviceCollection.AddSingleton<LibraryCatalogService>();
        serviceCollection.AddSingleton<UploadSessionStore>();
        serviceCollection.AddSingleton<AtomicCommitService>();
    }
}
