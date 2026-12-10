using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.MediaUpload.Configuration;
using Jellyfin.Plugin.MediaUpload.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Resolves Jellyfin virtual folders against the plugin's explicit destination allowlist and issues opaque destination identifiers.
/// </summary>
public sealed class LibraryCatalogService
{
    private readonly ILibraryManager _libraryManager;
    private readonly FilesystemTopologyService _topology;
    private readonly object _configSync = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryCatalogService"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    /// <param name="topology">Filesystem topology inspector.</param>
    public LibraryCatalogService(ILibraryManager libraryManager, FilesystemTopologyService topology)
    {
        _libraryManager = libraryManager;
        _topology = topology;
    }

    /// <summary>
    /// Computes an opaque deterministic destination identifier for a library location without exposing paths.
    /// </summary>
    /// <param name="libraryItemId">Jellyfin virtual folder item id.</param>
    /// <param name="normalizedLocationPath">Normalized location path.</param>
    /// <returns>Opaque identifier string.</returns>
    public static string ComputeDestinationId(string libraryItemId, string normalizedLocationPath)
    {
        var input = $"{libraryItemId}\n{normalizedLocationPath}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return "dst_" + Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    /// <summary>
    /// Returns explicitly enabled movie upload destinations for the upload UI (without exposing raw server paths).
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="persistChanges">Optional callback to persist initial allowlist seeding.</param>
    /// <returns>List of enabled movie destinations with live writability and free space.</returns>
    public IReadOnlyList<ResolvedUploadDestination> GetUploadDestinations(
        PluginConfiguration configuration,
        Action<PluginConfiguration>? persistChanges = null)
    {
        var snapshot = SyncAndGetAllowlist(configuration, persistChanges);
        return snapshot
            .Where(x => x.IsMovieLibrary && x.Enabled)
            .ToList();
    }

    /// <summary>
    /// Returns all discovered Jellyfin movie library locations (enabled and disabled) so persisted staging is inventoried independently of the active allowlist.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>All discovered movie library locations.</returns>
    public IReadOnlyList<ResolvedUploadDestination> GetAllMovieLocations(PluginConfiguration configuration)
    {
        var snapshot = SyncAndGetAllowlist(configuration, null);
        return snapshot.Where(x => x.IsMovieLibrary).ToList();
    }

    /// <summary>
    /// Returns all discovered Jellyfin library locations for the admin settings view.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="persistChanges">Optional callback to persist initial allowlist seeding.</param>
    /// <returns>All discovered library locations and their allowlist states.</returns>
    public IReadOnlyList<ResolvedUploadDestination> GetAdminLocations(
        PluginConfiguration configuration,
        Action<PluginConfiguration>? persistChanges = null)
    {
        return SyncAndGetAllowlist(configuration, persistChanges);
    }

    /// <summary>
    /// Resolves an opaque <paramref name="destinationId"/> strictly from explicitly enabled, writable movie library destinations.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="destinationId">Client-supplied opaque destination ID.</param>
    /// <param name="resolved">Resolved destination if valid.</param>
    /// <param name="error">Sanitized error explanation if rejected.</param>
    /// <returns><c>true</c> if authorized, configured, present in Jellyfin, and writable.</returns>
    public bool TryResolveWritableDestination(
        PluginConfiguration configuration,
        string? destinationId,
        out ResolvedUploadDestination? resolved,
        out string error)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(destinationId))
        {
            error = "Destination library is required.";
            return false;
        }

        var all = SyncAndGetAllowlist(configuration, PersistViaPluginInstance);
        var candidate = all.FirstOrDefault(d => string.Equals(d.DestinationId, destinationId, StringComparison.Ordinal));
        if (candidate is null)
        {
            error = "Selected upload destination is unknown or no longer configured in Jellyfin.";
            return false;
        }

        if (!candidate.IsMovieLibrary)
        {
            error = "Only movie libraries are supported for upload.";
            return false;
        }

        if (!candidate.Enabled)
        {
            error = "Selected library destination is disabled in Media Upload settings.";
            return false;
        }

        if (!candidate.IsWritable)
        {
            error = candidate.UnwritableReason ?? "Selected library destination is read-only or unavailable.";
            return false;
        }

        resolved = candidate;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Updates the explicit destination allowlist from the admin settings page.
    /// </summary>
    /// <param name="configuration">Plugin configuration to mutate.</param>
    /// <param name="enabledDestinationIds">Opaque destination IDs to enable.</param>
    /// <param name="persistChanges">Callback to save updated configuration.</param>
    public void UpdateAllowedDestinations(
        PluginConfiguration configuration,
        IEnumerable<string> enabledDestinationIds,
        Action<PluginConfiguration>? persistChanges = null)
    {
        var enabledSet = new HashSet<string>(enabledDestinationIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        lock (_configSync)
        {
            var discovered = DiscoverCurrentLibraries();
            configuration.AllowlistInitialized = true;
            configuration.AllowedDestinations = discovered
                .Select(d => new AllowedDestinationConfig
                {
                    DestinationId = d.DestinationId,
                    LibraryItemId = d.LibraryItemId,
                    LibraryName = d.LibraryName,
                    LocationPath = d.LocationPath,
                    Enabled = d.IsMovieLibrary && enabledSet.Contains(d.DestinationId)
                })
                .ToList();

            (persistChanges ?? PersistViaPluginInstance)(configuration);
        }
    }

    /// <summary>
    /// Atomically validates and persists both plugin runtime settings and the explicit destination allowlist.
    /// </summary>
    /// <param name="configuration">Plugin configuration instance.</param>
    /// <param name="request">Settings update payload.</param>
    /// <param name="error">Validation error if rejected.</param>
    /// <param name="persistChanges">Persistence callback.</param>
    /// <returns><c>true</c> if valid and persisted; otherwise <c>false</c> with no state mutated.</returns>
    public bool TryUpdateSettingsAtomically(
        PluginConfiguration configuration,
        AdminSettingsUpdateRequest request,
        out string error,
        Action<PluginConfiguration>? persistChanges = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(request);

        if (request.ChunkSizeMiB < 4 || request.ChunkSizeMiB > 64)
        {
            error = "Chunk size must be between 4 MiB and 64 MiB.";
            return false;
        }

        if (request.MaxUploadSizeGiB < 0 || request.MaxUploadSizeGiB > 4096)
        {
            error = "Maximum upload size must be between 0 and 4096 GiB.";
            return false;
        }

        if (request.MinimumFreeSpaceReserveGiB < 0 || request.MinimumFreeSpaceReserveGiB > 10000)
        {
            error = "Minimum free disk reserve must be non-negative.";
            return false;
        }

        if (request.SessionTtlHours < 1 || request.SessionTtlHours > 720)
        {
            error = "Abandoned session TTL must be between 1 and 720 hours.";
            return false;
        }

        if (request.MaxConcurrentSessions < 1 || request.MaxConcurrentSessions > 16)
        {
            error = "Maximum concurrent sessions must be between 1 and 16.";
            return false;
        }

        var videoExts = PathSecurityGuard.ParseExtensions(request.AllowedVideoExtensions);
        var subExts = PathSecurityGuard.ParseExtensions(request.AllowedSubtitleExtensions);
        if (videoExts.Count == 0 || videoExts.Count > 64)
        {
            error = "At least one valid video file extension is required.";
            return false;
        }

        if (subExts.Count == 0 || subExts.Count > 64)
        {
            error = "At least one valid subtitle file extension is required.";
            return false;
        }

        var enabledIds = (request.EnabledDestinationIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        lock (_configSync)
        {
            var discovered = DiscoverCurrentLibraries();
            var discoveredMap = discovered.ToDictionary(d => d.DestinationId, StringComparer.Ordinal);

            foreach (var requestedId in enabledIds)
            {
                if (!discoveredMap.TryGetValue(requestedId, out var dest))
                {
                    error = "One or more selected destinations no longer exist in Jellyfin.";
                    return false;
                }

                if (!dest.IsMovieLibrary)
                {
                    error = $"Library '{dest.LibraryName}' is not a movie library and cannot be enabled.";
                    return false;
                }

                if (!dest.Probe.IsWritable)
                {
                    error = $"Location in '{dest.LibraryName}' is not writable ({dest.Probe.Reason ?? "read-only"}) and cannot be enabled.";
                    return false;
                }
            }

            var candidate = new PluginConfiguration();
            candidate.ChunkSizeMiB = request.ChunkSizeMiB;
            candidate.MaxUploadSizeGiB = request.MaxUploadSizeGiB;
            candidate.MinimumFreeSpaceReserveGiB = request.MinimumFreeSpaceReserveGiB;
            candidate.SessionTtlHours = request.SessionTtlHours;
            candidate.MaxConcurrentSessions = request.MaxConcurrentSessions;
            candidate.DefaultNormalizeVideoFilename = request.DefaultNormalizeVideoFilename;
            candidate.TriggerTargetedRefresh = request.TriggerTargetedRefresh;
            candidate.AllowedVideoExtensions = string.Join(',', videoExts.Order(StringComparer.OrdinalIgnoreCase));
            candidate.AllowedSubtitleExtensions = string.Join(',', subExts.Order(StringComparer.OrdinalIgnoreCase));
            candidate.AllowlistInitialized = true;
            candidate.AllowedDestinations = discovered
                .Select(d => new AllowedDestinationConfig
                {
                    DestinationId = d.DestinationId,
                    LibraryItemId = d.LibraryItemId,
                    LibraryName = d.LibraryName,
                    LocationPath = d.LocationPath,
                    Enabled = d.IsMovieLibrary && d.Probe.IsWritable && enabledIds.Contains(d.DestinationId)
                })
                .ToList();

            try
            {
                (persistChanges ?? PersistViaPluginInstance)(candidate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = "Settings could not be persisted; no changes were accepted.";
                return false;
            }

            CopySettings(candidate, configuration);
            error = string.Empty;
            return true;
        }
    }

    private static void CopySettings(PluginConfiguration source, PluginConfiguration destination)
    {
        destination.ChunkSizeMiB = source.ChunkSizeMiB;
        destination.MaxUploadSizeGiB = source.MaxUploadSizeGiB;
        destination.MinimumFreeSpaceReserveGiB = source.MinimumFreeSpaceReserveGiB;
        destination.SessionTtlHours = source.SessionTtlHours;
        destination.MaxConcurrentSessions = source.MaxConcurrentSessions;
        destination.DefaultNormalizeVideoFilename = source.DefaultNormalizeVideoFilename;
        destination.TriggerTargetedRefresh = source.TriggerTargetedRefresh;
        destination.AllowedVideoExtensions = source.AllowedVideoExtensions;
        destination.AllowedSubtitleExtensions = source.AllowedSubtitleExtensions;
        destination.AllowlistInitialized = source.AllowlistInitialized;
        destination.AllowedDestinations = source.AllowedDestinations;
    }

    private IReadOnlyList<ResolvedUploadDestination> SyncAndGetAllowlist(
        PluginConfiguration configuration,
        Action<PluginConfiguration>? persistChanges)
    {
        lock (_configSync)
        {
            var discovered = DiscoverCurrentLibraries();
            if (!configuration.AllowlistInitialized && discovered.Count > 0)
            {
                // Require explicit administrator destination opt-in on initial setup; leave all locations disabled until reviewed.
                configuration.AllowedDestinations = discovered
                    .Select(d => new AllowedDestinationConfig
                    {
                        DestinationId = d.DestinationId,
                        LibraryItemId = d.LibraryItemId,
                        LibraryName = d.LibraryName,
                        LocationPath = d.LocationPath,
                        Enabled = false
                    })
                    .ToList();
                configuration.AllowlistInitialized = true;
                (persistChanges ?? PersistViaPluginInstance)(configuration);
            }

            var configuredMap = configuration.AllowedDestinations
                .Where(c => !string.IsNullOrWhiteSpace(c.DestinationId))
                .GroupBy(c => c.DestinationId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var enabledCountByLib = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in discovered)
            {
                if (!item.IsMovieLibrary)
                {
                    continue;
                }

                if (configuredMap.TryGetValue(item.DestinationId, out var cfgEntry) && cfgEntry.Enabled)
                {
                    enabledCountByLib[item.LibraryItemId] = enabledCountByLib.GetValueOrDefault(item.LibraryItemId) + 1;
                }
            }

            var enabledIdxByLib = new Dictionary<string, int>(StringComparer.Ordinal);
            var results = new List<ResolvedUploadDestination>(discovered.Count);

            foreach (var item in discovered)
            {
                var hasConfig = configuredMap.TryGetValue(item.DestinationId, out var cfgEntry);
                var isEnabled = item.IsMovieLibrary && hasConfig && cfgEntry!.Enabled;

                var displayLabel = item.LibraryName;
                if (isEnabled && enabledCountByLib.GetValueOrDefault(item.LibraryItemId) > 1)
                {
                    var idx = enabledIdxByLib.GetValueOrDefault(item.LibraryItemId) + 1;
                    enabledIdxByLib[item.LibraryItemId] = idx;
                    displayLabel = $"{item.LibraryName} (Location {idx})";
                }

                results.Add(new ResolvedUploadDestination(
                    DestinationId: item.DestinationId,
                    LibraryItemId: item.LibraryItemId,
                    LibraryName: item.LibraryName,
                    DisplayName: displayLabel,
                    LocationPath: item.LocationPath,
                    IsMovieLibrary: item.IsMovieLibrary,
                    Enabled: isEnabled,
                    IsWritable: item.Probe.IsWritable,
                    UnwritableReason: item.Probe.Reason,
                    FilesystemKey: item.Probe.FilesystemKey,
                    DeviceMajor: item.Probe.DeviceMajor,
                    DeviceMinor: item.Probe.DeviceMinor,
                    RootInode: item.Probe.RootInode,
                    AvailableBytes: item.Probe.AvailableBytes));
            }

            return results;
        }
    }

    private List<DiscoveredLibraryLocation> DiscoverCurrentLibraries()
    {
        var list = new List<DiscoveredLibraryLocation>();
        var virtualFolders = _libraryManager.GetVirtualFolders();

        foreach (var vf in virtualFolders)
        {
            if (string.IsNullOrWhiteSpace(vf.ItemId) || vf.Locations is null)
            {
                continue;
            }

            var isMovie = vf.CollectionType == CollectionTypeOptions.movies;
            var libraryName = string.IsNullOrWhiteSpace(vf.Name) ? "Library" : vf.Name.Trim();

            foreach (var rawPath in vf.Locations)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                string normalized;
                try
                {
                    normalized = PathSecurityGuard.NormalizeDirectoryRoot(rawPath);
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                var destId = ComputeDestinationId(vf.ItemId, normalized);
                var probe = _topology.InspectPath(normalized);

                list.Add(new DiscoveredLibraryLocation(
                    destId,
                    vf.ItemId,
                    libraryName,
                    normalized,
                    isMovie,
                    probe));
            }
        }

        return list;
    }

    private static void PersistViaPluginInstance(PluginConfiguration configuration)
    {
        Plugin.Instance?.UpdateConfiguration(configuration);
    }

    private sealed record DiscoveredLibraryLocation(
        string DestinationId,
        string LibraryItemId,
        string LibraryName,
        string LocationPath,
        bool IsMovieLibrary,
        FilesystemTopologyService.FilesystemProbeResult Probe);

    /// <summary>
    /// Resolved upload destination metadata.
    /// </summary>
    /// <param name="DestinationId">Opaque server-generated destination identifier.</param>
    /// <param name="LibraryItemId">Jellyfin library item ID.</param>
    /// <param name="LibraryName">Jellyfin library name.</param>
    /// <param name="DisplayName">Human-friendly display label (differentiates multiple enabled locations without exposing raw paths).</param>
    /// <param name="LocationPath">Absolute server path (never sent to unprivileged/upload UI).</param>
    /// <param name="IsMovieLibrary">True when collection type is movies.</param>
    /// <param name="Enabled">True when explicitly enabled in plugin allowlist.</param>
    /// <param name="IsWritable">True when directory exists, is not read-only mount, and probe write passes.</param>
    /// <param name="UnwritableReason">Sanitized explanation when unwritable.</param>
    /// <param name="FilesystemKey">Shared underlying block device / filesystem identifier.</param>
    /// <param name="DeviceMajor">Block device major number.</param>
    /// <param name="DeviceMinor">Block device minor number.</param>
    /// <param name="RootInode">Root directory inode.</param>
    /// <param name="AvailableBytes">Available free bytes on underlying filesystem.</param>
    public sealed record ResolvedUploadDestination(
        string DestinationId,
        string LibraryItemId,
        string LibraryName,
        string DisplayName,
        string LocationPath,
        bool IsMovieLibrary,
        bool Enabled,
        bool IsWritable,
        string? UnwritableReason,
        string FilesystemKey,
        uint DeviceMajor,
        uint DeviceMinor,
        ulong RootInode,
        long AvailableBytes);
}
