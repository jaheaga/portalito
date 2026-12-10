using System.Threading.Channels;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Makes "watched" one thing per title: a movie or episode marked watched (or unwatched) on one copy is marked on the
/// others for that person. A portal title is a copy in every home-screen library that holds it ("Comedia", "En
/// familia", "Netflix"...) and may also be in a local library, and Jellyfin keeps watch data per copy -- so a movie seen
/// in "Comedia" kept being offered, unwatched, in "En familia" (measured 2026-12-10). The copies of a movie are the ones
/// with its portal id or its TMDB id; of an episode, the ones with its portal id, and the episode with the same season
/// and number in every copy of its show (the show's portal id, or its TMDB id: <see cref="CopyIndex"/>). Only the
/// watched mark, its date and the play count are shared: a resume point stays where it was made (shared, "Continue
/// watching" would list every copy), and is cleared on a copy that becomes watched. The channel's own items are not
/// touched (<see cref="FollowSyncTask"/> carries those onto the library copies). Off with <c>ShareWatchState</c>.
/// </summary>
public sealed class WatchShare : IHostedService
{
    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly CopyIndex _copies;
    private readonly MediaBrowser.Common.Configuration.IApplicationPaths _paths;
    private readonly MediaBrowser.Model.Tasks.ITaskManager _tasks;
    private readonly ILogger<WatchShare> _logger;
    private readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>();

    // The saves not shared yet, by person and title (a later save of the same title replaces an earlier one): kept on
    // disk across a restart (<see cref="PendingPath"/>) so none is lost, and retried by the daily pass if sharing failed.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid User, Guid Item), Pending> _pending = new();
    // Set on the thread that is saving a copy: Jellyfin raises the saved event inside the save, on that thread.
    [ThreadStatic]
    private static bool _sharing;

    /// <summary>A save to share: who, which title, why, the mark as it was saved, and when.</summary>
    internal sealed record Pending(Guid User, Guid Item, UserDataSaveReason Reason, bool Played, DateTime? LastPlayedDate, int PlayCount, DateTime At, int Attempts = 0)
    {
        public UserItemData Saved => new() { Key = string.Empty, Played = Played, LastPlayedDate = LastPlayedDate, PlayCount = PlayCount };
    }

    /// <summary>Where the saves not shared yet are kept while the server is down.</summary>
    internal static string PendingPath(string dataPath) => Path.Combine(dataPath, "portalito", "watch-share.pending.json");

    private CancellationTokenSource? _stopping;
    private Task? _worker;

    public WatchShare(
        ILibraryManager library,
        IUserDataManager userData,
        IUserManager users,
        CopyIndex copies,
        MediaBrowser.Common.Configuration.IApplicationPaths paths,
        MediaBrowser.Model.Tasks.ITaskManager tasks,
        ILogger<WatchShare> logger)
    {
        _paths = paths;
        _tasks = tasks;
        _library = library;
        _userData = userData;
        _users = users;
        _copies = copies;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();
        var token = _stopping.Token;
        _worker = Task.Run(() => WorkAsync(token), CancellationToken.None);
        _userData.UserDataSaved += OnUserDataSaved;

        // What was left to share when the server stopped, in the order it was saved (dropped with the setting off).
        foreach (var left in LoadPending())
        {
            if (Plugin.Instance?.Configuration is { ShareWatchState: true })
            {
                _pending[(left.User, left.Item)] = left;
                _queue.Writer.TryWrite(left);
            }
        }

        // The first start with the setting, or the setting turned on: the pass over everything, once the server is up.
        FirstPass(TimeSpan.FromMinutes(3), token);
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
        => FirstPass(TimeSpan.FromSeconds(30), _stopping?.Token ?? CancellationToken.None);

    private void FirstPass(TimeSpan wait, CancellationToken token)
    {
        if (Plugin.Instance?.Configuration is not { ShareWatchState: true } || File.Exists(WatchShareTask.DonePath(_paths.DataPath)))
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(wait, token).ConfigureAwait(false);
                    _tasks.QueueScheduledTask<WatchShareTask>();
                }
                catch (OperationCanceledException)
                {
                }
            },
            CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;

        // The worker stops first, so what is kept is what is really left.
        _stopping?.Cancel();
        if (_worker is { } worker)
        {
            await Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)).ConfigureAwait(false);
        }

        SavePending();
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }
    }

    /// <summary>
    /// Whether a save is one to share: a mark made by hand or through the API, the end of a play, or an import (the
    /// plugin's own tasks carry a play from the channel onto a library copy that way). Not the progress reports of a
    /// play under way (every few seconds), nor a save this class made (told apart by the thread, not the reason).
    /// </summary>
    internal static bool Shares(UserDataSaveReason reason)
        => reason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData or UserDataSaveReason.PlaybackFinished or UserDataSaveReason.Import;

    /// <summary>
    /// Whether a save may take the watched mark off the copies: only "mark as unwatched". An update of other watch
    /// data (a resume point, a favourite) on a copy that isn't watched says nothing about the title, and neither does
    /// a play that stops early.
    /// </summary>
    internal static bool ByHand(UserDataSaveReason reason) => reason is UserDataSaveReason.TogglePlayed;

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        // Runs inside the save: only queued here (marking a 200-episode show saves 200 times in a row).
        // Not a live channel ("En vivo"): it is a movie to Jellyfin, and stopping it saves it as watched.
        if (!_sharing && Shares(e.SaveReason) && e.Item is Movie or Episode && Plugin.Instance?.Configuration is { ShareWatchState: true } config
            && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, e.Item.Path))
        {
            // What was saved, as it was: by the time it is shared, a later save may have changed the title again (marked
            // on one copy and unmarked on another a moment later), and the saves are shared in the order they were made.
            Enqueue(new Pending(e.UserId, e.Item.Id, e.SaveReason, e.UserData.Played, e.UserData.LastPlayedDate, e.UserData.PlayCount, DateTime.UtcNow));
        }
    }

    private async Task WorkAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var next in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // A later decision on the same title is waiting (marked, then unmarked): this one is out of date. A
                // later save of anything else (a favourite) doesn't make a mark out of date.
                if (_pending.TryGetValue((next.User, next.Item), out var latest) && latest != next && Decided(latest.Reason) && latest.At >= next.At)
                {
                    continue;
                }

                if (Plugin.Instance?.Configuration is not { ShareWatchState: true })
                {
                    _pending.TryRemove(new KeyValuePair<(Guid, Guid), Pending>((next.User, next.Item), next));
                    continue;
                }

                try
                {
                    if (_users.GetUserById(next.User) is { } user && _library.GetItemById(next.Item) is { } item)
                    {
                        // A save shared late (retried, or left from before a restart) doesn't override copies touched since.
                        var fresh = DateTime.UtcNow - next.At < TimeSpan.FromMinutes(5);
                        Share(user, item, ByHand(next.Reason), cancellationToken, saved: next.Saved, decided: fresh && Decided(next.Reason));
                    }

                    // Done (or gone: a user or title that no longer exists) -- unless a later save of it is waiting.
                    _pending.TryRemove(new KeyValuePair<(Guid, Guid), Pending>((next.User, next.Item), next));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var again = next with { Attempts = next.Attempts + 1 };
                    if (again.Attempts >= MaxAttempts)
                    {
                        _pending.TryRemove(new KeyValuePair<(Guid, Guid), Pending>((next.User, next.Item), next));
                        _logger.LogWarning(ex, "Couldn't share the watched mark of {Item} with its copies after {Attempts} tries; giving up on it", next.Item, again.Attempts);
                    }
                    else
                    {
                        _pending.TryUpdate((next.User, next.Item), again, next);
                        _logger.LogWarning(ex, "Couldn't share the watched mark of {Item} with its copies; trying again with the daily pass", next.Item);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>How many times a save is tried before it is given up on.</summary>
    internal const int MaxAttempts = 5;

    private void Enqueue(Pending save)
    {
        _pending[(save.User, save.Item)] = save;
        _queue.Writer.TryWrite(save);
    }

    /// <summary>Queues again what couldn't be shared (the daily pass); how many.</summary>
    public int RetryPending()
    {
        var left = _pending.Values.Where(p => DateTime.UtcNow - p.At > TimeSpan.FromMinutes(5)).OrderBy(p => p.At).ToList();
        foreach (var save in left)
        {
            _queue.Writer.TryWrite(save);
        }

        return left.Count;
    }

    private void SavePending()
    {
        var path = PendingPath(_paths.DataPath);
        try
        {
            var left = _pending.Values.OrderBy(p => p.At).ToList();
            if (left.Count == 0)
            {
                File.Delete(path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(left));
            _logger.LogInformation("Watched marks: {Count} not shared yet, kept for the next start", left.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Watched marks: couldn't keep the {Count} not shared yet ({Reason})", _pending.Count, ex.Message);
        }
    }

    private IReadOnlyList<Pending> LoadPending()
    {
        var path = PendingPath(_paths.DataPath);
        try
        {
            if (!File.Exists(path))
            {
                return Array.Empty<Pending>();
            }

            var left = System.Text.Json.JsonSerializer.Deserialize<List<Pending>>(File.ReadAllText(path)) ?? new List<Pending>();
            File.Delete(path);
            return left.OrderBy(p => p.At).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Watched marks: couldn't read what was left to share ({Reason})", ex.Message);
            return Array.Empty<Pending>();
        }
    }

    /// <summary>
    /// Whether a save is the person deciding about the title right now -- marking it, or finishing it -- so every copy
    /// follows it. Any other shared save (an update through the API, an import) is passed on only to copies nobody has
    /// touched since: not to one in the middle of a rewatch, nor one played later.
    /// </summary>
    internal static bool Decided(UserDataSaveReason reason)
        => reason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.PlaybackFinished;

    /// <summary>Whether a copy has something newer than the save being shared: a play in progress, or a later play.</summary>
    internal static bool Newer(UserItemData copy, UserItemData saved)
        => (!copy.Played && copy.PlaybackPositionTicks > 0)
           || (copy.LastPlayedDate is { } mine && saved.LastPlayedDate is { } theirs && mine > theirs);

    /// <summary>The watched mark of a save: what <see cref="Apply"/> reads, kept apart from the object Jellyfin goes on using.</summary>
    internal static UserItemData Snapshot(UserItemData data)
        => new() { Key = data.Key, Played = data.Played, LastPlayedDate = data.LastPlayedDate, PlayCount = data.PlayCount };

    /// <summary>
    /// Puts the watched mark of <paramref name="item"/> on its copies for <paramref name="user"/>; how many changed.
    /// <paramref name="unmark"/>: an unwatched source takes the mark off the copies too.
    /// <paramref name="onlyUnwatched"/>: a copy that is already watched keeps its own date (the pass over everything,
    /// which has no "just saved" copy to follow).
    /// <paramref name="saved"/>: the mark as it was saved, when it comes from a save; the title itself is brought back
    /// to it too if an earlier save's sharing changed it meanwhile (unless something newer happened on it: a play
    /// started since), so the last thing someone did is what every copy shows. Without it, the mark the title has now.
    /// <paramref name="decided"/>: see <see cref="Decided"/>.
    /// </summary>
    public int Share(
        Jellyfin.Database.Implementations.Entities.User user,
        BaseItem item,
        bool unmark,
        CancellationToken cancellationToken,
        bool onlyUnwatched = false,
        UserItemData? saved = null,
        bool decided = true)
    {
        if ((saved ?? _userData.GetUserData(user, item)) is not { } source)
        {
            return 0;
        }

        var changed = 0;
        var targets = saved is null ? _copies.Of(item) : _copies.Of(item).Append(item);
        foreach (var copy in targets)
        {
            if (_userData.GetUserData(user, copy) is not { } data
                || (onlyUnwatched && !Untouched(data, source))
                || ((!decided || ReferenceEquals(copy, item)) && Newer(data, source))
                || !Apply(source, data, unmark))
            {
                continue;
            }

            _sharing = true;
            try
            {
                _userData.SaveUserData(user, copy, data, UserDataSaveReason.Import, cancellationToken);
                changed++;
            }
            finally
            {
                _sharing = false;
            }
        }

        return changed;
    }

    /// <summary>
    /// Gives <paramref name="item"/> (a copy that arrived late: a title added to another library, a local file) the
    /// watched mark its other copies have for <paramref name="user"/>: the latest one watched; whether it changed. Left
    /// alone if it is watched already or someone touched it since (<see cref="Untouched"/>).
    /// </summary>
    public bool Pull(Jellyfin.Database.Implementations.Entities.User user, BaseItem item, IReadOnlyList<BaseItem> copies, CancellationToken cancellationToken)
    {
        var watched = copies
            .Select(c => _userData.GetUserData(user, c))
            .Where(d => d is { Played: true })
            .MaxBy(d => d!.LastPlayedDate ?? DateTime.MinValue);
        if (watched is null || _userData.GetUserData(user, item) is not { } data || !Untouched(data, watched) || !Apply(watched, data, unmark: false))
        {
            return false;
        }

        _sharing = true;
        try
        {
            _userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
            return true;
        }
        finally
        {
            _sharing = false;
        }
    }

    /// <summary>
    /// Whether the pass over everything may mark a copy: it isn't watched, nobody is in the middle of it (a rewatch
    /// under way leaves a copy unwatched with a resume point), and it wasn't played after the watched one.
    /// </summary>
    internal static bool Untouched(UserItemData copy, UserItemData watched)
        => !copy.Played && copy.PlaybackPositionTicks == 0
           && !(copy.LastPlayedDate is { } mine && (watched.LastPlayedDate is not { } theirs || mine > theirs));

    /// <summary>
    /// Brings a copy's watch data in line with the one just saved; whether anything changed. Watched: the mark, the
    /// date and the higher play count, and no resume point left. Unwatched by hand (<paramref name="unmark"/>): the
    /// mark off. A source that is neither (a play stopped early on a title not watched yet) changes nothing.
    /// </summary>
    internal static bool Apply(UserItemData source, UserItemData copy, bool unmark)
    {
        if (source.Played)
        {
            var count = Math.Max(copy.PlayCount, Math.Max(source.PlayCount, 1));
            var date = source.LastPlayedDate ?? copy.LastPlayedDate; // a mark saved without a date doesn't erase one
            if (copy.Played && copy.LastPlayedDate == date && copy.PlayCount == count && copy.PlaybackPositionTicks == 0)
            {
                return false;
            }

            copy.Played = true;
            copy.LastPlayedDate = date;
            copy.PlayCount = count;
            copy.PlaybackPositionTicks = 0;
            return true;
        }

        if (unmark && copy.Played)
        {
            copy.Played = false;
            return true;
        }

        return false;
    }
}
