using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Plays a Portalito title as the plugin's own HLS playlist, cut on the file's keyframes (<see cref="Catalog.TsKeyframeIndex"/>),
/// straight from the app -- no ffmpeg, no encoding -- for the people in <see cref="Configuration.PluginConfiguration.DirectHlsUsers"/>
/// using Wholphin.
/// <para>
/// Jellyfin copies a title into HLS parts it lists as equal 6-second pieces, but a copy can only be cut on the file's
/// own keyframes (0.04-5 s apart): after a jump back the new parts didn't fit the ones the player held (a scene twice,
/// a gap, sound and subtitles out of step; measured 2026-12-09). Cut on the keyframes, every part is the same bytes
/// whenever it is asked for, and starts where the playlist says.
/// </para>
/// <para>
/// On the title's playback info, when its index is built, the answer's source becomes that playlist: a remote HLS
/// source the app plays directly. Wholphin plays a remote direct-play source's path itself, as HLS when its container is
/// "hls" (its PlaybackViewModel); the official Android TV app drops remote sources, so it isn't offered there. A title
/// not indexed yet plays as before, and its index is started for the next time.
/// </para>
/// <para>
/// The same for a channel of an IPTV "En vivo" library, for the people in
/// <see cref="Configuration.PluginConfiguration.DirectLiveUsers"/>: the answer's source becomes the channel's own playlist
/// through the plugin's proxy (<c>/Portalito/xtvd/</c>, its segments at the address the app reaches the server at), with
/// the channel's picture as it comes instead of one the server encodes again at the app's top bitrate (a live playlist
/// has no bitrate for Jellyfin to keep to: a 10 Mbit/s channel went out at 90; measured 2026-12-13). Only a channel
/// whose picture any of the app's devices decodes (<see cref="PlaysDirectly"/>).
/// </para>
/// </summary>
public sealed class DirectHlsFilter : IAsyncActionFilter
{
    /// <summary>Set on a request whose answer is turned into the direct playlist; other filters leave its profile alone.</summary>
    internal const string Marker = "Portalito.DirectHls";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly KeyframeIndexes _keyframes;
    private readonly ILogger<DirectHlsFilter> _logger;
    private readonly IPortalitoServicesProvider _services;

    public DirectHlsFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, KeyframeIndexes keyframes, IPortalitoServicesProvider services, ILogger<DirectHlsFilter> logger)
    {
        _services = services;
        _library = library;
        _users = users;
        _paths = paths;
        _keyframes = keyframes;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var target = await TargetAsync(context).ConfigureAwait(false);
        if (target is not null)
        {
            context.HttpContext.Items[Marker] = true;
        }

        // Or a channel of an IPTV "En vivo" library, for whoever is in DirectLiveUsers.
        var channel = target is null ? LiveTarget(context) : null;

        var done = await next().ConfigureAwait(false);
        if (done.Result is not ObjectResult { Value: PlaybackInfoResponse { MediaSources.Count: > 0 } answer })
        {
            return;
        }

        var publicBase = PublicBase(context.HttpContext.Request);
        if (channel is { } live)
        {
            var liveSource = answer.MediaSources[0];
            if (!PlaysDirectly(liveSource))
            {
                _logger.LogInformation("Playback: {Channel} for {User} is encoded by the server (its picture isn't H.264 or HEVC, or isn't read yet)", live.Name, live.User);
                return; // as before: encoded by the server
            }

            if (!InStep(live.Skew))
            {
                if (live.Skew is { } skew)
                {
                    _logger.LogInformation("Playback: {Channel} for {User} is encoded by the server (its sound and picture are stamped {Skew} s apart)", live.Name, live.User, Math.Round(skew, 1));
                }
                else
                {
                    _logger.LogInformation("Playback: {Channel} for {User} is encoded by the server (its sound and picture aren't measured yet: nobody watched it lately)", live.Name, live.User);
                }

                return;
            }

            liveSource.Path = live.Signer.XtreamLiveDirectUrl(publicBase, live.StreamId);
            Become(liveSource);
            _logger.LogInformation("Playback: {Channel} for {User} as the channel's own playlist (no ffmpeg), at {Base}", live.Name, live.User, publicBase);
            return;
        }

        if (target is not { } chosen)
        {
            return;
        }

        var source = answer.MediaSources[0];
        source.Path = _services.Get().Signer.VodHlsUrl(publicBase, chosen.ContentId, chosen.SeriesId);
        Become(source);
        if (context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId)
        {
            SubtitlesAsFiles(source, itemId);
        }
        _logger.LogInformation("Playback: {Item} for {User} as its own playlist cut on its keyframes (no ffmpeg), at {Base}", chosen.Name, chosen.User, publicBase);
    }

    /// <summary>
    /// The channel of an IPTV "En vivo" library to hand to the app as its own playlist (<c>DirectLiveUsers</c>), or null:
    /// only Wholphin, only for whoever is listed, and not when the app asks again after a direct play its player failed
    /// on (it then gets the server's encoding, as before).
    /// </summary>
    private (string StreamId, string Name, string User, Proxy.ProxyUrlSigner Signer, double? Skew)? LiveTarget(ActionExecutingContext context)
    {
        if (!FollowPlaybackFilter.IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            || Plugin.Instance?.Configuration is not { } config
            || string.IsNullOrWhiteSpace(config.DirectLiveUsers)
            || !IsWholphin(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value)
            || RefusesDirectPlay(context.ActionArguments)
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId || itemId.Equals(Guid.Empty)
            || FollowPlaybackFilter.Caller(context, _users) is not User user
            || !StreamSubtitlesFilter.Includes(config.DirectLiveUsers, user.Username)
            || _library.GetItemById(itemId) is not BaseItem item
            || !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path)
            || Live.IptvLive.StreamIdOfFile(item.Path) is not { } streamId)
        {
            return null;
        }

        try
        {
            // Without the IPTV account the playlist's address answers nothing: the channel plays as before (an error).
            var services = _services.Get();
            return services.Xtream is not { } xtream
                ? null
                : (streamId, item.Name, user.Username, services.Signer, Skew(services.Proxy, xtream.Client, streamId));
        }
        catch (Portal.PortalException)
        {
            return null;
        }
    }

    /// <summary>
    /// The title to turn into the direct playlist, or null (and its index started when it's only missing that). An index
    /// made for a file of another length (the portal re-encoded the title) is dropped and made again.
    /// </summary>
    private async Task<(string ContentId, string SeriesId, string Name, string User)?> TargetAsync(ActionExecutingContext context)
    {
        if (!FollowPlaybackFilter.IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            || Plugin.Instance?.Configuration is not { } config
            || string.IsNullOrWhiteSpace(config.DirectHlsUsers)
            || !IsWholphin(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value)
            || RefusesDirectPlay(context.ActionArguments)
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId
            || FollowPlaybackFilter.Caller(context, _users) is not User user
            || !StreamSubtitlesFilter.Includes(config.DirectHlsUsers, user.Username)
            || _library.GetItemById(itemId) is not BaseItem item)
        {
            return null;
        }

        var mirrored = FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path);
        if ((mirrored && FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path))
            || (!mirrored && Configuration.PlaybackSourceModeExtensions.PlaybackSourceMode(config) != Configuration.PlaybackSourceMode.PortalOnly)
            || PlaybackWarmUp.PortalIds(item, mirrored) is not { } ids)
        {
            return null;
        }

        if (_keyframes.Get(ids.ContentId) is { } index
            && await _keyframes.CurrentSizeAsync(ids.ContentId, ids.SeriesId, context.HttpContext.RequestAborted).ConfigureAwait(false) is { } size
            && size != index.Size)
        {
            _logger.LogInformation("Keyframes: {Item} is now a file of another length; its index is made again", item.Name);
            _keyframes.Drop(ids.ContentId);
        }

        if (_keyframes.Get(ids.ContentId) is null)
        {
            _keyframes.Ensure(ids.ContentId, ids.SeriesId);
            _logger.LogInformation("Playback: {Item} for {User} plays as before this time; its keyframes are being indexed", item.Name, user.Username);
            return null;
        }

        return (ids.ContentId, ids.SeriesId, item.Name, user.Username);
    }

    /// <summary>
    /// Whether the app asked not to play directly: Wholphin does when a direct play failed (it couldn't pick the audio or
    /// subtitle track it wanted, or the player stopped on an error) and wants the server's copy instead. Giving it the
    /// playlist again sent it round in a loop (2026-12-09, 50 restarts in 2 minutes).
    /// </summary>
    internal static bool RefusesDirectPlay(IDictionary<string, object?> arguments)
    {
        if (arguments.TryGetValue("enableDirectPlay", out var query) && query is bool fromQuery)
        {
            return !fromQuery;
        }

        // PlaybackInfoDto lives in Jellyfin.Api, which plugins don't reference: its flag is read by name. Both of Wholphin's
        // fallbacks (PlaybackViewModel.changeStreams) send it there. Read before any other filter rewrites the arguments:
        // this filter is registered first (PluginServiceRegistrator).
        if (!arguments.TryGetValue("playbackInfoDto", out var dto) || dto is null)
        {
            return false;
        }

        try
        {
            return dto.GetType().GetProperty("EnableDirectPlay", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(dto) is false;
        }
        catch (Exception e) when (e is System.Reflection.AmbiguousMatchException or System.Reflection.TargetException or MethodAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether the app is Wholphin, which plays a remote direct-play HLS source by its path.</summary>
    internal static bool IsWholphin(string? client) => string.Equals(client, "Wholphin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The address the app reached this server at, for the playlist and its parts (the server's own addresses are
    /// loopback): the request's, as Jellyfin's forwarded-headers handling leaves it for a trusted reverse proxy
    /// (<c>KnownProxies</c>) -- headers from anyone else aren't read.
    /// </summary>
    internal static string PublicBase(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}";

    /// <summary>
    /// Whether a live channel's picture is one the app's devices decode themselves: H.264 or HEVC, not interlaced, as the
    /// server read it. Wholphin asks for the server's copy only when its player reports an error, and a picture the
    /// device has no decoder for isn't one (the sound plays on without it): such a channel, and one the server hasn't
    /// read yet, is encoded by the server as before.
    /// </summary>
    internal static bool PlaysDirectly(MediaSourceInfo source)
        => source.MediaStreams?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video) is { } video
           && (string.Equals(video.Codec, "h264", StringComparison.OrdinalIgnoreCase) || string.Equals(video.Codec, "hevc", StringComparison.OrdinalIgnoreCase))
           && !video.IsInterlaced;

    // The channel's measured skew, under the key its playlist is fetched by (LiveUrl(id, "m3u8"), as LiveBitrateFilter).
    private static double? Skew(Proxy.PortalitoProxyService proxy, Xtream.XtreamClient client, string streamId)
        => int.TryParse(streamId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? proxy.XtreamAvSkew(client.LiveUrl(id, "m3u8").AbsoluteUri)
            : null;

    /// <summary>The most a channel's sound and picture may be stamped apart and still be played directly, in seconds.</summary>
    public const double MaxDirectSkew = 1.0;

    /// <summary>
    /// Whether a channel's sound and picture were measured stamped together (<see cref="Proxy.PortalitoProxyService.XtreamAvSkew"/>):
    /// one stamped apart freezes on its first frame in the app's player while the sound plays on, and never reports an
    /// error, so it would stay frozen. Not measured yet (nobody watched it through the server lately) is not together.
    /// </summary>
    internal static bool InStep(double? skew) => skew is { } seconds && Math.Abs(seconds) <= MaxDirectSkew;

    /// <summary>The source as the direct playlist: a remote HLS source the app plays itself, with nothing for Jellyfin to encode.</summary>
    internal static void Become(MediaSourceInfo source)
    {
        source.Protocol = MediaProtocol.Http;
        source.IsRemote = true;
        source.Container = "hls";
        source.SupportsDirectPlay = true;
        source.SupportsDirectStream = false;
        source.SupportsTranscoding = false;
        source.TranscodingUrl = null;
    }

    /// <summary>
    /// Every text subtitle that is a file of its own, as the app fetches it beside a direct play: Jellyfin planned the
    /// answer as a transcode, which may have left one to be burned in or sent inside the stream, with no address.
    /// </summary>
    internal static void SubtitlesAsFiles(MediaSourceInfo source, Guid itemId)
    {
        foreach (var stream in source.MediaStreams ?? [])
        {
            if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle || !stream.IsExternal || !stream.IsTextSubtitleStream)
            {
                continue;
            }

            var format = string.Equals(stream.Codec, "subrip", StringComparison.OrdinalIgnoreCase) ? "srt" : (stream.Codec ?? "srt").ToLowerInvariant();
            stream.DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External;
            stream.IsExternalUrl = false;
            stream.DeliveryUrl = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"/Videos/{itemId}/{source.Id}/Subtitles/{stream.Index}/0/Stream.{format}");
        }
    }
}
