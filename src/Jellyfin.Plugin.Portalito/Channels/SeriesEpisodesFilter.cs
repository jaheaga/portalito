using System.Collections.Concurrent;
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
/// So on those two calls, for a portal or IPTV series, each season with no saved episodes is listed through the
/// channel (what opening it does), and its seasons and episodes are linked to the series, with the values that refresh
/// sets. A series is looked at once per <see cref="Recheck"/>, so the cost is paid by the first request only. The wait
/// is capped at <see cref="MaxWait"/>; past it the request goes on with whatever is saved by then.
/// </summary>
public sealed class SeriesEpisodesFilter : IAsyncActionFilter
{
    internal static readonly TimeSpan Recheck = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettlePoll = TimeSpan.FromMilliseconds(500);

    private readonly ILibraryManager _library;
    private readonly IChannelManager _channels;
    private readonly ILogger<SeriesEpisodesFilter> _logger;
    // Static: MVC makes a new filter for every request (Filters.Add<T>), and these must outlive one.
    private static readonly SingleFlight Flights = new();
    private static readonly ConcurrentDictionary<Guid, DateTime> Checked = new();

    public SeriesEpisodesFilter(ILibraryManager library, IChannelManager channels, ILogger<SeriesEpisodesFilter> logger)
    {
        _library = library;
        _channels = channels;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        try
        {
            if (SeriesArgument(context.ActionDescriptor as ControllerActionDescriptor) is { } argument
                && context.ActionArguments.TryGetValue(argument, out var raw) && raw is Guid seriesId && !seriesId.Equals(Guid.Empty)
                && !RecentlyChecked(seriesId, DateTime.UtcNow)
                && _library.GetItemById(seriesId) is Folder series
                && IsChannelSeries(series, FeaturedSortFilter.ChannelId(_library)))
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
                wait.CancelAfter(MaxWait);
                await Flights.RunAsync(seriesId.ToString("N"), () => FillAsync(series), wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogInformation("Series episodes: still saving after {Seconds} s; answering with what's saved", MaxWait.TotalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Series episodes: couldn't save the series' episodes first; answering with what's saved");
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>The argument naming the series on <c>/Shows/{seriesId}/Episodes</c> and <c>/Shows/NextUp?SeriesId=</c>.</summary>
    internal static string? SeriesArgument(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetEpisodes" or "GetNextUp" } ? "seriesId" : null;

    /// <summary>Whether <paramref name="item"/> is a portal or IPTV series folder of this channel.</summary>
    internal static bool IsChannelSeries(BaseItem? item, Guid channelId)
        => item is Folder
           && item.ChannelId.Equals(channelId)
           && VodItemId.TryParse(item.ExternalId, out var id)
           && id.Kind is VodItemKind.Show or VodItemKind.XtreamShow;

    /// <summary>Whether the series was looked at within <see cref="Recheck"/>; if not, marks it as looked at now.</summary>
    internal static bool RecentlyChecked(Guid seriesId, DateTime now)
    {
        if (Checked.TryGetValue(seriesId, out var at) && now - at < Recheck)
        {
            return true;
        }

        Checked[seriesId] = now;
        if (Checked.Count > 5000)
        {
            foreach (var old in Checked.Where(p => now - p.Value >= Recheck).Select(p => p.Key).ToList())
            {
                Checked.TryRemove(old, out _);
            }
        }

        return false;
    }

    private async Task<bool> FillAsync(Folder series)
    {
        // Not the request's token: another request may be waiting on the same fill, and a fill cut short is redone anyway.
        var seriesKey = series.GetPresentationUniqueKey();
        var seasons = (await ListAsync(series).ConfigureAwait(false)).OfType<Season>().ToList();
        int listed = 0;
        foreach (var season in seasons)
        {
            if (_library.GetItemList(new InternalItemsQuery { ParentId = season.Id, Limit = 1 }).Count == 0)
            {
                await ListAsync(season).ConfigureAwait(false);
                listed++;
            }
        }

        // A season the series listing has just created gets a metadata refresh from Jellyfin at once, and that refresh
        // lists the season too: one listing then answers from the cache the other just wrote, while the other is still
        // saving the episodes (local test, 2026-12-15: a listing said 0, and 138 episodes were saved over the next half
        // second; a 15-season series had 55 of its 192 episodes when the listings returned). So the episodes are counted
        // until the count holds still.
        var episodes = listed > 0 ? await SettledEpisodesAsync(seasons).ConfigureAwait(false) : ChildrenOf(seasons);

        int linked = 0;
        foreach (var season in seasons)
        {
            linked += await LinkAsync(season, series, seriesKey, null).ConfigureAwait(false);
        }

        foreach (var episode in episodes)
        {
            linked += await LinkAsync(episode, series, seriesKey, seasons.Find(s => s.Id.Equals(episode.ParentId))).ConfigureAwait(false);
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

        return true;
    }

    private List<Episode> ChildrenOf(IReadOnlyList<Season> seasons)
        => seasons.SelectMany(s => _library.GetItemList(new InternalItemsQuery { ParentId = s.Id })).OfType<Episode>().ToList();

    /// <summary>The seasons' saved episodes once their count holds still over one poll, waiting up to <see cref="SettleWait"/>.</summary>
    private async Task<List<Episode>> SettledEpisodesAsync(IReadOnlyList<Season> seasons)
    {
        var episodes = ChildrenOf(seasons);
        var until = DateTime.UtcNow + SettleWait;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(SettlePoll).ConfigureAwait(false);
            var now = ChildrenOf(seasons);
            if (now.Count > 0 && now.Count == episodes.Count)
            {
                return now;
            }

            episodes = now;
        }

        return episodes;
    }

    /// <summary>
    /// Links a season or episode the channel just saved to its series, which the series-wide queries search by. Jellyfin
    /// does it in the metadata refresh it queues for each new channel item, seconds later; the same values are set here.
    /// Returns 1 when the item was changed, else 0.
    /// </summary>
    private static async Task<int> LinkAsync(BaseItem item, Folder series, string seriesKey, Season? season)
    {
        if (!NeedsLink(item, series.Id, seriesKey, season?.Id, season?.IndexNumber))
        {
            return 0;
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

        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        return 1;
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

    private async Task<IReadOnlyList<BaseItem>> ListAsync(Folder folder)
    {
        var result = await _channels.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = new[] { folder.ChannelId }, ParentId = folder.Id, EnableTotalRecordCount = false },
            new Progress<double>(),
            CancellationToken.None).ConfigureAwait(false);
        return result.Items;
    }
}
