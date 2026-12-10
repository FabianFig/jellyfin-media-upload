# Catalogue metadata

Jellyfin 12.4.0's `PackageInfo` model supports `name`, `description`, `overview`, `owner`, `category`, `guid`, `versions` and `imageUrl`. Version entries include `version`, `changelog`, `targetAbi`, `sourceUrl`, `checksum` and `timestamp`. Jellyfin's installation manager supplies `repositoryName` and `repositoryUrl` from the registered repository.

The manifest uses the existing GUID `c4f8a2d1-9e3b-4c6f-a712-8b3d5e91f042`, owner `Fabian Figueroa` and category `General`. The checksum is the MD5 of the exact release ZIP, as required by Jellyfin. SHA-256 is supplied separately for download verification. Artwork is linked through the supported `imageUrl` field.

Catalogue information is read from the registered repository. Adding the repository lets Jellyfin match an existing installation by GUID and version; replacing the installed DLL is not required. Reload the catalogue after adding it. The installed plugin card and detail view expose different fields. Jellyfin may refresh its local `meta.json` and cache the artwork; the DLL does not need replacing. This was verified with a manually installed 1.1.0.0 copy, without restarting the test server.

References: [PackageInfo](https://github.com/jellyfin/jellyfin/blob/master/MediaBrowser.Model/Updates/PackageInfo.cs), [VersionInfo](https://github.com/jellyfin/jellyfin/blob/master/MediaBrowser.Model/Updates/VersionInfo.cs), [InstallationManager](https://github.com/jellyfin/jellyfin/blob/master/Emby.Server.Implementations/Updates/InstallationManager.cs). Field names were also checked against the 12.4.0 assemblies. Published catalogue installation and presentation were checked in disposable 12.4.0 servers. The web detail page reads the developer from `PackageInfo.owner` and the repository from the version matching the installed plugin. Open details through Jellyfin's Plugins page so its normal name and GUID parameters are included.

![Media Upload installed from the public catalogue](../assets/catalogue-installed.png)
