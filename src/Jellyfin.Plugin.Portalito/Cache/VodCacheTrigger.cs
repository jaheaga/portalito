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
    private readonly CancellationTokenSource _stopping = new();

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
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (IsPortalTitle(e.Item))
        {
            Queue(ref _lastStartTicks);
        }
    }

    private void OnStop(object? sender, PlaybackStopEventArgs e)
    {
        if (IsPortalTitle(e.Item))
        {
            Queue(ref _lastStopTicks);
        }
    }

    /// <summary>Whether what was played is a portal movie or episode: a live channel or a local file changes nothing the cache keeps.</summary>
    private static bool IsPortalTitle(MediaBrowser.Controller.Entities.BaseItem? item)
    {
        try
        {
            return item is not null
                && (Following.PlaybackWarmUp.PortalIds(item, mirrored: true) ?? Following.PlaybackWarmUp.PortalIds(item, mirrored: false)) is not null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// How long after a start or stop the run is queued: reading what people are watching is seconds of database
    /// work, kept out of the moment a title is starting.
    /// </summary>
    internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(45);

    private async Task QueueLaterAsync()
    {
        try
        {
            await Task.Delay(Delay, _stopping.Token).ConfigureAwait(false);
            if (_store.Enabled)
            {
                _tasks.QueueScheduledTask<VodCacheTask>();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The server is stopping, or the task couldn't be queued: the half-hourly run covers it.
        }
    }

    private void Queue(ref long stamp)
    {
        if (_store.Enabled && Following.FollowTrigger.ShouldQueue(ref stamp, DateTime.UtcNow.Ticks))
        {
            _ = QueueLaterAsync();
        }
    }
}
