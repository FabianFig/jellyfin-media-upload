using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MediaUpload.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaUpload.Services;

/// <summary>
/// Scheduled task that runs on server startup and periodically to clean up abandoned Media Upload staging folders.
/// </summary>
public sealed class StagingCleanupTask : IScheduledTask
{
    private readonly UploadSessionStore _sessionStore;
    private readonly ILogger<StagingCleanupTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StagingCleanupTask"/> class.
    /// </summary>
    /// <param name="sessionStore">Persistent session store.</param>
    /// <param name="logger">Logger.</param>
    public StagingCleanupTask(UploadSessionStore sessionStore, ILogger<StagingCleanupTask> logger)
    {
        _sessionStore = sessionStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Clean Abandoned Upload Staging";

    /// <inheritdoc />
    public string Key => "Jellyfin.Plugin.MediaUpload.Cleanup";

    /// <inheritdoc />
    public string Description => "Recovers incomplete upload sessions and removes expired staging files owned by Media Upload.";

    /// <inheritdoc />
    public string Category => "Media Upload";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        _sessionStore.EnsureRecoveredFromDisk(config);
        var removed = _sessionStore.SweepAbandonedSessions(config);
        if (removed > 0)
        {
            _logger.LogInformation("[MediaUpload] Staging cleanup removed {Count} expired upload directory(s).", removed);
        }

        progress.Report(100);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.StartupTrigger
        };

        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(6).Ticks
        };
    }
}
