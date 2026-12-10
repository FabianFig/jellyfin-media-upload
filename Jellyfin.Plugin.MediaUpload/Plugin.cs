using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.MediaUpload.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

[assembly: InternalsVisibleTo("Jellyfin.Plugin.MediaUpload.Tests")]

namespace Jellyfin.Plugin.MediaUpload;

/// <summary>
/// Media Upload plugin entrypoint for Jellyfin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// The unique plugin identifier.
    /// </summary>
    public static readonly Guid PluginGuid = Guid.Parse("c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042");

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="xmlSerializer">Jellyfin XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the active plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Media Upload";

    /// <inheritdoc />
    public override Guid Id => PluginGuid;

    /// <inheritdoc />
    public override string Description => "Upload a movie and accompanying subtitle files directly into approved movie libraries.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        var ns = GetType().Namespace ?? "Jellyfin.Plugin.MediaUpload";

        return
        [
            new PluginPageInfo
            {
                Name = "MediaUpload",
                DisplayName = "Media Upload",
                MenuSection = "server",
                MenuIcon = "upload",
                EnableInMainMenu = true,
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Web.uploadPage.html", ns)
            },
            new PluginPageInfo
            {
                Name = "MediaUpload/upload.js",
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Web.uploadPage.js", ns)
            },
            new PluginPageInfo
            {
                Name = "MediaUploadSettings",
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", ns)
            },
            new PluginPageInfo
            {
                Name = "MediaUpload/config.js",
                EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.js", ns)
            }
        ];
    }
}
