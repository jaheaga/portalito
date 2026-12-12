using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// The passes behind <see cref="WatchShare"/>, which shares a watched mark the moment it is saved.
/// <list type="bullet">
/// <item><b>The first pass</b> (no <see cref="DonePath"/> yet): every movie and episode each person has watched is
/// marked watched, with the same date, on its copies that aren't. Long -- each title watched is looked up -- and run
/// once, on the first start with the setting.</item>
/// <item><b>After it, only the change</b> (daily): the copies that arrived since the last pass -- a title added to
/// another library, a local file -- get the mark their other copies have; and the saves that couldn't be shared are
/// tried again. An arrival is an item the last pass didn't know (its ids are kept in <see cref="KnownPath"/>), not one
/// with a recent date: the plugin dates a library copy by its premiere or air date. Seconds.</item>
/// </list>
/// Once, on a server whose first pass an earlier version made (no <see cref="ChannelPath"/> yet): what each person
/// watched on the channel's own items is marked on the library copies -- that version couldn't tell their copies.
/// A mark saved while the server was going down is shared on the next start (<see cref="WatchShare.PendingPath"/>).
/// A copy that is watched already, or that someone touched since, keeps what it has. Deleting the done file starts
/// over with a first pass.
/// </summary>
public sealed class WatchShareTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly WatchShare _share;
    private readonly CopyIndex _copies;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<WatchShareTask> _logger;

    public WatchShareTask(ILibraryManager library, IUserManager users, WatchShare share, CopyIndex copies, IApplicationPaths paths, ILogger<WatchShareTask> logger)
    {
        _library = library;
        _users = users;
        _share = share;
        _copies = copies;
        _paths = paths;
        _logger = logger;
    }

    public string Name => "Unificar vistos Portalito";

    public string Key => "PortalitoWatchShare";

    public string Description => "Marca como visto, en todas las copias de un título, lo que cada persona ya vio en una: todo la primera vez, después solo lo nuevo.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(5, 0, 0).Ticks },
    };

    /// <summary>The file that says the first pass ran (<see cref="WatchShare.StartAsync"/>), holding when the last pass ended.</summary>
    internal static string DonePath(string dataPath) => Path.Combine(dataPath, "portalito", "watch-share.done");

    /// <summary>The movies and episodes the last pass knew, one id a line.</summary>
    internal static string KnownPath(string dataPath) => Path.Combine(dataPath, "portalito", "watch-share.known");

    /// <summary>The file that says what was watched on the channel's own items has been carried to the library copies.</summary>
    internal static string ChannelPath(string dataPath) => Path.Combine(dataPath, "portalito", "watch-share.channel");

    /// <summary>The ids in <paramref name="text"/> (one a line; anything else is skipped).</summary>
    internal static HashSet<Guid> ParseKnown(string? text)
        => (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Guid.TryParse(line, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();

    /// <summary>The items that arrived: in <paramref name="now"/> and not in <paramref name="known"/>.</summary>
    internal static IReadOnlyList<Guid> Arrived(IEnumerable<Guid> now, IReadOnlySet<Guid> known)
        => now.Where(id => !known.Contains(id)).ToList();

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { ShareWatchState: true } config)
        {
            return Task.CompletedTask;
        }

        // A first pass also when there is no list of known items (a server whose first pass an earlier version made:
        // what arrived since can only be told by going over everything once more).
        var first = !File.Exists(DonePath(_paths.DataPath)) || !File.Exists(KnownPath(_paths.DataPath));
        var users = FollowLibrary.AllUsers(_users);
        bool IsTitle(BaseItem item) => item.ChannelId == Guid.Empty && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path);
        var titles = new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode }, Recursive = true };
        var now = _library.GetItemIds(titles);
        var failedIds = new HashSet<Guid>();
        var marked = 0;
        var pulled = 0;
        var arrivedCount = 0;

        if (first)
        {
            // Everything each person watched.
            for (var i = 0; i < users.Count; i++)
            {
                var user = users[i];
                var watched = _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                    IsPlayed = true,
                    Recursive = true,
                });
                var mine = 0;
                for (var n = 0; n < watched.Count; n++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        // The channel's own items too, as the source: a play there before the setting existed.
                        if (!FollowPlaybackFilter.IsLive(config, _paths.DataPath, watched[n].Path))
                        {
                            mine += _share.Share(user, watched[n], unmark: false, cancellationToken, onlyUnwatched: true);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One title that can't be read or saved doesn't end the pass for everyone after it.
                        failedIds.Add(watched[n].Id);
                        _logger.LogDebug(ex, "Watched marks: couldn't mark the copies of {Item}", watched[n].Path ?? watched[n].Name);
                    }

                    progress.Report(100.0 * (i + ((n + 1.0) / watched.Count)) / users.Count);
                }

                if (mine > 0)
                {
                    _logger.LogInformation("Watched marks: {User} had {Count} copies of watched titles not marked; marked now", user.Username, mine);
                }

                marked += mine;
            }
        }
        else
        {
            // The copies that arrived since the last pass: each gets the mark its other copies have, for each person.
            var arrived = Arrived(now, ParseKnown(SafeRead(KnownPath(_paths.DataPath))));
            for (var n = 0; n < arrived.Count; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (_library.GetItemById(arrived[n]) is not { } item || !IsTitle(item))
                    {
                        continue;
                    }

                    if (!Identified(item))
                    {
                        failedIds.Add(arrived[n]); // its ids aren't read yet (just added): looked at again next time
                        continue;
                    }

                    if (_copies.Of(item) is { Count: > 0 } copies)
                    {
                        arrivedCount++;
                        foreach (var user in users)
                        {
                            pulled += _share.Pull(user, item, copies, cancellationToken) ? 1 : 0;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedIds.Add(arrived[n]); // not known yet: looked at again next time
                    _logger.LogDebug(ex, "Watched marks: couldn't bring the marks of the copies of {Item} to it", arrived[n]);
                }

                progress.Report(100.0 * (n + 1.0) / arrived.Count);
            }
        }

        // What was watched on the channel's own items, onto library copies that don't have it: the movies on every
        // pass (a copy can arrive long after the play, and the pass over arrivals only reads library copies; an
        // episode's reach the libraries through "Siguiendo"), the episodes once after a first pass an earlier version
        // made (the first pass reads the channel's items too).
        var channelFailed = 0;
        var episodesToo = !File.Exists(ChannelPath(_paths.DataPath));
        if (!first)
        {
            var fromChannel = 0;
            foreach (var user in users)
            {
                var watched = _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = episodesToo ? new[] { BaseItemKind.Movie, BaseItemKind.Episode } : new[] { BaseItemKind.Movie },
                    SourceTypes = new[] { SourceType.Channel },
                    IsPlayed = true,
                    Recursive = true,
                });
                foreach (var item in watched)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (!FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path))
                        {
                            fromChannel += _share.Share(user, item, unmark: false, cancellationToken, onlyUnwatched: true);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        channelFailed++;
                        _logger.LogDebug(ex, "Watched marks: couldn't mark the copies of {Item}", item.Name);
                    }
                }
            }

            if (fromChannel > 0 || channelFailed > 0)
            {
                _logger.LogInformation("Watched marks: {Count} library copies marked for titles watched in the channel ({Failed} titles skipped on an error)", fromChannel, channelFailed);
            }
        }

        var retried = first ? 0 : _share.RetryPending();
        progress.Report(100);
        _logger.LogInformation(
            first
                ? "Watched marks, first pass: {Marked} copies marked for {Users} users ({Failed} titles skipped on an error)"
                : "Watched marks since the last pass: {Pulled} marks given to {Arrived} copies that arrived; {Retried} saves tried again ({Failed} titles to look at again)",
            first ? new object[] { marked, users.Count, failedIds.Count } : new object[] { pulled, arrivedCount, retried, failedIds.Count });
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DonePath(_paths.DataPath))!);
            File.WriteAllLines(KnownPath(_paths.DataPath), now.Where(id => !failedIds.Contains(id)).Select(id => id.ToString("N", CultureInfo.InvariantCulture)));
            File.WriteAllText(DonePath(_paths.DataPath), DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            if (channelFailed == 0)
            {
                File.WriteAllText(ChannelPath(_paths.DataPath), string.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Watched marks: couldn't note the pass ({Reason})", ex.Message);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether a title's copies can be told yet: it has its portal id, or a movie its TMDB id, or an episode a show
    /// with its portal or TMDB id. One just added has none until its metadata is read.
    /// </summary>
    internal static bool Identified(BaseItem item)
    {
        static bool Has(BaseItem i, string provider) => i.GetProviderId(provider) is { Length: > 0 };
        var tmdb = MetadataProvider.Tmdb.ToString();
        return Has(item, FollowFiles.ProviderKey)
               || (item is MediaBrowser.Controller.Entities.TV.Episode episode
                   ? episode.Series is { } series && (Has(series, FollowFiles.ProviderKey) || Has(series, tmdb))
                   : Has(item, tmdb));
    }

    private static string? SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
