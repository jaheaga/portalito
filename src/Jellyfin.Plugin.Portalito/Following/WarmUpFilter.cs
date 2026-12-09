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
/// <item>an episode's playback info: the episode after it, so "next episode" starts as quickly.</item>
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

    public WarmUpFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, PlaybackWarmUp warmUp, ILogger<WarmUpFilter> logger, KeyframeIndexes? keyframes = null)
    {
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
                && Plugin.Instance?.Configuration is { WarmUpOnOpen: true } config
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
                    Warm(config, after, user, wholphin);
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

    private void Warm(Configuration.PluginConfiguration config, BaseItem? item, User user, bool wholphin)
    {
        if (item is not null
            && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path)
            && PlaybackWarmUp.PortalIds(item, FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path)) is { } ids)
        {
            _warmUp.Queue(ids.ContentId, ids.SeriesId);

            // Its keyframes too, for someone whose Wholphin plays titles as their own playlist (DirectHlsFilter): only from
            // Wholphin, and for what that filter would serve (a channel title only with the portal as the source).
            var mirrored = FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path);
            if (_keyframes is not null && wholphin && StreamSubtitlesFilter.Includes(config.DirectHlsUsers, user.Username)
                && (mirrored || Configuration.PlaybackSourceModeExtensions.PlaybackSourceMode(config) == Configuration.PlaybackSourceMode.PortalOnly))
            {
                _keyframes.Ensure(ids.ContentId, ids.SeriesId);
            }
        }
    }
}
