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
    private readonly ISessionManager _sessions;
    private readonly ITaskManager _tasks;
    private readonly VodCacheStore _store;
    // One stamp each (a minute, FollowTrigger.Debounce): the start that follows a stop by seconds -- the next episode
    // playing on its own -- must still queue a run, for the episode after it.
    private long _lastStartTicks;
    private long _lastStopTicks;

    public VodCacheTrigger(ISessionManager sessions, ITaskManager tasks, VodCacheStore store)
    {
        _sessions = sessions;
        _tasks = tasks;
        _store = store;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnStart;
        _sessions.PlaybackStopped += OnStop;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnStart;
        _sessions.PlaybackStopped -= OnStop;
        return Task.CompletedTask;
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e) => Queue(ref _lastStartTicks);

    private void OnStop(object? sender, PlaybackStopEventArgs e) => Queue(ref _lastStopTicks);

    private void Queue(ref long stamp)
    {
        if (_store.Enabled && Following.FollowTrigger.ShouldQueue(ref stamp, DateTime.UtcNow.Ticks))
        {
            _tasks.QueueScheduledTask<VodCacheTask>();
        }
    }
}
