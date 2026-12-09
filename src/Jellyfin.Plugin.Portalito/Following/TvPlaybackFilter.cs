using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Smart TVs that play through a browser engine (LG webOS, Samsung Tizen; <c>TvSafePlayback</c>, owner decision
/// 2026-12-06). Measured on an LG with Jellyfin for webOS:
/// <list type="bullet">
/// <item>the portal's HEVC, copied into HLS segments, never played;</item>
/// <item>the app then asked again ("DirectPlayError") but kept reporting progress under the first play session, so
/// Jellyfin never saw the second one watched. About 90 s after ffmpeg had finished its fast copy it deleted the
/// segments ("cannot serve ... no transcode is running"), and the TV stopped 40-60 s in, every time.</item>
/// </list>
/// For these clients, on a Portalito title's playback info, the video is encoded to H.264 from the first request (no
/// stream copy, H.264 the only video codec of their transcoding profiles): one play session, steady segments, and a
/// codec every TV plays; with the server's hardware encoder this is cheap. The web app in any browser gets the same
/// (<c>WebSafePlayback</c>): copied, the HEVC can only be cut on its own keyframes, and after a jump back the new parts
/// didn't fit the ones the player held -- a scene twice, a gap, sound out of step (measured 2026-12-09). Wholphin and the
/// other apps are left alone.
/// <para>
/// It also writes a warning, naming the person and device, whenever an HLS segment request finds its play's files
/// already deleted -- the symptom above, so a TV that still stops shows up in the log even if nobody reports it.
/// </para>
/// </summary>
public sealed class TvPlaybackFilter : IAsyncActionFilter
{
    private const string ClientClaim = "Jellyfin-Client";
    private const string DeviceClaim = "Jellyfin-Device";
    private const string UserNameClaim = System.Security.Claims.ClaimTypes.Name;

    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<TvPlaybackFilter> _logger;

    private readonly MediaBrowser.Common.Configuration.IConfigurationManager? _server;

    public TvPlaybackFilter(ILibraryManager library, IApplicationPaths paths, ILogger<TvPlaybackFilter> logger, MediaBrowser.Controller.Configuration.IServerConfigurationManager? server = null)
    {
        _server = server;
        _library = library;
        _paths = paths;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (IsSegment(action))
        {
            var done = await next().ConfigureAwait(false);
            if (done.Result is IStatusCodeActionResult { StatusCode: StatusCodes.Status404NotFound } || context.HttpContext.Response.StatusCode == StatusCodes.Status404NotFound)
            {
                _logger.LogWarning(
                    "Playback: {User} on {Device} ({Client}) asked for a part of a stream Jellyfin had already deleted; their player stops here",
                    Claim(context, UserNameClaim) ?? "someone",
                    Claim(context, DeviceClaim) ?? "a device",
                    Claim(context, ClientClaim) ?? "unknown app");
            }

            return;
        }

        if (FollowPlaybackFilter.IsPlaybackInfo(action)
            && Plugin.Instance?.Configuration is { } config
            && Encodes(config, Claim(context, ClientClaim), Claim(context, DeviceClaim), context.HttpContext.Request.Headers.UserAgent.ToString(), HardwareEncoding())
            && context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId && !itemId.Equals(Guid.Empty)
            && _library.GetItemById(itemId) is { } item
            && (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path) || item.SourceType == MediaBrowser.Controller.Entities.SourceType.Channel)
            && !FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path))
        {
            context.ActionArguments["enableDirectPlay"] = false;
            context.ActionArguments["enableDirectStream"] = false;
            context.ActionArguments["allowVideoStreamCopy"] = false;
            if (context.ActionArguments.TryGetValue("playbackInfoDto", out var dto) && Profile(dto) is { } profile)
            {
                OnlyH264(profile);
            }

            _logger.LogInformation(
                "Playback: {Item} for {Device} ({Client}) encoded to H.264, the way that app plays",
                item.Name,
                Claim(context, DeviceClaim) ?? "a device",
                Claim(context, ClientClaim) ?? "unknown app");
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the caller gets the video encoded: a TV app on a browser engine (<c>TvSafePlayback</c>), or the web app in
    /// any browser (<c>WebSafePlayback</c>). The other apps (Wholphin, Jellyfin for Android TV, Moonfin...) are left alone.
    /// </summary>
    /// The web app counts only with the server's hardware encoder on: in software, a few people watching in browsers would
    /// take the whole processor.
    internal static bool Encodes(Configuration.PluginConfiguration config, string? client, string? device, string? userAgent, bool hardwareEncoding = true)
        => IsBrowserTv(client, device, userAgent)
            ? config.TvSafePlayback
            : config.WebSafePlayback && hardwareEncoding && IsWebPlayer(client);

    /// <summary>The apps built on the web client's player: the web app itself and Jellyfin Media Player (desktop).</summary>
    internal static bool IsWebPlayer(string? client)
        => string.Equals(client, "Jellyfin Web", StringComparison.OrdinalIgnoreCase)
           || string.Equals(client, "Jellyfin Media Player", StringComparison.OrdinalIgnoreCase);

    private bool HardwareEncoding()
    {
        try
        {
            var options = _server?.GetConfiguration<MediaBrowser.Model.Configuration.EncodingOptions>("encoding");
            return options is null || (options.HardwareAccelerationType != MediaBrowser.Model.Entities.HardwareAccelerationType.none && options.EnableHardwareEncoding);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether the caller is a TV app built on a browser engine: Jellyfin for webOS (LG) or Tizen (Samsung). Their web
    /// client reports itself as "Jellyfin Web", so the device name and the browser's user agent count too.
    /// </summary>
    internal static bool IsBrowserTv(string? client, string? device, string? userAgent)
    {
        static bool Has(string? text, string word) => text?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;
        return Has(client, "webos") || Has(client, "tizen")
               || Has(device, "LG Smart TV") || Has(device, "webos") || Has(device, "Samsung") || Has(device, "tizen")
               || Has(userAgent, "web0s") || Has(userAgent, "webos") || Has(userAgent, "tizen");
    }

    /// <summary>Leaves H.264 as the only video codec the client's transcoding profiles accept, so the video is encoded to it.</summary>
    internal static void OnlyH264(DeviceProfile profile)
    {
        foreach (var transcoding in profile.TranscodingProfiles ?? [])
        {
            if (transcoding.Type == DlnaProfileType.Video)
            {
                transcoding.VideoCodec = "h264";
            }
        }
    }

    /// <summary>The HLS segment calls, where a deleted play shows up.</summary>
    internal static bool IsSegment(ControllerActionDescriptor? action)
        => action is { ControllerName: "DynamicHls", ActionName: "GetHlsVideoSegment" or "GetHlsAudioSegment" };

    // PlaybackInfoDto lives in Jellyfin.Api, which plugins don't reference: its profile is read by name.
    private static DeviceProfile? Profile(object? dto)
        => dto?.GetType().GetProperty("DeviceProfile")?.GetValue(dto) as DeviceProfile;

    private static string? Claim(ActionExecutingContext context, string type) => context.HttpContext.User.FindFirst(type)?.Value;
}
