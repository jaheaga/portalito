using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Caps the bitrate the server encodes a live channel at (<see cref="Configuration.PluginConfiguration.LiveMaxBitrateMbps"/>):
/// a Live TV channel of the portal, or a channel of an "En vivo" library. A live playlist tells Jellyfin no bitrate, so it
/// encoded these at the app's top bitrate whatever the channel's own: a 3 Mbit/s channel went out at 45-55 Mbit/s and a
/// 10 Mbit/s one at 90 (measured 2026-12-13), with nothing gained but load on the box that decodes it. The answer's
/// encoding address carries the bitrate the server encodes at (<c>VideoBitrate</c>); it is lowered there, for this play
/// only: to one and a half times the channel's own, for an IPTV channel the proxy has measured
/// (<see cref="Proxy.PortalitoProxyService.XtreamLiveBitrate"/>), and to the setting's ceiling otherwise (a portal channel,
/// one nobody has played yet). Titles and local files are left alone, and so is the app's own setting.
/// </summary>
public sealed class LiveBitrateFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<LiveBitrateFilter> _logger;
    private readonly IPortalitoServicesProvider _services;

    /// <summary>The encoding's share above a measured channel's own bitrate: room for a re-encode to keep its picture.</summary>
    public const double Headroom = 1.5;

    /// <summary>The least a measured channel is encoded at, in bits a second.</summary>
    public const long Floor = 4_000_000;

    public LiveBitrateFilter(ILibraryManager library, IApplicationPaths paths, IPortalitoServicesProvider services, ILogger<LiveBitrateFilter> logger)
    {
        _services = services;
        _library = library;
        _paths = paths;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        try
        {
            Lower(context, done);
        }
        catch (Exception e)
        {
            // The answer stands as Jellyfin made it: a play encoded at the app's bitrate beats a play that fails.
            _logger.LogWarning(e, "Playback: the live bitrate couldn't be set; encoded as Jellyfin decides");
        }
    }

    private void Lower(ActionExecutingContext context, ActionExecutedContext done)
    {
        if (!FollowPlaybackFilter.IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            || Plugin.Instance?.Configuration is not { } config
            || config.LiveMaxBitrateMbps <= 0
            || done.Result is not ObjectResult { Value: PlaybackInfoResponse { MediaSources.Count: > 0 } answer }
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId || itemId.Equals(Guid.Empty)
            || _library.GetItemById(itemId) is not BaseItem item
            || !(item.GetBaseItemKind() == BaseItemKind.TvChannel || FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path)))
        {
            return;
        }

        var ceiling = (long)config.LiveMaxBitrateMbps * 1_000_000;
        var measured = Measured(item);
        var cap = Target(measured, ceiling);
        foreach (var source in answer.MediaSources)
        {
            if (Capped(source.TranscodingUrl, cap) is { } url && !string.Equals(url, source.TranscodingUrl, StringComparison.Ordinal))
            {
                source.TranscodingUrl = url;
                // Said before DirectHlsFilter, which may still hand the channel to the app as it is (no encoding at all).
                _logger.LogInformation(
                    "Playback: {Channel}, if the server encodes it, at {Mbps:0.0} Mbit/s at most ({Why})",
                    item.Name,
                    cap / 1e6,
                    measured is { } own ? $"the channel measured at {own / 1e6:0.0}" : "not measured yet: the ceiling");
            }
        }
    }

    /// <summary>What a live channel is encoded at: <see cref="Headroom"/> times its measured bitrate, between <see cref="Floor"/> and <paramref name="ceiling"/>; the ceiling when unmeasured.</summary>
    internal static long Target(double? measured, long ceiling)
        => measured is { } own && own > 0
            ? Math.Clamp((long)Math.Ceiling(own * Headroom), Math.Min(Floor, ceiling), ceiling)
            : ceiling;

    // The bitrate the proxy measured for an IPTV channel's file, keyed as the proxy keys the channel's playlist.
    private double? Measured(BaseItem item)
    {
        if (Live.IptvLive.StreamIdOfFile(item.Path) is not { } id
            || !int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var streamId))
        {
            return null;
        }

        try
        {
            var services = _services.Get();
            return services.Xtream is { } xtream ? services.Proxy.XtreamLiveBitrate(xtream.Client.LiveUrl(streamId, "m3u8").AbsoluteUri) : null;
        }
        catch (Portal.PortalException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="url"/> with its <c>VideoBitrate</c> (and <c>MaxStreamingBitrate</c>, when it has one) lowered to
    /// <paramref name="cap"/> bits a second, or as it was when already under it or without them; null for null.
    /// </summary>
    internal static string? Capped(string? url, long cap)
    {
        if (string.IsNullOrEmpty(url))
        {
            return url;
        }

        var query = url.IndexOf('?', StringComparison.Ordinal);
        if (query < 0)
        {
            return url;
        }

        var parts = url[(query + 1)..].Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var at = parts[i].IndexOf('=', StringComparison.Ordinal);
            if (at <= 0)
            {
                continue;
            }

            var name = parts[i][..at];
            if ((name.Equals("VideoBitrate", StringComparison.OrdinalIgnoreCase) || name.Equals("MaxStreamingBitrate", StringComparison.OrdinalIgnoreCase))
                && long.TryParse(parts[i][(at + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
                && value > cap)
            {
                parts[i] = name + "=" + cap.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return url[..(query + 1)] + string.Join('&', parts);
    }
}
