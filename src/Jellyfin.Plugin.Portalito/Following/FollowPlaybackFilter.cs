using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Makes Jellyfin itself stream a "Siguiendo" episode, the way it streams the channel's. A .strm's URL points at this
/// server's proxy as ffmpeg reaches it (default <c>127.0.0.1</c>); left alone, Jellyfin offers it as a remote source a
/// client may direct-play, and jellyfin-web does exactly that with any remote http source
/// (<c>playbackmanager.js supportsDirectPlay</c>: "IsRemote" counts as reachable) -- so a browser would try to open
/// 127.0.0.1 on its own machine. On the playback-info calls for these items:
/// <list type="bullet">
/// <item>before the action, direct play and direct stream are turned off, so Jellyfin builds a transcoding URL (an HLS
/// remux, as for channel items, <see cref="Catalog.MediaSources.Vod"/>) -- this only takes effect when the client sends a
/// device profile;</item>
/// <item>after it, every returned source of the item is marked not direct-playable either way (the GET call, or a POST
/// without a profile, skip Jellyfin's profile pass entirely);</item>
/// <item>before it, too, the episode's subtitles are fetched (<see cref="FollowSubtitles"/>) -- only for a user who can
/// see the item, since that costs a portal play call;</item>
/// <item>after it, subtitle links that are a path on this server's disk are pointed at Jellyfin's subtitle endpoint
/// (<see cref="ServeSubtitlesFromServer"/>).</item>
/// </list>
/// And on the call that loads one item (an episode's page), an episode not yet ready to play is made ready first
/// (<see cref="EpisodePreparer"/>), waiting up to <see cref="PageWait"/>: the sync only prepares the episodes coming up
/// next, and one picked out of order (skipping filler) would otherwise start with the default audio and no subtitles.
/// </summary>
public sealed class FollowPlaybackFilter : IAsyncActionFilter
{
    /// <summary>The claim Jellyfin's auth handler puts the caller's user id in (<c>Jellyfin.Api InternalClaimTypes.UserId</c>).</summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    /// <summary>The claim holding the caller's access token (<c>Jellyfin.Api InternalClaimTypes.Token</c>).</summary>
    private const string TokenClaim = "Jellyfin-Token";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly FollowSubtitles _subtitles;
    private readonly EpisodePreparer _preparer;

    /// <summary>How long an episode's page waits for it to be made ready; past that it loads as is and the work carries on.</summary>
    internal static readonly TimeSpan PageWait = TimeSpan.FromSeconds(10);

    public FollowPlaybackFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, FollowSubtitles subtitles, EpisodePreparer preparer)
    {
        _library = library;
        _users = users;
        _paths = paths;
        _subtitles = subtitles;
        _preparer = preparer;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        var isPage = IsItemPage(action);
        var item = (isPage || IsPlaybackInfo(action))
                   && context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId
                   && !itemId.Equals(Guid.Empty) // the user's root folder, on the page call; GetItemById throws for it
                   && Plugin.Instance?.Configuration is { } config
                   && _library.GetItemById(itemId) is { } found
                   && IsMirrored(config, _paths.DataPath, found.Path)
            ? found
            : null;

        // A live channel ("En vivo" libraries) has no episode to prepare and no subtitles to fetch: it's only streamed.
        var live = item is not null && Plugin.Instance?.Configuration is { } current && IsLive(current, _paths.DataPath, item.Path);

        if (isPage)
        {
            if (item is not null && !live && Caller(context) is { } viewer && item.IsVisible(viewer, false))
            {
                if (EpisodePreparer.NeedsPreparing(item.Path, item.GetMediaStreams()))
                {
                    await PrepareForPageAsync(item, context.HttpContext.RequestAborted).ConfigureAwait(false);
                }
                else if (item.Path is not null)
                {
                    // An episode prepared before may still lack its subtitles (a fetch that failed or was too slow):
                    // looked for again without holding up the page. Once found or settled it's a lookup in memory.
                    _preparer.CompleteSubtitlesInBackground(item);
                }
            }

            await next().ConfigureAwait(false);
            return;
        }

        if (item is not null)
        {
            // The query parameters win over the body's (MediaInfoController: "enableDirectPlay ??= dto.EnableDirectPlay").
            context.ActionArguments["enableDirectPlay"] = false;
            context.ActionArguments["enableDirectStream"] = false;

            // Before the action: its re-probe of the .strm is what picks up the subtitle files written here.
            if (!live && Caller(context) is { } user && item.IsVisible(user, false))
            {
                // Bounded: a slow portal starts the episode without subtitles rather than past the client's own timeout.
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
                budget.CancelAfter(FollowSubtitles.StartBudget);
                try
                {
                    await _subtitles.EnsureAsync(item.Path, budget.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    _subtitles.TooSlow(item.Path);
                }
            }
        }

        var executed = await next().ConfigureAwait(false);
        if (item is not null && !live)
        {
            // What the action just read of this copy (Jellyfin reads a .strm at every start, whatever it has saved) is
            // kept for the title's other copies. The library's instance of it as it is now: the action's refresh may
            // have left the one held here without its runtime.
            _preparer.Keep(_library.GetItemById(item.Id) ?? item);
        }

        if (item is not null && executed.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            ForceServerStreaming(response);
            ServeSubtitlesFromServer(response, item.Id, context.HttpContext.User.FindFirst(TokenClaim)?.Value);
        }
        else if (executed.Result is ObjectResult { Value: PlaybackInfoResponse channelResponse }
                 && context.ActionArguments.TryGetValue("itemId", out var channelRaw) && channelRaw is Guid channelItemId
                 && !channelItemId.Equals(Guid.Empty)
                 && _library.GetItemById(channelItemId) is { } channelItem
                 && channelItem.ChannelId.Equals(Channels.FeaturedSortFilter.ChannelId(_library)))
        {
            // The channel's own titles: their sources point at this server's proxy too (Catalog.MediaSources).
            ForceServerStreaming(channelResponse);
        }
    }

    /// <summary>
    /// Points every subtitle delivered as a server disk path at Jellyfin's subtitle endpoint instead. For a source that
    /// isn't a local file (a .strm is http), Jellyfin takes an external subtitle whose codec matches the client's format
    /// for a remote URL and hands its path out as is (<c>StreamInfo.GetSubtitleStreamInfo</c>, 10.11) -- for these
    /// episodes that's the .srt next to the .strm, which no client can open: the subtitles were chosen but never shown
    /// (Wholphin and Jellyfin Android TV, 2026-10-02). The link built here is the one Jellyfin builds for a local file.
    /// </summary>
    internal static void ServeSubtitlesFromServer(PlaybackInfoResponse response, Guid itemId, string? accessToken)
    {
        foreach (var source in response.MediaSources)
        {
            foreach (var stream in source.MediaStreams ?? [])
            {
                if (stream is not { Type: MediaStreamType.Subtitle, DeliveryMethod: SubtitleDeliveryMethod.External, DeliveryUrl: { } url }
                    || Uri.TryCreate(url, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https"
                    || url.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stream.DeliveryUrl = string.Create(
                    CultureInfo.InvariantCulture,
                    $"/Videos/{itemId}/{source.Id}/Subtitles/{stream.Index}/0/Stream.{stream.Codec}")
                    + (string.IsNullOrEmpty(accessToken) ? string.Empty : "?ApiKey=" + accessToken);
                stream.IsExternalUrl = false;
            }
        }
    }

    /// <summary>
    /// Marks every source not direct-playable or direct-streamable; Jellyfin's ffmpeg opens the URL instead. It is no
    /// longer called remote either: the Roku app plays a remote video file's path itself whatever the flags say
    /// (jellyfin-roku <c>LoadVideoContentTask.isHTTPStream</c>: IsRemote and VideoType "VideoFile"), and the path is this
    /// server's proxy as ffmpeg reaches it (default <c>127.0.0.1</c>) -- the Roku asked its own address and never started
    /// (2026-12-30: no Roku play ever recorded). Only the answer to the app changes; a direct HLS source
    /// (<see cref="DirectHlsFilter"/>) is made remote again after this, being one the app does open itself.
    /// </summary>
    internal static void ForceServerStreaming(PlaybackInfoResponse response)
    {
        foreach (var source in response.MediaSources)
        {
            source.SupportsDirectPlay = false;
            source.SupportsDirectStream = false;
            source.IsRemote = false;
        }
    }

    /// <summary>Makes the episode ready, giving up waiting (not the work) after <see cref="PageWait"/> or when the client leaves.</summary>
    private async Task PrepareForPageAsync(BaseItem item, CancellationToken requestAborted)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        wait.CancelAfter(PageWait);
        try
        {
            using var asking = Portal.PortalMeter.As("page-or-start");
            await _preparer.PrepareAsync(item, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            // Still preparing: the page shows the episode as it is now, and it's ready by the time it's opened again.
        }
    }

    /// <summary>Whether <paramref name="path"/> is a file of a library the plugin writes: "Siguiendo" or one of the "Novedades" ones.</summary>
    internal static bool IsMirrored(Configuration.PluginConfiguration config, string dataPath, string? path)
        => !LocalFill.IsFillPath(path) // a local file linked into a mirrored show: plays as the local file it is
           && (FollowLibrary.Contains(FollowLibrary.Root(config, dataPath), path)
           || FollowLibrary.Contains(Recent.RecentLibraries.Root(config, dataPath), path));

    /// <summary>Whether <paramref name="path"/> is a channel of an "En vivo" library.</summary>
    internal static bool IsLive(Configuration.PluginConfiguration config, string dataPath, string? path)
        => FollowLibrary.Contains(Recent.RecentLibraries.LiveRoot(config, dataPath), path);

    /// <summary>The call that loads one item for its page: <c>/Items/{itemId}</c> and the older <c>/Users/{userId}/Items/{itemId}</c>.</summary>
    internal static bool IsItemPage(ControllerActionDescriptor? action)
        => action is { ControllerName: "UserLibrary", ActionName: "GetItem" or "GetItemLegacy" };

    /// <summary>The <c>/Items/{itemId}/PlaybackInfo</c> calls (POST, which current clients make, and the older GET).</summary>
    internal static bool IsPlaybackInfo(ControllerActionDescriptor? action)
        => action is { ControllerName: "MediaInfo", ActionName: "GetPostedPlaybackInfo" or "GetPlaybackInfo" };

    /// <summary>The calling user: from the authenticated request, else the action's <c>userId</c> argument.</summary>
    private Jellyfin.Database.Implementations.Entities.User? Caller(ActionExecutingContext context) => Caller(context, _users);

    /// <summary>The calling user: from the authenticated request, else the action's <c>userId</c> argument.</summary>
    internal static Jellyfin.Database.Implementations.Entities.User? Caller(ActionExecutingContext context, IUserManager users)
    {
        var claim = context.HttpContext.User.FindFirst(UserIdClaim)?.Value;
        if (Guid.TryParse(claim, out var fromClaim) && !fromClaim.Equals(Guid.Empty))
        {
            return users.GetUserById(fromClaim);
        }

        return context.ActionArguments.TryGetValue("userId", out var raw) && raw is Guid fromArgument && !fromArgument.Equals(Guid.Empty)
            ? users.GetUserById(fromArgument)
            : null;
    }
}
