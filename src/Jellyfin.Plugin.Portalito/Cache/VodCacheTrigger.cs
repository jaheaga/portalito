using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Portalito.Cache;

/// <summary>
/// Runs <see cref="VodCacheTask"/> when somebody starts or stops a title, so the episode after the one just started is
/// fetched while it plays instead of at the next half hour.
/// </summary>
public sealed class VodCacheTrigger : IHostedService
{
    /// <summary>Starts and stops within this long of a queued run don't queue another.</summary>
    internal static readonly TimeSpan Debounce = TimeSpan.FromMinutes(1);

    private readonly ISessionManager _sessions;
    private readonly ITaskManager _tasks;
    private readonly VodCacheStore _store;
    private long _lastQueuedTicks;

    public VodCacheTrigger(ISessionManager sessions, ITaskManager tasks, VodCacheStore store)
    {
        _sessions = sessions;
        _tasks = tasks;
        _store = store;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnPlayback;
        _sessions.PlaybackStopped += OnPlayback;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlayback;
        _sessions.PlaybackStopped -= OnPlayback;
        return Task.CompletedTask;
    }

    private void OnPlayback(object? sender, PlaybackProgressEventArgs e)
    {
        if (_store.Enabled && Following.FollowTrigger.ShouldQueue(ref _lastQueuedTicks, DateTime.UtcNow.Ticks))
        {
            _tasks.QueueScheduledTask<VodCacheTask>();
        }
    }
}
