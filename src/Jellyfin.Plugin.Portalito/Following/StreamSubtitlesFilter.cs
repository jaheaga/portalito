using Jellyfin.Plugin.Portalito.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Sends a Portalito title's subtitles inside its stream, for the people named in
/// <see cref="PluginConfiguration.StreamSubtitlesUsers"/>, so they stay in step with the picture after a pause or a jump.
/// <para>
/// A title plays as HLS with its video copied, and its subtitles are a file of their own that the app shows by its own
/// clock. Jellyfin lists the stream as equal 6-second parts, but a copied part can only start on a keyframe: after a
/// jump the first part starts 0.5-4 s later than the app takes it to (measured 2026-12-09, keyframes 0.04-5 s apart),
/// and the subtitles are off by that much until the next jump. Asked for as part of the stream instead
/// (<see cref="SubtitleDeliveryMethod.Hls"/>), Jellyfin serves them as WebVTT pieces stamped with the video's own
/// timestamps (<c>X-TIMESTAMP-MAP</c>), so the app places them by the picture, wherever a part starts. The video is still
/// copied (measured: <c>codec:v:0 copy</c>).
/// </para>
/// <para>
/// Done on the title's playback info, by leaving WebVTT-in-the-stream as the only way the app's profile takes text
/// subtitles. Whether an app then shows them is up to the app, hence the list of people: it is tried per person.
/// Only for the plugin's movies and episodes -- its library copies and the channel's own items (<see cref="Title"/>) --
/// when the app plays them as HLS and Jellyfin can serve them that way (<see cref="Fits"/>; a known length for a channel
/// item): anything else keeps the app's own profiles, since a subtitle no profile takes is burned into the picture,
/// which encodes the video.
/// </para>
/// </summary>
public sealed class StreamSubtitlesFilter : IAsyncActionFilter
{
    /// <summary>The entry of <see cref="PluginConfiguration.StreamSubtitlesUsers"/> that means everyone.</summary>
    public const string Everyone = "*";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<StreamSubtitlesFilter> _logger;
    private readonly Catalog.RuntimeStore _runtimes;

    public StreamSubtitlesFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, ILogger<StreamSubtitlesFilter> logger, Catalog.RuntimeStore runtimes)
    {
        _runtimes = runtimes;
        _library = library;
        _users = users;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// The query parameter that marks the subtitles of a stream cut in fragmented MP4 (<see cref="TimeMapFix"/>). Jellyfin
    /// ignores parameters it doesn't know.
    /// </summary>
    internal const string Fmp4Marker = "PtlFmp4";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (TimeMapFix(action) is { } fix)
        {
            var done = await next().ConfigureAwait(false);
            if (done.Result is FileContentResult file && Rewrite(fix, context, file.FileContents) is { } rewritten)
            {
                done.Result = new FileContentResult(rewritten, file.ContentType);
            }
            else if (fix == TimeMapStep.Piece && done.Result is FileStreamResult whole)
            {
                // A whole subtitle file (Stream.srt) comes as a stream: read here, it's text of a few hundred KB at most.
                byte[] body;
                await using (var stream = whole.FileStream)
                {
                    using var copy = new MemoryStream();
                    await stream.CopyToAsync(copy, context.HttpContext.RequestAborted).ConfigureAwait(false);
                    body = copy.ToArray();
                }

                done.Result = new FileContentResult(Rewrite(fix, context, body) ?? body, whole.ContentType);
            }

            return;
        }

        if (FollowPlaybackFilter.IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            && !context.HttpContext.Items.ContainsKey(DirectHlsFilter.Marker) // played directly: subtitles stay files of their own
            && TakesStreamSubtitles(
                context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value,
                context.HttpContext.User.FindFirst("Jellyfin-Device")?.Value,
                context.HttpContext.Request.Headers.UserAgent.ToString())
            && Plugin.Instance?.Configuration is { } config
            && !string.IsNullOrWhiteSpace(config.StreamSubtitlesUsers)
            && context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId && !itemId.Equals(Guid.Empty)
            && _library.GetItemById(itemId) is { } item
            && Title(item, config) is { } title
            && FollowPlaybackFilter.Caller(context, _users) is { } user
            && Includes(config.StreamSubtitlesUsers, user.Username)
            && context.ActionArguments.TryGetValue("playbackInfoDto", out var dto)
            && dto?.GetType().GetProperty("DeviceProfile")?.GetValue(dto) is DeviceProfile profile
            && PlaysAsHls(profile)
            && (title.InChannel ? title.RunTimeTicks > 0 : Fits(title.RunTimeTicks, item.GetMediaStreams())))
        {
            profile.SubtitleProfiles = InStream(profile.SubtitleProfiles);
            _logger.LogInformation("Playback: {Item} for {User} with its subtitles (if it has any) inside the stream", item.Name, user.Username);
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>The three calls of the subtitles' way into a stream, each with what it may need rewritten.</summary>
    public enum TimeMapStep
    {
        /// <summary>The master playlist: its subtitle playlist's address gets the marker, for a stream cut in fragmented MP4.</summary>
        Master,

        /// <summary>The subtitle playlist: its pieces' addresses carry the marker on.</summary>
        SubtitlePlaylist,

        /// <summary>A WebVTT piece: its time map is set for fragmented MP4.</summary>
        Piece,
    }

    /// <summary>
    /// Which step of the subtitles' way into a stream the call is, or null. Jellyfin stamps every WebVTT piece with
    /// <c>X-TIMESTAMP-MAP=MPEGTS:900000</c>: the 10 seconds its MPEG-TS parts start at. A stream cut in fragmented MP4
    /// (what the web app and others ask for with HEVC) starts at 0, so there the subtitles came 10 s late (measured
    /// 2026-12-09 in Chrome: every cue exactly 10 s after its time). The marker follows the master playlist of such a
    /// stream to its pieces, whose map is set to 0. Only for Portalito's titles: the master carries their item id.
    /// </summary>
    internal static TimeMapStep? TimeMapFix(ControllerActionDescriptor? action) => action switch
    {
        { ControllerName: "DynamicHls", ActionName: "GetMasterHlsVideoPlaylist" } => TimeMapStep.Master,
        { ControllerName: "Subtitle", ActionName: "GetSubtitlePlaylist" } => TimeMapStep.SubtitlePlaylist,
        { ControllerName: "Subtitle", ActionName: "GetSubtitleWithTicks" or "GetSubtitle" } => TimeMapStep.Piece,
        _ => null,
    };

    private byte[]? Rewrite(TimeMapStep step, ActionExecutingContext context, byte[] body)
    {
        var query = context.HttpContext.Request.Query;
        switch (step)
        {
            case TimeMapStep.Master:
                var config = Plugin.Instance?.Configuration;
                var item = context.ActionArguments.TryGetValue("itemId", out var raw) && raw is Guid itemId ? _library.GetItemById(itemId) : null;
                if (config is null
                    || !MarksMaster(
                        query["SegmentContainer"],
                        query["SubtitleStreamIndex"],
                        Includes(config.StreamSubtitlesUsers, FollowPlaybackFilter.Caller(context, _users)?.Username),
                        item is not null && Title(item, config) is not null))
                {
                    return null;
                }

                return Replace(body, "/subtitles.m3u8?", "/subtitles.m3u8?" + Fmp4Marker + "=1&");
            case TimeMapStep.SubtitlePlaylist:
                return query.ContainsKey(Fmp4Marker) ? Replace(body, "stream.vtt?", "stream.vtt?" + Fmp4Marker + "=1&") : null;
            default:
                // Lines on screen at the same time become one cue (SubtitleOverlap), for every title and app.
                var format = (context.ActionArguments.TryGetValue("routeFormat", out var f) ? f as string : null)
                    ?? System.IO.Path.GetExtension(context.HttpContext.Request.Path.Value)?.TrimStart('.');
                var joined = format is "srt" or "vtt" or "SRT" or "VTT"
                    && SubtitleOverlap.Join(System.Text.Encoding.UTF8.GetString(body), format, PieceWindow(query)) is { } text
                    ? System.Text.Encoding.UTF8.GetBytes(text)
                    : (string.Equals(format, "js", StringComparison.OrdinalIgnoreCase) || string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
                      && SubtitleOverlap.JoinEvents(System.Text.Encoding.UTF8.GetString(body)) is { } events
                        ? System.Text.Encoding.UTF8.GetBytes(events) : null;
                var timed = query.ContainsKey(Fmp4Marker) ? Replace(joined ?? body, "X-TIMESTAMP-MAP=MPEGTS:900000,", "X-TIMESTAMP-MAP=MPEGTS:0,") ?? joined : joined;
                if (format is "vtt" or "VTT"
                    && PieceWindow(query) is not null
                    && TvPlaybackFilter.IsWebPlayer(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value)
                    && Lift(System.Text.Encoding.UTF8.GetString(timed ?? body)) is { } lifted)
                {
                    return System.Text.Encoding.UTF8.GetBytes(lifted);
                }

                return timed;
        }
    }

    /// <summary>The line the web app puts the subtitles it draws itself on by default: the third from the bottom.</summary>
    internal const int WebLine = -3;

    /// <summary>
    /// The WebVTT piece of a stream with every cue raised to <see cref="WebLine"/>, or null when nothing changed. The web
    /// app (and Jellyfin Media Player) raises the subtitles it draws itself by its "vertical position" setting, but leaves
    /// the ones inside a stream to the browser, which puts them on the very last line (seen 2026-12-28 in Firefox). A cue
    /// with several lines is raised by its extra lines too, as the web app does, so its last line stays on
    /// <see cref="WebLine"/>. A cue that already says where it goes keeps it.
    /// </summary>
    internal static string? Lift(string vtt)
    {
        var lines = vtt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var arrow = lines[i].IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0 || lines[i].Contains("line:", StringComparison.Ordinal))
            {
                continue;
            }

            var extra = -1;
            for (var j = i + 1; j < lines.Length && lines[j].Length > 0; j++)
            {
                extra++;
            }

            lines[i] = lines[i].TrimEnd() + " line:" + (WebLine - Math.Max(extra, 0)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            changed = true;
        }

        return changed ? string.Join('\n', lines) : null;
    }

    /// <summary>
    /// Whether a master playlist's subtitles get timed from 0: a stream cut in fragmented MP4, with a subtitle chosen (then
    /// Jellyfin starts the stream at 0, <c>-start_at_zero</c>, whether it copies or encodes the video; an encoded one
    /// started without keeps the file's own start, about 1.5 s), for someone in the list, of one of the plugin's titles.
    /// A subtitle chosen during playback counts: the web app then asks for a new master with it (measured).
    /// </summary>
    internal static bool MarksMaster(string? segmentContainer, string? subtitleIndex, bool listed, bool ours)
        => listed && ours
           && string.Equals(segmentContainer, "mp4", StringComparison.OrdinalIgnoreCase)
           && int.TryParse(subtitleIndex, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var index) && index >= 0;

    /// <summary>
    /// The time a piece of a stream's subtitles covers, or null for a whole file. Jellyfin's subtitle playlist asks for
    /// each piece with <c>CopyTimestamps=true</c>, so its cues carry the title's own times, and includes every cue that
    /// touches the piece (one running across two comes in both).
    /// </summary>
    internal static (TimeSpan From, TimeSpan To)? PieceWindow(Microsoft.AspNetCore.Http.IQueryCollection query)
        => string.Equals(query["CopyTimestamps"], "true", StringComparison.OrdinalIgnoreCase)
           && long.TryParse(query["StartPositionTicks"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var start)
           && long.TryParse(query["EndPositionTicks"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var end)
           && end > start
            ? (TimeSpan.FromTicks(start), TimeSpan.FromTicks(end))
            : null;

    /// <summary>The UTF-8 text with every <paramref name="from"/> replaced; null when there was none.</summary>
    internal static byte[]? Replace(byte[] body, string from, string to)
    {
        var text = System.Text.Encoding.UTF8.GetString(body);
        return text.Contains(from, StringComparison.Ordinal) ? System.Text.Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal)) : null;
    }

    /// <summary>Whether <paramref name="user"/> is in the list (names separated by <c>,</c> or <c>;</c>, any case), or the list has <see cref="Everyone"/>.</summary>
    internal static bool Includes(string? list, string? user)
        => (list ?? string.Empty)
            .Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(name => name == Everyone || string.Equals(name, user, StringComparison.OrdinalIgnoreCase));

    /// <summary>A title of the plugin's: whether it is the channel's item (not a library copy), and its length when known.</summary>
    internal sealed record OurTitle(bool InChannel, long? RunTimeTicks);

    /// <summary>
    /// The plugin's movie or episode this is, or null: a copy in one of its libraries (not live TV), or the channel's own
    /// item -- found by search when it is in no library, and played as the channel resolves it from the portal. A channel
    /// item's length is the portal's, or the one learned the last time it played: Jellyfin can't cut subtitles into the
    /// stream without one, so the first play of a title the portal gives no length for keeps the separate file. Its
    /// subtitles are always text files the plugin downloads (<c>SubtitleFileCache</c>).
    /// </summary>
    private OurTitle? Title(BaseItem item, PluginConfiguration config)
    {
        if (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path))
        {
            return FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path) ? null : new OurTitle(false, item.RunTimeTicks);
        }

        // The channel's id is checked, not SourceType: on a video that asks Live TV whether it's recording.
        // Only when titles play from the portal: an IPTV source carries its own subtitles, inside the file.
        if (!item.ChannelId.Equals(Channels.FeaturedSortFilter.ChannelId(_library))
            || Configuration.PlaybackSourceModeExtensions.PlaybackSourceMode(config) != Configuration.PlaybackSourceMode.PortalOnly
            || ContentId(item.ExternalId) is not { } contentId)
        {
            return null;
        }

        return new OurTitle(true, item.RunTimeTicks is > 0 ? item.RunTimeTicks : _runtimes.TryGet(contentId, out var known) ? known.Ticks : null);
    }

    /// <summary>The portal content a channel item plays (a movie's id, an episode's own id); null for anything else (folders, live channels, IPTV).</summary>
    internal static string? ContentId(string? externalId)
        => Catalog.VodItemId.TryParse(externalId, out var id)
            ? id.Kind switch
            {
                Catalog.VodItemKind.Movie => id.Primary,
                Catalog.VodItemKind.Episode => id.Secondary,
                _ => null,
            }
            : null;

    /// <summary>
    /// Whether the app shows subtitles that come inside the stream. A TV app on a browser engine (LG webOS, Samsung
    /// Tizen) plays the stream with the TV's own player, which never asks for the playlist's subtitle track (measured
    /// 2026-12-30 on an LG: the master playlist listed it, and no subtitle playlist or piece was ever requested, so the
    /// chosen subtitles never showed). Those TVs keep their subtitles as files of their own: the web client draws them,
    /// and with <c>TvSafePlayback</c> on their video is encoded (<see cref="TvPlaybackFilter"/>), so its parts start where
    /// the app expects.
    /// The Roku app shows only the subtitle it adds itself from a subtitle's own address, never the stream's track
    /// (measured 2026-12-31: it fetched the stream's pieces, and nothing showed), so it keeps its subtitles as files too.
    /// </summary>
    internal static bool TakesStreamSubtitles(string? client, string? device, string? userAgent)
        => !TvPlaybackFilter.IsBrowserTv(client, device, userAgent) && !IsRoku(client, userAgent);

    /// <summary>The Roku app: client "Jellyfin Roku", and a player that names itself Roku.</summary>
    internal static bool IsRoku(string? client, string? userAgent)
        => client?.Contains("Roku", StringComparison.OrdinalIgnoreCase) == true
           || userAgent?.StartsWith("Roku/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether the app plays what it can't play as it comes as HLS: only a playlist can carry a subtitle track.</summary>
    internal static bool PlaysAsHls(DeviceProfile profile)
    {
        var video = (profile.TranscodingProfiles ?? []).Where(t => t.Type == DlnaProfileType.Video).ToList();
        return video.Count > 0 && video.All(t => t.Protocol == Jellyfin.Data.Enums.MediaStreamProtocol.hls);
    }

    /// <summary>
    /// Whether a title's subtitles can go inside its stream: Jellyfin cuts them by the title's length, so it must know
    /// one, and every subtitle must be a text file of its own (what the plugin writes next to a title) -- one inside the
    /// video, or made of pictures, would be left without a profile.
    /// </summary>
    internal static bool Fits(long? runTimeTicks, IReadOnlyList<MediaBrowser.Model.Entities.MediaStream> streams)
    {
        var subtitles = streams.Where(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle).ToList();
        return runTimeTicks > 0 && subtitles.Count > 0 && subtitles.All(s => s.IsExternal && s.IsTextSubtitleStream);
    }

    /// <summary>
    /// The subtitle profiles with WebVTT inside the stream as the only way text subtitles are taken: first, with every
    /// profile that fetches a text subtitle as a file of its own dropped (Jellyfin takes the first profile that fits, and
    /// one for the subtitle's own format fits before any that needs it converted). Picture subtitles keep their profiles.
    /// </summary>
    internal static SubtitleProfile[] InStream(IReadOnlyList<SubtitleProfile>? profiles)
    {
        var result = new List<SubtitleProfile> { new() { Format = "vtt", Method = SubtitleDeliveryMethod.Hls } };
        foreach (var profile in profiles ?? [])
        {
            var text = (profile.Format ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(MediaBrowser.Model.Entities.MediaStream.IsTextFormat);
            if (text && profile.Method is SubtitleDeliveryMethod.External or SubtitleDeliveryMethod.Hls)
            {
                continue;
            }

            result.Add(profile);
        }

        return result.ToArray();
    }
}
