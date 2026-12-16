using System.Collections.Concurrent;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Channels;

/// <summary>
/// Saves a portal series' seasons and episodes before a client asks for them by series.
///
/// A channel series only gets its season folders and episodes saved when someone lists them -- when its seasons or a
/// season is opened. Playing a series from its poster (jellyfin-web and the apps built on it) skips that: it asks
/// <c>/Shows/NextUp?SeriesId=</c> and <c>/Shows/{id}/Episodes</c>, which only read what's saved, so a series nobody had
/// opened came back with no episodes and the player failed with "no source", while opening the season first and
/// playing episode 1 worked (production, 2026-12-15). Even right after the seasons call they stay empty for a few
/// seconds.
///
/// Two things were missing. Nothing had listed the seasons, so no episode was saved; and a channel episode Jellyfin
/// has just saved isn't linked to its series (<c>SeriesId</c>, <c>SeriesPresentationUniqueKey</c>, which those calls
/// search by), nor given its season number when the listing has none (the episode list keeps an episode only under the
/// season whose number it carries), until the metadata refresh it queues for it runs, seconds later.
///
/// So on those two calls, for a portal series, each season with no saved episodes is listed through the channel (what
/// opening it does, as the calling user, so it shares their listing cache), and its seasons and episodes are linked to
/// the series. A series filled successfully isn't looked at again for <see cref="Recheck"/>, so the cost is paid by
/// the first request only; a request arriving during a fill waits for it. The wait is capped at <see cref="MaxWait"/>;
/// past it the request goes on with whatever is saved by then. (IPTV series are plain folders to Jellyfin, which the
/// <c>/Shows</c> calls don't accept, so they aren't concerned.)
/// </summary>
public sealed class SeriesEpisodesFilter : IAsyncActionFilter
{
    internal static readonly TimeSpan Recheck = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(500);

    // A season count that stays at zero this long is taken as a series with nothing to save, not one still saving.
    private static readonly TimeSpan EmptyAfter = TimeSpan.FromSeconds(2);

    // Static: MVC makes a new filter for every request (Filters.Add<T>), and these must outlive one.
    private static readonly SingleFlight Flights = new();
    private static readonly ConcurrentDictionary<Guid, DateTime> Filled = new();

    private readonly ILibraryManager _library;
    private readonly IChannelManager _channels;
    private readonly IUserManager _users;
    private readonly ILogger<SeriesEpisodesFilter> _logger;

    public SeriesEpisodesFilter(ILibraryManager library, IChannelManager channels, IUserManager users, ILogger<SeriesEpisodesFilter> logger)
    {
        _library = library;
        _channels = channels;
        _users = users;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
        try
        {
            if (SeriesArgument(context.ActionDescriptor as ControllerActionDescriptor) is { } argument
                && context.ActionArguments.TryGetValue(argument, out var raw) && raw is Guid seriesId && !seriesId.Equals(Guid.Empty)
                && !RecentlyFilled(seriesId, DateTime.UtcNow)
                && _library.GetItemById(seriesId) is Series series
                && IsChannelSeries(series, FeaturedSortFilter.ChannelId(_library)))
            {
                var user = Following.FollowPlaybackFilter.Caller(context, _users);
                wait.CancelAfter(MaxWait);
                await Flights.RunAsync(seriesId.ToString("N"), () => FillAsync(series, user), wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogInformation("Series episodes: still saving after {Seconds} s; answering with what's saved", MaxWait.TotalSeconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Series episodes: couldn't save the series' episodes first; answering with what's saved");
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>The argument naming the series on <c>/Shows/{seriesId}/Episodes</c> and <c>/Shows/NextUp?SeriesId=</c>.</summary>
    internal static string? SeriesArgument(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetEpisodes" or "GetNextUp" } ? "seriesId" : null;

    /// <summary>Whether <paramref name="item"/> is a portal series of this channel.</summary>
    internal static bool IsChannelSeries(BaseItem? item, Guid channelId)
        => item is Series
           && item.ChannelId.Equals(channelId)
           && VodItemId.TryParse(item.ExternalId, out var id)
           && id.Kind == VodItemKind.Show;

    /// <summary>Whether the series was filled successfully within <see cref="Recheck"/>.</summary>
    internal static bool RecentlyFilled(Guid seriesId, DateTime now)
        => Filled.TryGetValue(seriesId, out var at) && now - at < Recheck;

    /// <summary>Records a successful fill, so the series isn't looked at again for <see cref="Recheck"/>.</summary>
    internal static void MarkFilled(Guid seriesId, DateTime now)
    {
        Filled[seriesId] = now;
        if (Filled.Count > 5000)
        {
            foreach (var old in Filled.Where(p => now - p.Value >= Recheck).Select(p => p.Key).ToList())
            {
                Filled.TryRemove(old, out _);
            }
        }
    }

    private async Task<bool> FillAsync(Series series, User? user)
    {
        // Not the request's token: another request may be waiting on the same fill, and a fill cut short is redone anyway.
        var seriesKey = series.GetPresentationUniqueKey();
        var seasons = (await ListAsync(series, user).ConfigureAwait(false)).OfType<Season>().ToList();
        int listed = 0;
        foreach (var season in seasons)
        {
            if (CountChildren(season) == 0)
            {
                await ListAsync(season, user).ConfigureAwait(false);
                listed++;
            }
        }

        // A season the series listing has just created gets a metadata refresh from Jellyfin at once, and that refresh
        // lists the season too: one listing then answers from the cache the other just wrote, while the other is still
        // saving the episodes (local test, 2026-12-15: a listing said 0, and 138 episodes were saved over the next half
        // second; a 15-season series had 55 of its 192 episodes when the listings returned). So the episodes are counted
        // until the count holds still.
        if (listed > 0)
        {
            await SettleAsync(seasons).ConfigureAwait(false);
        }

        int linked = 0;
        foreach (var season in seasons)
        {
            // The shared instance, not a query's copy: Jellyfin's refresh changes that one, and saving a stale copy
            // over its work would undo it.
            var changed = new List<BaseItem>();
            var current = _library.GetItemById(season.Id) as Season ?? season;
            if (Link(current, series, seriesKey, null))
            {
                changed.Add(current);
            }

            foreach (var id in _library.GetItemIds(new InternalItemsQuery { ParentId = season.Id }))
            {
                if (_library.GetItemById(id) is Episode episode && Link(episode, series, seriesKey, current))
                {
                    changed.Add(episode);
                }
            }

            if (changed.Count > 0)
            {
                await _library.UpdateItemsAsync(changed, season, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
                linked += changed.Count;
            }
        }

        if (listed > 0 || linked > 0)
        {
            _logger.LogInformation(
                "Series episodes: listed {Listed} of {Seasons} seasons of \"{Series}\" and linked {Linked} items to it before answering",
                listed,
                seasons.Count,
                series.Name,
                linked);
        }

        MarkFilled(series.Id, DateTime.UtcNow);
        return true;
    }

    private int CountChildren(Folder folder) => _library.GetItemIds(new InternalItemsQuery { ParentId = folder.Id }).Count;

    /// <summary>
    /// Waits, up to <see cref="SettleWait"/>, until the seasons' episode count holds still over one poll -- at a count
    /// above zero, or at zero for <see cref="EmptyAfter"/> (a series the portal lists no episodes for).
    /// </summary>
    private async Task SettleAsync(IReadOnlyList<Season> seasons)
    {
        var started = DateTime.UtcNow;
        var count = seasons.Sum(CountChildren);
        while (DateTime.UtcNow - started < SettleWait)
        {
            await Task.Delay(SettlePoll).ConfigureAwait(false);
            var now = seasons.Sum(CountChildren);
            if (now == count && (now > 0 || DateTime.UtcNow - started >= EmptyAfter))
            {
                return;
            }

            count = now;
        }
    }

    /// <summary>
    /// Links a season or episode the channel just saved to its series (and an episode to its season), which the
    /// series-wide queries search by -- what Jellyfin's queued refresh does seconds later, plus the episode's season
    /// number when the listing left it out. Returns whether the item changed.
    /// </summary>
    internal static bool Link(BaseItem item, Series series, string seriesKey, Season? season)
    {
        if (!NeedsLink(item, series.Id, seriesKey, season?.Id, season?.IndexNumber))
        {
            return false;
        }

        switch (item)
        {
            case Episode episode:
                episode.SeriesId = series.Id;
                episode.SeriesName = series.Name;
                episode.SeriesPresentationUniqueKey = seriesKey;
                if (season is not null)
                {
                    episode.SeasonId = season.Id;
                    episode.SeasonName = season.Name;
                    if (episode.ParentIndexNumber is null && season.IndexNumber is { } number)
                    {
                        // The series' episode list keeps only episodes whose season number matches their season's.
                        episode.ParentIndexNumber = number;
                    }
                }

                break;
            case Season s:
                s.SeriesId = series.Id;
                s.SeriesName = series.Name;
                s.SeriesPresentationUniqueKey = seriesKey;
                break;
        }

        return true;
    }

    /// <summary>
    /// Whether a season or episode isn't linked to its series yet -- and an episode to its season, including the
    /// season number the channel may have left out.
    /// </summary>
    internal static bool NeedsLink(BaseItem item, Guid seriesId, string seriesKey, Guid? seasonId, int? seasonNumber = null) => item switch
    {
        Episode e => !e.SeriesId.Equals(seriesId)
                     || !string.Equals(e.SeriesPresentationUniqueKey, seriesKey, StringComparison.Ordinal)
                     || (seasonId is { } id && !e.SeasonId.Equals(id))
                     || (e.ParentIndexNumber is null && seasonNumber is not null),
        Season s => !s.SeriesId.Equals(seriesId)
                    || !string.Equals(s.SeriesPresentationUniqueKey, seriesKey, StringComparison.Ordinal),
        _ => false,
    };

    private async Task<IReadOnlyList<BaseItem>> ListAsync(Folder folder, User? user)
    {
        var result = await _channels.GetChannelItemsInternal(
            new InternalItemsQuery(user) { ChannelIds = new[] { folder.ChannelId }, ParentId = folder.Id, EnableTotalRecordCount = false },
            new Progress<double>(),
            CancellationToken.None).ConfigureAwait(false);
        return result.Items;
    }
}
