using Jellyfin.Data.Enums;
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
/// Only queues background work; the request itself goes on untouched, whatever happens here.
/// </summary>
public sealed class WarmUpFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly PlaybackWarmUp _warmUp;
    private readonly ILogger<WarmUpFilter> _logger;

    public WarmUpFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, PlaybackWarmUp warmUp, ILogger<WarmUpFilter> logger)
    {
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
            Trigger(context);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Warm-up: skipped ({Reason})", ex.Message);
        }

        await next().ConfigureAwait(false);
    }

    private void Trigger(ActionExecutingContext context)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        var isPage = FollowPlaybackFilter.IsItemPage(action);
        if ((!isPage && !FollowPlaybackFilter.IsPlaybackInfo(action))
            || Plugin.Instance?.Configuration is not { WarmUpOnOpen: true } config
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId || itemId.Equals(Guid.Empty)
            || _library.GetItemById(itemId) is not { } item)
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
                    _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { episode.SeriesId } }).OfType<Episode>(),
                    episode,
                    e => (e.ParentIndexNumber ?? 0, e.IndexNumber ?? 0));
                Warm(config, after);
            }

            return;
        }

        if (item is Series series)
        {
            if (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, series.Path)
                && FollowPlaybackFilter.Caller(context, _users) is { } user)
            {
                Warm(config, _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    AncestorIds = new[] { series.Id },
                    IsPlayed = false,
                    OrderBy = new[] { (ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending) },
                    Limit = 1,
                }).FirstOrDefault());
            }

            return;
        }

        Warm(config, item);
    }

    private void Warm(Configuration.PluginConfiguration config, BaseItem? item)
    {
        if (item is not null
            && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path)
            && PlaybackWarmUp.PortalIds(item, FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path)) is { } ids)
        {
            _warmUp.Queue(ids.ContentId, ids.SeriesId);
        }
    }
}
