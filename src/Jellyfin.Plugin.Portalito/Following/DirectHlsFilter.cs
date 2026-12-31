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
    private readonly IMediaSourceManager? _mediaSources;

    public DirectHlsFilter(ILibraryManager library, IUserManager users, IApplicationPaths paths, KeyframeIndexes keyframes, IPortalitoServicesProvider services, ILogger<DirectHlsFilter> logger, IMediaSourceManager? mediaSources = null)
    {
        _mediaSources = mediaSources;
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

        // Or a title for another app, for whoever is in KeyframeHlsUsers: decided on Jellyfin's answer. With its keyframes
        // read, its subtitles stay files of their own (StreamSubtitlesFilter leaves the profile alone): on the playlist the
        // app's clock is the picture's, so they are in step, and an app that can't pick subtitles sent in the stream
        // (Roku) keeps them.
        // Only when the takeover is expected (indexed, the first sound track asked for): a refused one leaves the
        // subtitles to StreamSubtitlesFilter (in the stream, or files of their own for apps that can't show those).
        var other = target is null && channel is null ? OtherAppTarget(context) : null;
        if (other is { } indexed && _keyframes.Get(indexed.ContentId) is not null && TakeoverExpected(context, indexed.ItemId))
        {
            context.HttpContext.Items[Marker] = true;
        }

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

        if (other is { } app)
        {
            await OtherAppAsync(context, answer.MediaSources[0], app, publicBase).ConfigureAwait(false);
            return;
        }

        if (target is not { } chosen)
        {
            return;
        }

        var source = answer.MediaSources[0];
        if (!FirstAudioAsked(RequestedAudio(context.ActionArguments) ?? source.DefaultAudioStreamIndex, source.MediaStreams))
        {
            // Jellyfin's own stream, as planned with the app's own profile (the Marker kept the subtitles files of their own).
            _logger.LogInformation("Playback: {Item} for {User} is served by the server with its subtitles as files (a sound track other than the first, or the person's default)", chosen.Name, chosen.User);
            return;
        }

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

        // Wholphin turns on the track asked for itself, and on the playlist it couldn't turn on a sound track other than
        // the file's first (2026-12-25: English, the third, on a title with two Spanish ones): each time it gave up after
        // a second and asked again with direct play off -- its fallback. Then Jellyfin copies the title, and the
        // subtitles stay files of their own (StreamSubtitlesFilter stands aside, see Marker): sent inside that stream,
        // Wholphin often never turned them on (five resumes, none fetched them), while a file it turns on and checks.
        // The sound track is weighed on Jellyfin's answer (OnActionExecutionAsync), whose source has the tracks.
        if (RefusesDirectPlay(context.ActionArguments))
        {
            context.HttpContext.Items[Marker] = true;
            _logger.LogInformation("Playback: {Item} for {User} is served by the server with its subtitles as files (the app asked again without direct play)", item.Name, user.Username);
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
            context.HttpContext.Items[Marker] = true; // served by the server: subtitles as files, as above
            _logger.LogInformation("Playback: {Item} for {User} is served by the server this time, with its subtitles as files; its keyframes are being indexed", item.Name, user.Username);
            return null;
        }

        return (ids.ContentId, ids.SeriesId, item.Name, user.Username);
    }

    /// <summary>
    /// A Portalito title played in another app (<see cref="IsOtherApp"/>) by someone in <c>KeyframeHlsUsers</c>, or null. Whether it
    /// gets the keyframe-cut playlist is decided on Jellyfin's answer (<see cref="OtherAppAsync"/>).
    /// </summary>
    private (Guid ItemId, string ContentId, string SeriesId, string Name, string User)? OtherAppTarget(ActionExecutingContext context)
    {
        if (!FollowPlaybackFilter.IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            || Plugin.Instance?.Configuration is not { } config
            || string.IsNullOrWhiteSpace(config.KeyframeHlsUsers)
            || !IsOtherApp(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value, context.HttpContext.User.FindFirst("Jellyfin-Device")?.Value, context.HttpContext.Request.Headers.UserAgent.ToString())
            || RefusesDirectPlay(context.ActionArguments) // the app retrying after its player failed: Jellyfin's own copy
            || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid itemId
            || FollowPlaybackFilter.Caller(context, _users) is not User user
            || !StreamSubtitlesFilter.Includes(config.KeyframeHlsUsers, user.Username)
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

        return (itemId, ids.ContentId, ids.SeriesId, item.Name, user.Username);
    }

    /// <summary>
    /// Whether the app is one the keyframe playlist is handed to as its transcoding address: not Wholphin (it has its own
    /// direct play), and not a browser player -- the web app, Jellyfin Media Player, the LG and Samsung TV apps -- whose HLS
    /// players haven't been tried with it (they get the title encoded to H.264 anyway, <see cref="TvPlaybackFilter"/>,
    /// except the web without the server's hardware encoder).
    /// </summary>
    internal static bool IsOtherApp(string? client, string? device, string? userAgent)
        => OtherApps.Contains(client ?? string.Empty, StringComparer.OrdinalIgnoreCase)
           && !TvPlaybackFilter.IsBrowserTv(client, device, userAgent);

    /// <summary>
    /// The apps that get it: their own players read the playlist's <c>.ts</c> parts (Media3 on Android; Roku's player,
    /// to be tried). iOS apps copy into fMP4 and never qualify; the rest are untried.
    /// </summary>
    internal static readonly string[] OtherApps = ["Jellyfin for Android TV", "Jellyfin for Android", "Jellyfin Roku"];

    /// <summary>
    /// Whether the takeover is expected before Jellyfin answers, so that subtitles-in-the-stream may stand aside: the
    /// sound track that will play is the file's first (the one asked for, or else the one Jellyfin picks by the person's
    /// language), and the app's HLS profile takes its channels unmixed. Anything unsure is no: the subtitles then go in the
    /// stream, as before.
    /// </summary>
    private bool TakeoverExpected(ActionExecutingContext context, Guid itemId)
    {
        try
        {
            if (_library.GetItemById(itemId) is not BaseItem item
                || item.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio) is not { } first)
            {
                return false;
            }

            // Jellyfin honours a track asked for only with the source named; otherwise it picks by the person's language.
            var requested = Argument(context.ActionArguments, "mediaSourceId", "MediaSourceId") is string { Length: > 0 } ? RequestedAudio(context.ActionArguments) : null;
            if (requested is null && _mediaSources is not null && FollowPlaybackFilter.Caller(context, _users) is User user)
            {
                requested = _mediaSources.GetStaticMediaSources(item, false, user).FirstOrDefault()?.DefaultAudioStreamIndex;
            }

            var dto = context.ActionArguments.TryGetValue("playbackInfoDto", out var body) ? body : null;
            var profile = dto?.GetType().GetProperty("DeviceProfile")?.GetValue(dto) as MediaBrowser.Model.Dlna.DeviceProfile;
            // Every HLS video profile Jellyfin may pick, and the request's own channel limit.
            var limits = (profile?.TranscodingProfiles ?? [])
                .Where(t => t.Type == MediaBrowser.Model.Dlna.DlnaProfileType.Video && t.Protocol == Jellyfin.Data.Enums.MediaStreamProtocol.hls)
                .Select(t => t.MaxAudioChannels)
                .Append(Argument(context.ActionArguments, "maxAudioChannels", "MaxAudioChannels")?.ToString());
            return AsksFirstTrack(requested, [first]) && limits.All(limit => FitsChannels(limit, first.Channels));
        }
#pragma warning disable CA1031 // only a prediction: when unsure, the subtitles go in the stream as before
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>Whether a sound track of <paramref name="channels"/> fits an HLS profile's channel limit unmixed.</summary>
    internal static bool FitsChannels(string? limit, int? channels)
        => !int.TryParse(limit, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var max)
           || (channels is > 0 and var had && had <= max);

    /// <summary>A request value: the query's <paramref name="query"/> argument, else the body's <paramref name="property"/>.</summary>
    internal static object? Argument(IDictionary<string, object?> arguments, string query, string property)
    {
        if (arguments.TryGetValue(query, out var fromQuery) && fromQuery is not null)
        {
            return fromQuery;
        }

        try
        {
            return arguments.TryGetValue("playbackInfoDto", out var dto) && dto is not null
                ? dto.GetType().GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(dto)
                : null;
        }
        catch (Exception e) when (e is System.Reflection.AmbiguousMatchException or System.Reflection.TargetException or MethodAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="requested"/> is none in particular or the first sound track of <paramref name="streams"/>.</summary>
    internal static bool FirstAudioAsked(int? requested, IEnumerable<MediaBrowser.Model.Entities.MediaStream>? streams)
        => requested is not { } index
           || (streams ?? []).FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio) is not { } first
           || first.Index == index;

    /// <summary>The sound track the request asks for: the query's <c>audioStreamIndex</c> or the body's, or null.</summary>
    internal static int? RequestedAudio(IDictionary<string, object?> arguments)
    {
        if (arguments.TryGetValue("audioStreamIndex", out var query) && query is int fromQuery)
        {
            return fromQuery;
        }

        if (!arguments.TryGetValue("playbackInfoDto", out var dto) || dto is null)
        {
            return null;
        }

        try
        {
            return dto.GetType().GetProperty("AudioStreamIndex", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(dto) as int?;
        }
        catch (Exception e) when (e is System.Reflection.AmbiguousMatchException or System.Reflection.TargetException or MethodAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the request asks for the file's first sound track (or none in particular): the playlist's parts carry every
    /// track and the app plays the first. Unknown streams with a track asked for is no.
    /// </summary>
    internal static bool AsksFirstTrack(int? requested, IReadOnlyList<MediaBrowser.Model.Entities.MediaStream>? streams)
        => requested is not { } index
           || streams?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio) is { } first && first.Index == index;

    /// <summary>
    /// When Jellyfin's answer only copies the title into <c>.ts</c> HLS parts (<see cref="CopiesIntoTs"/>), its transcoding
    /// address becomes the keyframe-cut playlist -- the app plays it as it would Jellyfin's, and no ffmpeg runs. Jellyfin
    /// lists its copied parts as equal 6-second pieces while each starts on the next keyframe: after a jump the app's clock
    /// runs ahead of the picture, and subtitles from a file of their own come early. A title whose keyframes aren't read
    /// yet plays as before and starts the reading.
    /// </summary>
    private async Task OtherAppAsync(ActionExecutingContext context, MediaSourceInfo source, (Guid ItemId, string ContentId, string SeriesId, string Name, string User) app, string publicBase)
    {
        // Not indexed yet, the subtitles may have been put in the stream (StreamSubtitlesUsers): that alone doesn't stop the
        // reading, which is for the next play.
        var indexed = context.HttpContext.Items.ContainsKey(Marker);
        if (!CopiesIntoTs(source, out var why, subtitlesInStreamToo: !indexed))
        {
            _logger.LogDebug("Playback: {Item} for {User} plays as Jellyfin planned ({Why})", app.Name, app.User, why);
            return;
        }

        if (_keyframes.Get(app.ContentId) is { } index
            && await _keyframes.CurrentSizeAsync(app.ContentId, app.SeriesId, context.HttpContext.RequestAborted).ConfigureAwait(false) is { } size
            && size != index.Size)
        {
            _logger.LogInformation("Keyframes: {Item} is now a file of another length; its index is made again", app.Name);
            _keyframes.Drop(app.ContentId);
        }

        if (_keyframes.Get(app.ContentId) is null)
        {
            _keyframes.Ensure(app.ContentId, app.SeriesId);
            _logger.LogInformation("Playback: {Item} for {User} is copied by Jellyfin this time; its keyframes are being indexed", app.Name, app.User);
            return;
        }

        // Relative, as Jellyfin's own: the app puts the server's address in front. The playlist's parts carry the address
        // the app reached the server at (signed into it).
        var url = _services.Get().Signer.VodHlsUrl(publicBase, app.ContentId, app.SeriesId);
        source.TranscodingUrl = url[publicBase.Length..];
        SubtitlesAsFiles(source, app.ItemId, keepFiles: true);
        _logger.LogInformation("Playback: {Item} for {User} as its own playlist cut on its keyframes instead of Jellyfin's copy (no ffmpeg), at {Base}", app.Name, app.User, publicBase);
    }

    // Reasons that make Jellyfin encode the picture or the sound rather than copy them (EncodingHelper refuses a copy over
    // the same limits): the playlist would hand the app what it can't play.
    private const MediaBrowser.Model.Session.TranscodeReason EncodesAnyway =
        MediaBrowser.Model.Session.TranscodeReason.VideoProfileNotSupported | MediaBrowser.Model.Session.TranscodeReason.VideoRangeTypeNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.VideoLevelNotSupported | MediaBrowser.Model.Session.TranscodeReason.VideoResolutionNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.VideoBitDepthNotSupported | MediaBrowser.Model.Session.TranscodeReason.VideoFramerateNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.RefFramesNotSupported | MediaBrowser.Model.Session.TranscodeReason.AnamorphicVideoNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.InterlacedVideoNotSupported | MediaBrowser.Model.Session.TranscodeReason.VideoBitrateNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.UnknownVideoStreamInfo | MediaBrowser.Model.Session.TranscodeReason.AudioChannelsNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.AudioProfileNotSupported | MediaBrowser.Model.Session.TranscodeReason.AudioSampleRateNotSupported
        | MediaBrowser.Model.Session.TranscodeReason.AudioBitDepthNotSupported | MediaBrowser.Model.Session.TranscodeReason.AudioBitrateNotSupported;

    /// <summary>
    /// Whether Jellyfin's answer only copies the title's picture and sound into <c>.ts</c> HLS parts: its transcoding address
    /// asks for codecs the file already has, with no size, bitrate or format limit the file is over, the first sound track,
    /// and subtitles neither burned in nor sent in the stream. Anything else (an H.264 encode for the web or a TV, an fMP4
    /// copy for iOS, another sound track) plays as Jellyfin planned. <paramref name="why"/> says which, for the log.
    /// </summary>
    internal static bool CopiesIntoTs(MediaSourceInfo source, out string why, bool subtitlesInStreamToo = false)
    {
        bool No(string reason, out string said)
        {
            said = reason;
            return false;
        }

        if (!source.SupportsTranscoding || string.IsNullOrEmpty(source.TranscodingUrl))
        {
            return No("not a transcode", out why);
        }

        if (source.TranscodingSubProtocol != Jellyfin.Data.Enums.MediaStreamProtocol.hls || !string.Equals(source.TranscodingContainer, "ts", StringComparison.OrdinalIgnoreCase))
        {
            return No("not .ts HLS parts", out why);
        }

        if ((source.TranscodeReasons & EncodesAnyway) != 0)
        {
            return No("encoded: " + (source.TranscodeReasons & EncodesAnyway), out why);
        }

        var at = source.TranscodingUrl.IndexOf('?', StringComparison.Ordinal);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(at < 0 ? string.Empty : source.TranscodingUrl[at..]);
        string? Get(string name) => query.TryGetValue(name, out var v) ? v.ToString() : null;
        int? Number(string name) => int.TryParse(Get(name), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
        static bool Lists(string? list, string? codec)
            => !string.IsNullOrEmpty(codec) && (list ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).Contains(codec, StringComparer.OrdinalIgnoreCase);

        var streams = source.MediaStreams ?? [];
        if (streams.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video) is not { } video)
        {
            return No("picture not read yet", out why);
        }

        // Jellyfin writes the track it chose both as the answer's default and in the address: compared with the file's
        // first track, not with the default. Every track is in the file's parts; the app would play the first.
        var first = streams.Where(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio).Select(s => (int?)s.Index).FirstOrDefault();
        var wanted = Number("AudioStreamIndex") ?? source.DefaultAudioStreamIndex ?? first;
        if (wanted != first || (source.TranscodeReasons & MediaBrowser.Model.Session.TranscodeReason.SecondaryAudioNotSupported) != 0)
        {
            return No("another sound track", out why);
        }

        if (string.Equals(Get("allowVideoStreamCopy"), "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Get("allowAudioStreamCopy"), "false", StringComparison.OrdinalIgnoreCase))
        {
            return No("copy not allowed", out why);
        }

        if (!Lists(Get("VideoCodec"), video.Codec))
        {
            return No("picture encoded", out why);
        }

        if (streams.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio && s.Index == wanted) is { } audio)
        {
            // Jellyfin also refuses to copy sound over the app's channel or sample-rate limits (it mixes down 5.1 for an
            // app that asks for stereo), and when the file's channels aren't known.
            var channels = new[] { Number("TranscodingMaxAudioChannels"), Number("MaxAudioChannels"), Number(audio.Codec + "-audiochannels") }.Where(n => n is not null).Min();
            if (!Lists(Get("AudioCodec"), audio.Codec)
                || (channels is { } maxChannels && (audio.Channels is not > 0 || audio.Channels > maxChannels))
                || (Number("AudioSampleRate") is { } maxRate && (audio.SampleRate is not > 0 || audio.SampleRate > maxRate))
                || (Number("AudioBitrate") is { } maxAudioBitrate && audio.BitRate > maxAudioBitrate))
            {
                return No("sound encoded", out why);
            }
        }

        var inStream = string.Equals(Get("SubtitleMethod"), "Hls", StringComparison.OrdinalIgnoreCase) || string.Equals(Get("EnableSubtitlesInManifest"), "true", StringComparison.OrdinalIgnoreCase);
        if (Get("SubtitleMethod") is { } method && !string.Equals(method, "External", StringComparison.OrdinalIgnoreCase) && !string.Equals(method, "Drop", StringComparison.OrdinalIgnoreCase)
            && !(subtitlesInStreamToo && inStream))
        {
            return No("subtitles burned in or in the stream", out why);
        }

        if (inStream && !subtitlesInStreamToo)
        {
            return No("subtitles in the stream", out why);
        }

        // A limit the file's own value isn't known against makes Jellyfin encode too.
        if ((string.Equals(Get("RequireAvc"), "true", StringComparison.OrdinalIgnoreCase) && !string.Equals(video.Codec, "h264", StringComparison.OrdinalIgnoreCase))
            || (Number("MaxWidth") is { } maxWidth && (video.Width is not { } width || width > maxWidth))
            || (Number("MaxHeight") is { } maxHeight && (video.Height is not { } height || height > maxHeight))
            || (Number("VideoBitrate") is { } bitrate && (video.BitRate is not { } fileBitrate || fileBitrate > bitrate)))
        {
            return No("over the app's limits", out why);
        }

        why = "copied";
        return true;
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
    internal static void SubtitlesAsFiles(MediaSourceInfo source, Guid itemId, bool keepFiles = false)
    {
        foreach (var stream in source.MediaStreams ?? [])
        {
            if (stream.Type != MediaBrowser.Model.Entities.MediaStreamType.Subtitle || !stream.IsExternal || !stream.IsTextSubtitleStream
                || (keepFiles && stream.DeliveryMethod == MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External && !string.IsNullOrEmpty(stream.DeliveryUrl)))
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
