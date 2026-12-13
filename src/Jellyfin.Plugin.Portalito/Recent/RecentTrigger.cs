using Jellyfin.Plugin.Portalito.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Applies the home-screen library settings as soon as they're saved, instead of at the next 04:00 sync: a library
/// switched off is removed right away (<see cref="LibraryCleaner"/>), and when one was switched on or changed the sync is
/// queued to fill it (a few minutes per library). Saves that don't touch the libraries do nothing.
/// It also keeps live channels out of "Continue watching" and in "Recently added": a channel of an "En vivo" library
/// has no length, so Jellyfin saves where it was stopped (a resume point) and counts it as played, which hides it from
/// the home row; both are cleared when its playback stops. And when someone finishes a movie or an episode, the "Para ti"
/// libraries are refreshed (<see cref="ForYouSyncTask"/>, at most every <see cref="ForYouEvery"/>) -- and the same when
/// someone marks a title watched or unwatched, or a favorite.
/// </summary>
public sealed class RecentTrigger : IHostedService
{
    private readonly ITaskManager _tasks;
    private readonly LibraryCleaner _cleaner;
    private readonly IApplicationPaths _paths;
    private readonly ISessionManager _sessions;
    private readonly IUserDataManager _userData;
    private readonly ILogger<RecentTrigger> _logger;
    private readonly object _sync = new();
    private HashSet<string> _last = new(StringComparer.Ordinal);

    public RecentTrigger(ITaskManager tasks, LibraryCleaner cleaner, IApplicationPaths paths, ISessionManager sessions, IUserDataManager userData, ILogger<RecentTrigger> logger)
    {
        _tasks = tasks;
        _cleaner = cleaner;
        _paths = paths;
        _sessions = sessions;
        _userData = userData;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            _last = Signature(plugin.Configuration, _paths.DataPath, _cleaner.ForYouUsers());
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        _sessions.PlaybackStopped += OnPlaybackStopped;
        _userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        _sessions.PlaybackStopped -= OnPlaybackStopped;
        _userData.UserDataSaved -= OnUserDataSaved;
        lock (_sync)
        {
            _forYouLater?.Dispose();
            _forYouLater = null;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// What the settings ask the libraries to be: one entry per library the user wants, with whether it can be built and
    /// everything that decides its contents (folder, catalog, row). An entry that disappeared is a library to remove (or
    /// one that can't be built any more, which the cleaner leaves alone); a new one, a library to fill.
    /// </summary>
    internal static HashSet<string> Signature(PluginConfiguration config, string dataPath, IReadOnlyList<ForYouUser>? users = null)
        => RecentLibraries.Plan(config, dataPath, users)
            .Where(p => p.Wanted)
            .Select(p => string.Join('\u001f', p.Active ? "on" : "waiting", p.Key, p.Name, p.Root, p.Catalog, string.Join(';', (p.Rows ?? (p.Row is { } one ? new[] { one } : Array.Empty<Metadata.FeaturedRow>())).Select(r => r.Source + "|" + string.Join(',', r.Params.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)))),
                // The event channels' library holds what its name parts pick: other parts, other contents.
                p.LiveFolder == RecentLibraries.IptvEventsCategory ? string.Join(';', RecentLibraries.ParseIptvEventChannels(config.IptvEventChannels)) : string.Empty))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>What a change of settings calls for: removing libraries, filling some, both or neither.</summary>
    internal static (bool Remove, bool Fill) Changes(IReadOnlySet<string> before, IReadOnlySet<string> after)
        => (before.Any(s => !after.Contains(s)), after.Any(s => !before.Contains(s)));

    /// <summary>The "Para ti" refresh runs at most this often, however many titles people finish.</summary>
    internal static readonly TimeSpan ForYouEvery = TimeSpan.FromMinutes(30);

    private DateTime _forYouQueued = DateTime.MinValue;

    // A finish inside the window isn't dropped: one more refresh runs when the window ends.
    private Timer? _forYouLater;

    /// <summary>Whether a finished title should refresh the "Para ti" libraries now: a movie or episode played to the end, and the last refresh long enough ago.</summary>
    internal static bool ShouldRefreshForYou(bool playedToEnd, bool isLive, DateTime lastQueued, DateTime now)
        => playedToEnd && !isLive && now - lastQueued >= ForYouEvery;

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (Plugin.Instance?.Configuration is not { } config || e.Item is not { } item)
        {
            return;
        }

        var isLive = Following.FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path);
        if (config.LibrariesEnabled && e.PlayedToCompletion && !isLive && item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode)
        {
            ForYouSyncTask.Request(e.Users.Select(u => u.Id));
            RequestForYou();
        }

        if (!isLive)
        {
            return;
        }

        foreach (var user in e.Users)
        {
            try
            {
                if (_userData.GetUserData(user, item) is { } data && (data.PlaybackPositionTicks != 0 || data.Played))
                {
                    data.PlaybackPositionTicks = 0;
                    data.Played = false;
                    _userData.SaveUserData(user, item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Couldn't clear the play state of the live channel {Channel}", item.Name);
            }
        }
    }

    /// <summary>Whether saved watch data should refresh "Para ti": a title marked watched or unwatched, or a favorite, by hand.</summary>
    internal static bool RefreshesForYou(UserDataSaveReason reason, bool isTitle)
        => isTitle && reason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserRating;

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (Plugin.Instance?.Configuration is not { LibrariesEnabled: true } config || e.Item is not { } item)
        {
            return;
        }

        var isTitle = item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode or MediaBrowser.Controller.Entities.TV.Series;
        if (RefreshesForYou(e.SaveReason, isTitle) && !Following.FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path))
        {
            ForYouSyncTask.Request(new[] { e.UserId });
            RequestForYou();
        }
    }

    /// <summary>Queues the "Para ti" refresh now, or -- inside <see cref="ForYouEvery"/> of the last one -- once that window ends.</summary>
    private void RequestForYou()
    {
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (ShouldRefreshForYou(true, false, _forYouQueued, now))
            {
                _forYouQueued = now;
                ForYouSyncTask.Queue(_tasks);
            }
            else if (_forYouLater is null)
            {
                var wait = _forYouQueued + ForYouEvery - now;
                _forYouLater = new Timer(_ => QueueForYouLater(), null, wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void QueueForYouLater()
    {
        lock (_sync)
        {
            _forYouLater?.Dispose();
            _forYouLater = null;
            _forYouQueued = DateTime.UtcNow;
        }

        ForYouSyncTask.Queue(_tasks);
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        if (e is not PluginConfiguration config)
        {
            return;
        }

        var now = Signature(config, _paths.DataPath, _cleaner.ForYouUsers());
        (bool Remove, bool Fill) changes;
        lock (_sync)
        {
            changes = Changes(_last, now);
            _last = now;
        }

        if (changes.Remove)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // The latest saved settings, not the ones of this save: two quick saves (off, then on again)
                    // must not remove a library the second one wants.
                    await _cleaner.RemoveTurnedOffAsync(Plugin.Instance?.Configuration ?? config).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Couldn't remove the libraries switched off; the next sync tries again");
                }
            });
        }

        if (changes.Fill)
        {
            _tasks.QueueScheduledTask<RecentSyncTask>();
        }
    }
}
