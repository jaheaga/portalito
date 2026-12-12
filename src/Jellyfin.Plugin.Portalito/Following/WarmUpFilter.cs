using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Gives playback a head start (<see cref="PlaybackWarmUp"/>, setting <c>WarmUpOnOpen</c>):
/// <list type="bullet">
/// <item>a Portalito movie's or episode's page opened: that title;</item>
/// <item>a mirrored series' page opened: the episode the user is on (their first one not watched);</item>
/// <item>an episode's playback info: the episode after it, so "next episode" starts as quickly -- and, for someone
/// whose Wholphin plays titles as their own playlist (<c>DirectHlsUsers</c>), its keyframes are indexed
/// (<see cref="KeyframeIndexes"/>) so it plays that way, even with <c>WarmUpOnOpen</c> off. A page opening never
/// indexes keyframes: that reads the whole file from the portal, and most pages opened aren't played.</item>
/// </list>
/// Only for items the caller can see, and only queuing background work: the request itself goes on untouched and
/// unhurried (the library lookups run in the background too), whatever happens here.
/// </summary>
public sealed class WarmUpFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly PlaybackWarmUp _warmUp;
    private readonly ILogger<WarmUpFilter> _logger;

    private readonly KeyframeIndexes? _keyframes;

    private readonly Cache.VodCacheStore? _vodCache;
    private readonly IPortalitoServicesProvider? _services;
    private readonly Channels.SubtitleFileCache? _subtitles;

    public WarmUpFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, PlaybackWarmUp warmUp, ILogger<WarmUpFilter> logger, KeyframeIndexes? keyframes = null, Cache.VodCacheStore? vodCache = null, IPortalitoServicesProvider? services = null, Channels.SubtitleFileCache? subtitles = null)
    {
        _vodCache = vodCache;
        _services = services;
        _subtitles = subtitles;
        _keyframes = keyframes;
        _library = library;
        _users = users;
        _paths = paths;
        _warmUp = warmUp;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        try
        {
            // Only what the request itself holds is read here; the library lookups run in the background.
            var action = context.ActionDescriptor as ControllerActionDescriptor;
            var isPage = FollowPlaybackFilter.IsItemPage(action);
            if ((isPage || FollowPlaybackFilter.IsPlaybackInfo(action))
                && Plugin.Instance?.Configuration is { } config
                && (config.WarmUpOnOpen || (!isPage && !string.IsNullOrWhiteSpace(config.DirectHlsUsers)))
                && context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId && !itemId.Equals(Guid.Empty)
                && FollowPlaybackFilter.Caller(context, _users) is { } user)
            {
                var wholphin = DirectHlsFilter.IsWholphin(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value);
                _ = Task.Run(() => Trigger(config, user, itemId, isPage, wholphin));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Warm-up: skipped ({Reason})", ex.Message);
        }

        await next().ConfigureAwait(false);
    }

    private void Trigger(Configuration.PluginConfiguration config, User user, Guid itemId, bool isPage, bool wholphin)
    {
        try
        {
            // Only titles this person can open: a warm-up costs a portal play call.
            if (_library.GetItemById(itemId) is not { } item || !item.IsVisible(user, false))
            {
                return;
            }

            if (!isPage)
            {
                // The episode starting resolves itself; warm the one after it.
                if (item is Episode episode && FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, episode.Path)
                    && !episode.SeriesId.Equals(Guid.Empty))
                {
                    var after = FollowSyncTask.EpisodeAfter(
                        _library.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { episode.SeriesId } }).OfType<Episode>(),
                        episode,
                        e => (e.ParentIndexNumber ?? 0, e.IndexNumber ?? 0));
                    Warm(config, after, user, wholphin, indexKeyframes: true);
                }
                else if (!item.ChannelId.Equals(Guid.Empty) && !item.ParentId.Equals(Guid.Empty) && item.IndexNumber is { } number)
                {
                    // A channel episode: the next one of its season folder, as the channel listed it.
                    var after = _library.GetItemList(new InternalItemsQuery(user) { ParentId = item.ParentId })
                        .Where(i => i.IndexNumber > number)
                        .OrderBy(i => i.IndexNumber)
                        .FirstOrDefault();
                    Warm(config, after, user, wholphin, indexKeyframes: true);
                }

                return;
            }

            if (item is Series series)
            {
                if (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, series.Path))
                {
                    Warm(config, _library.GetItemList(new InternalItemsQuery(user)
                    {
                        IncludeItemTypes = new[] { BaseItemKind.Episode },
                        AncestorIds = new[] { series.Id },
                        IsPlayed = false,
                        OrderBy = new[] { (ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending) },
                        Limit = 1,
                    }).FirstOrDefault(), user, wholphin);
                }

                return;
            }

            Warm(config, item, user, wholphin);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Warm-up: skipped {Item} ({Reason})", itemId, ex.Message);
        }
    }

    /// <summary>How long the next episode's index waits for the file to be saved to disk before it is built from the CDN.</summary>
    internal static readonly TimeSpan SaveAheadWait = TimeSpan.FromSeconds(60);

    // One try at saving a title ahead per this long: a start asks for its page several times, and a title that
    // doesn't fit or can't be fetched isn't asked for at each of them.
    private static readonly TimeSpan SaveAheadEvery = TimeSpan.FromMinutes(10);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> SavedAhead = new(StringComparer.Ordinal);

    private static bool TrySaveAhead(string contentId)
    {
        var now = DateTime.UtcNow;
        if (SavedAhead.Count > 500)
        {
            foreach (var old in SavedAhead.Where(pair => now - pair.Value >= SaveAheadEvery).ToList())
            {
                SavedAhead.TryRemove(old);
            }
        }

        return SavedAhead.TryGetValue(contentId, out var at)
            ? now - at >= SaveAheadEvery && SavedAhead.TryUpdate(contentId, now, at)
            : SavedAhead.TryAdd(contentId, now);
    }

    private void Warm(Configuration.PluginConfiguration config, BaseItem? item, User user, bool wholphin, bool indexKeyframes = false)
    {
        if (item is not null
            && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path)
            && PlaybackWarmUp.PortalIds(item, FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path)) is { } ids)
        {
            if (config.WarmUpOnOpen)
            {
                _warmUp.Queue(ids.ContentId, ids.SeriesId);
            }

            // The next episode's keyframes too, while this one plays, for someone whose Wholphin plays titles as their own
            // playlist (DirectHlsFilter), so it plays that way when it comes. Not on a page opening: indexing reads the whole
            // file from the portal, and most pages opened aren't played (the title being played starts its own).
            var mirrored = FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path);
            if (indexKeyframes && _keyframes is not null && wholphin && StreamSubtitlesFilter.Includes(config.DirectHlsUsers, user.Username)
                && (mirrored || Configuration.PlaybackSourceModeExtensions.PlaybackSourceMode(config) == Configuration.PlaybackSourceMode.PortalOnly))
            {
                if (_vodCache is { Enabled: true } busy && busy.Saving.Contains(ids.ContentId))
                {
                    // Being saved right now (this start's first request asked): the index follows it, below.
                }
                else if (_vodCache is { Enabled: true } cache && _services is not null && _keyframes.Get(ids.ContentId) is null
                    && TrySaveAhead(ids.ContentId))
                {
                    // With the video cache on, the next episode is fetched once: saved to disk first (it is the
                    // cache's most pressing title anyway), then indexed from there. Indexed from the CDN as before
                    // when it couldn't be saved.
                    var keyframes = _keyframes;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // A fast file is on disk in seconds and is indexed from there. One that takes longer is
                            // indexed from the CDN meanwhile, as before: the index has to be there when it starts.
                            var save = Cache.VodCacheTask.SaveAsync(cache, _services.Get(), _subtitles, new Cache.WantedVod(ids.ContentId, ids.SeriesId, Cache.VodCachePlan.After), CancellationToken.None);
                            _ = save.ContinueWith(
                                done => _logger.LogDebug("Warm-up: couldn't save {Content} ahead ({Reason})", ids.ContentId, done.Exception?.GetBaseException().Message),
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted,
                                TaskScheduler.Default);
                            await Task.WhenAny(save, Task.Delay(SaveAheadWait)).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            _logger.LogDebug("Warm-up: couldn't save {Content} ahead ({Reason})", ids.ContentId, ex.Message);
                        }

                        keyframes.Ensure(ids.ContentId, ids.SeriesId);
                    });
                }
                else
                {
                    _keyframes.Ensure(ids.ContentId, ids.SeriesId);
                }
            }
        }
    }
}
