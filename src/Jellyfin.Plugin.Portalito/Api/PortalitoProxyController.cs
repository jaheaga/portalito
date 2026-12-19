using System.Globalization;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using Jellyfin.Plugin.Portalito.Xtream;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// The in-plugin proxy endpoints ffmpeg plays from. They are anonymous because ffmpeg cannot present a Jellyfin API key;
/// every URL is therefore signed and expiring (see <see cref="Proxy.ProxyUrlSigner"/>).
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Portalito")]
public class PortalitoProxyController : ControllerBase
{
    private const string MpegUrl = "application/vnd.apple.mpegurl";
    private const string MpegTs = "video/mp2t";

    private readonly IPortalitoServicesProvider _provider;
    private readonly ILogger<PortalitoProxyController> _logger;

    // Opening a VOD file slower than this is logged, to tell a slow portal or CDN from a slow player.
    private static readonly TimeSpan SlowVodOpen = TimeSpan.FromSeconds(3);

    private readonly Following.KeyframeIndexes? _keyframes;

    private readonly Cache.VodCacheStore? _vodCache;

    // Who is reading a portal title's file in this request, for the count of what is read from the CDN; null otherwise.
    private string? _cdnReader;

    private readonly MediaBrowser.Common.Configuration.IApplicationPaths? _paths;

    public PortalitoProxyController(IPortalitoServicesProvider provider, ILogger<PortalitoProxyController> logger, Following.KeyframeIndexes? keyframes = null, Cache.VodCacheStore? vodCache = null, MediaBrowser.Common.Configuration.IApplicationPaths? paths = null)
    {
        _paths = paths;
        _vodCache = vodCache;
        _keyframes = keyframes;
        _provider = provider;
        _logger = logger;
    }

    [HttpGet("live/{channel}.m3u8")]
    public Task<IActionResult> LivePlaylist(string channel, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () => _provider.Get().Signer.VerifyLivePlaylist(channel, e, s)
                ? ServeLivePlaylistAsync(channel, cancellationToken)
                : Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden)),
            cancellationToken);

    /// <summary>The same playlist as <see cref="LivePlaylist"/>, under the never-expiring signature the "En vivo" library .strm files carry.</summary>
    [HttpGet("tv/{channel}.m3u8")]
    public Task<IActionResult> LivePlay(string channel, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () => _provider.Get().Signer.VerifyLivePlay(channel, s)
                ? ServeLivePlaylistAsync(channel, cancellationToken)
                : Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden)),
            cancellationToken);

    private async Task<IActionResult> ServeLivePlaylistAsync(string channel, CancellationToken cancellationToken)
    {
        var services = _provider.Get();
        var playlist = await services.Proxy.GetLivePlaylistAsync(channel, cancellationToken).ConfigureAwait(false);
        if (playlist.Body is null)
        {
            // NoFreeIdentity is logged by the pool itself, with the channels holding every identity.
            if (playlist.NoFreeIdentity)
            {
                return StatusCode((int)playlist.Status);
            }

            // 409 = the shared license is playing on another device; distinct from a plain CDN failure so the
            // log says why a channel that worked yesterday won't start today.
            if (playlist.Status == System.Net.HttpStatusCode.Conflict)
            {
                _logger.LogWarning("live/{Channel}: license in use elsewhere (409); every CDN refused", channel);
                Live.LiveActivity.Add(Live.LiveActivityKind.Problem, channel, "licencia en uso en otro lado (409)");
            }
            else
            {
                _logger.LogWarning("live/{Channel}: no CDN served a playlist, answering {Status}", channel, (int)playlist.Status);
                Live.LiveActivity.Add(Live.LiveActivityKind.Problem, channel, $"ningún CDN dio la lista ({(int)playlist.Status})");
            }

            return StatusCode((int)playlist.Status);
        }

        Response.Headers.CacheControl = "no-store";
        return Content(playlist.Body, MpegUrl);
    }

    // ".ts" in the PATH: FFmpeg 7.1's HLS demuxer refuses segment URLs whose path has no media extension
    // ("... is not in allowed_segment_extensions", measured live 2026-09-23 with Jellyfin's ffmpeg 7.1.4),
    // and it checks the path, not the query string that carries the real upstream URL.
    [HttpGet("seg.ts")]
    public Task<IActionResult> Segment([FromQuery] string? c, [FromQuery] string? u, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                if (string.IsNullOrEmpty(c) || string.IsNullOrEmpty(u) || !services.Signer.VerifySegment(c, u, e, s))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!Uri.TryCreate(u, UriKind.Absolute, out var upstreamUri))
                {
                    return BadRequest();
                }

                var segment = await services.Proxy.FetchLiveSegmentAsync(c, upstreamUri, cancellationToken).ConfigureAwait(false);
                return await SendWholeSegmentAsync(segment, c, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    // The IPTV (Xtream) live equivalent of live/{channel}.m3u8: this panel (and most) serve live channels as HLS, not a
    // raw TS stream, so the segments must be rewritten through the proxy just like the portal's.
    [HttpGet("xlive/{id}.m3u8")]
    public Task<IActionResult> XtreamLivePlaylist(string id, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () => _provider.Get().Signer.VerifyXtreamLivePlaylist(id, e, s)
                ? ServeXtreamLivePlaylistAsync(id, cancellationToken)
                : Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden)),
            cancellationToken);

    /// <summary>The same playlist as <see cref="XtreamLivePlaylist"/>, under the never-expiring signature the IPTV "En vivo" library .strm files carry.</summary>
    [HttpGet("xtv/{id}.m3u8")]
    public Task<IActionResult> XtreamLivePlay(string id, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () => _provider.Get().Signer.VerifyXtreamLivePlay(id, s)
                ? ServeXtreamLivePlaylistAsync(id, cancellationToken)
                : Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden)),
            cancellationToken);

    /// <summary>
    /// The same playlist for an app that plays the channel itself (<see cref="Following.DirectHlsFilter"/>): its segments
    /// are at <paramref name="b"/>, the address the app reaches this server at, signed with the id.
    /// </summary>
    [HttpGet("xtvd/{id}.m3u8")]
    public Task<IActionResult> XtreamLiveDirect(string id, [FromQuery] string? b, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () => !string.IsNullOrEmpty(b) && _provider.Get().Signer.VerifyXtreamLiveDirect(id, b, s)
                ? ServeXtreamLivePlaylistAsync(id, cancellationToken, b)
                : Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden)),
            cancellationToken);

    private async Task<IActionResult> ServeXtreamLivePlaylistAsync(string id, CancellationToken cancellationToken, string? publicBase = null)
    {
        var services = _provider.Get();
        if (services.Xtream is not { } xtream)
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var streamId))
        {
            return BadRequest();
        }

        // .m3u8 first, then .ts (some panels only emit the playlist from the .ts path); one panel session per channel
        // for every viewer (see GetXtreamLivePlaylistAsync).
        // Keyed by the account's own address for the channel: another account's channel of the same id is another channel.
        var candidates = new[] { xtream.Client.LiveUrl(streamId, "m3u8"), xtream.Client.LiveUrl(streamId, "ts") };
        var playlist = await services.Proxy.GetXtreamLivePlaylistAsync(
            candidates[0].AbsoluteUri,
            candidates,
            // Mask the account credentials the panel embeds in each segment URL before signing it into the
            // served playlist; xseg.ts restores them server-side. Keeps credentials out of the m3u8 body.
            url => services.Signer.XtreamSegmentUrl(xtream.Client.MaskCredentials(url), Proxy.PortalitoProxyService.SegmentUrlValidity),
            cancellationToken,
            why => _logger.LogInformation("xlive/{Id}: the IPTV server's session for this channel gave out ({Why}); starting a new one", id, why),
            // What xseg.ts asks for when a player follows the signed address: the fetch ahead is kept under the same.
            url => xtream.Client.RestoreCredentials(xtream.Client.MaskCredentials(url)),
            () => Backups(streamId, xtream.Client),
            source => Switched(id, source ?? id)).ConfigureAwait(false);
        if (playlist.Body is not null)
        {
            Response.Headers.CacheControl = "no-store";

            // The list is one for every viewer of the channel, written with this server's own address: an app outside
            // gets its segments at the address it reaches the server at.
            var body = publicBase is null
                ? playlist.Body
                : playlist.Body.Replace(ProxyUrlSigner.XtreamSegmentPrefix(services.Signer.BaseUrl), ProxyUrlSigner.XtreamSegmentPrefix(publicBase), StringComparison.Ordinal);
            return Content(body, MpegUrl);
        }

        var lastStatus = playlist.Status;
        _logger.LogWarning("xlive/{Id}: IPTV live playlist unavailable ({Why}), answering {Status}", id, playlist.Why ?? "no reason given", (int)lastStatus);
        Live.LiveActivity.Add(Live.LiveActivityKind.Problem, "x" + id, $"el panel IPTV no dio la lista ({(int)lastStatus}: {playlist.Why ?? "sin motivo"})");
        return StatusCode((int)lastStatus);
    }

    // The other feeds of the channel's broadcast in the "En vivo" folders, as panel addresses (Live.LiveThumbs.BackupStreams).
    // Read only when the channel's session stalls.
    private IReadOnlyList<(string Key, Uri Playlist)> Backups(int streamId, XtreamClient client)
    {
        if (_paths is null || Plugin.Instance?.Configuration is not { } config)
        {
            return Array.Empty<(string, Uri)>();
        }

        try
        {
            return Live.LiveThumbs.BackupStreams(
                    Recent.RecentLibraries.LiveRoot(config, _paths.DataPath),
                    streamId.ToString(CultureInfo.InvariantCulture),
                    Live.LiveCheckStore.HiddenIn(_paths.DataPath))
                .Select(b => (b.ToString(CultureInfo.InvariantCulture), client.LiveUrl(b, "m3u8")))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<(string, Uri)>();
        }
    }

    // Said in the log and the live activity: which feed a stalled channel went over to (the stream ids only).
    private void Switched(string id, string to)
    {
        Metrics.PortalitoMetrics.Count("portalito_live_stalls_total", ("to", to == id ? "own" : "backup"));
        _logger.LogInformation("xlive/{Id}: the channel stalled; now playing from {Source}", id, to == id ? "its own feed again" : "its backup feed " + to);
        Live.LiveActivity.Add(Live.LiveActivityKind.Smoothed, "x" + id, to == id ? "se trabó; vuelve a su propia señal" : "se trabó; pasa a la señal de respaldo x" + to);
    }

    // ".ts" in the PATH for the same ffmpeg segment-extension reason as seg.ts. The real segment URL is in `u`, signed.
    [HttpGet("xseg.ts")]
    public Task<IActionResult> XtreamSegment([FromQuery] string? u, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                if (string.IsNullOrEmpty(u) || services.Xtream is not { } xtream || !services.Signer.VerifyXtreamSegment(u, e, s))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

                // The signed `u` carries the credential placeholder (see XtreamLivePlaylist); restore the account's
                // user/pass server-side before fetching, so they were never in the playlist the client received.
                if (!Uri.TryCreate(xtream.Client.RestoreCredentials(u), UriKind.Absolute, out var upstreamUri))
                {
                    return BadRequest();
                }

                // Whole, and once for every viewer of the channel (see GetXtreamSegmentAsync); as it comes when it is too
                // big for that or has no end.
                if (await services.Proxy.GetXtreamSegmentAsync(upstreamUri, cancellationToken).ConfigureAwait(false) is { } segment)
                {
                    return await SendWholeSegmentAsync(segment, "IPTV", cancellationToken).ConfigureAwait(false);
                }

                var upstream = await services.Proxy.OpenDirectAsync(upstreamUri, HttpMethod.Get, null, null, cancellationToken).ConfigureAwait(false);
                return await RelayAsync(upstream, MpegTs, forwardRangeHeaders: false, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    [HttpGet("vod/{contentId}")]
    [HttpHead("vod/{contentId}")]
    public Task<IActionResult> Vod(string contentId, [FromQuery] string? series, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                var seriesId = series ?? string.Empty;
                return services.Signer.VerifyVod(contentId, seriesId, e, s)
                    ? await RelayVodAsync(services, contentId, seriesId, cancellationToken).ConfigureAwait(false)
                    : StatusCode(StatusCodes.Status403Forbidden);
            },
            cancellationToken);

    /// <summary>The same stream as <see cref="Vod"/>, under the never-expiring signature the "Siguiendo" .strm files carry.</summary>
    [HttpGet("play/{contentId}")]
    [HttpHead("play/{contentId}")]
    public Task<IActionResult> Play(string contentId, [FromQuery] string? series, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                var seriesId = series ?? string.Empty;
                return services.Signer.VerifyPlay(contentId, seriesId, s)
                    ? await RelayVodAsync(services, contentId, seriesId, cancellationToken).ConfigureAwait(false)
                    : StatusCode(StatusCodes.Status403Forbidden);
            },
            cancellationToken);

    /// <summary>A title's own HLS playlist, cut on its keyframes (<c>DirectHlsUsers</c>); 404 until its index is built.</summary>
    [HttpGet("vodhls/{contentId}.m3u8")]
    public Task<IActionResult> VodHls(string contentId, [FromQuery] string? series, [FromQuery] string? b, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () =>
            {
                var services = _provider.Get();
                var seriesId = series ?? string.Empty;
                if (string.IsNullOrEmpty(b) || !services.Signer.VerifyVodHls(contentId, seriesId, b, s))
                {
                    return Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden));
                }

                if (_keyframes?.Get(contentId) is not { Usable: true } index)
                {
                    return Task.FromResult<IActionResult>(NotFound());
                }

                Response.Headers.CacheControl = "no-store";
                return Task.FromResult<IActionResult>(Content(index.Playlist(services.Signer.VodPartsUrl(b, contentId, seriesId)), MpegUrl));
            },
            cancellationToken);

    /// <summary>The title's file for its playlist's parts (byte ranges), relayed like <see cref="Play"/>.</summary>
    [HttpGet("vodts/{contentId}.ts")]
    [HttpHead("vodts/{contentId}.ts")]
    public Task<IActionResult> VodParts(string contentId, [FromQuery] string? series, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                var seriesId = series ?? string.Empty;
                return services.Signer.VerifyVodParts(contentId, seriesId, s)
                    ? await RelayVodAsync(services, contentId, seriesId, cancellationToken, MpegTs).ConfigureAwait(false)
                    : StatusCode(StatusCodes.Status403Forbidden);
            },
            cancellationToken);

    private async Task<IActionResult> RelayVodAsync(PortalitoServices services, string contentId, string seriesId, CancellationToken cancellationToken, string contentType = "video/mp4")
    {
        var reader = Portal.PortalMeter.Reader(Request.Headers.UserAgent.ToString());
        if (_vodCache?.Find(contentId) is { } kept)
        {
            Portal.PortalMeter.Add(Portal.PortalMeter.DiskRequests, reader);
            // The whole file is on this server's disk: no portal, no CDN. Ranges (seeking, the HLS parts) are served by
            // the framework; the type is the CDN's own for these files. ffmpeg reads in bursts and stops for minutes:
            // Kestrel's minimum send rate would cut the file short (see RelayAsync).
            if (HttpContext.Features.Get<IHttpMinResponseDataRateFeature>() is { } minRate)
            {
                minRate.MinDataRate = null;
            }

            return PhysicalFile(kept.Path, kept.Container == "mp4" ? "video/mp4" : MpegTs, enableRangeProcessing: true);
        }

        _cdnReader = reader;
        var method = HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var upstream = await services.Proxy.OpenVodAsync(
            contentId,
            seriesId,
            method,
            Request.Headers.Range.ToString(),
            Request.Headers.IfRange.ToString(),
            cancellationToken,
            reader).ConfigureAwait(false);
        var waited = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (waited >= SlowVodOpen)
        {
            // Resolving with the portal plus the CDN's answer: what a player waits for before the first byte.
            _logger.LogInformation("vod/{Content}: the portal and CDN took {Seconds:0.0} s to start sending", contentId, waited.TotalSeconds);
        }

        return await RelayAsync(
            upstream,
            contentType,
            forwardRangeHeaders: true,
            cancellationToken,
            (range, ct) => services.Proxy.OpenVodAsync(contentId, seriesId, HttpMethod.Get, range, null, ct, reader)).ConfigureAwait(false);
    }

    // The container extension is in the PATH (xvod/{id}.{ext}) so ffmpeg can detect the format; the kind, expiry and
    // signature are query params. The id/ext in the path are what's signed, together with the kind.
    [HttpGet("xvod/{id}.{ext}")]
    [HttpHead("xvod/{id}.{ext}")]
    public Task<IActionResult> Xtream(string id, string ext, [FromQuery] string? k, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                var kind = k ?? string.Empty;
                if (services.Xtream is not { } xtream || !services.Signer.VerifyXtream(kind, id, ext, e, s))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!TryXtreamUpstream(xtream.Client, kind, id, ext, out var upstreamUri))
                {
                    return BadRequest();
                }

                var method = HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get;
                var upstream = await services.Proxy.OpenDirectAsync(
                    upstreamUri,
                    method,
                    Request.Headers.Range.ToString(),
                    Request.Headers.IfRange.ToString(),
                    cancellationToken).ConfigureAwait(false);
                return await RelayAsync(
                    upstream,
                    "video/mp4",
                    forwardRangeHeaders: true,
                    cancellationToken,
                    (range, ct) => services.Proxy.OpenDirectAsync(upstreamUri, HttpMethod.Get, range, null, ct)).ConfigureAwait(false);
            },
            cancellationToken);

    private static bool TryXtreamUpstream(XtreamClient client, string kind, string id, string ext, out Uri upstream)
    {
        upstream = null!;
        try
        {
            upstream = kind switch
            {
                "movie" when int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var streamId) => client.MovieUrl(streamId, ext),
                "series" => client.SeriesEpisodeUrl(id, ext),
                "live" when int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var liveId) => client.LiveUrl(liveId, ext),
                _ => throw new ArgumentException($"Unknown Xtream kind '{kind}'."),
            };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or XtreamException)
        {
            return false;
        }
    }

    [HttpGet("img")]
    public Task<IActionResult> Image([FromQuery] string? u, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            async () =>
            {
                var services = _provider.Get();
                if (string.IsNullOrEmpty(u) || !services.Signer.VerifyImage(u, e, s))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

                if (!Uri.TryCreate(u, UriKind.Absolute, out var upstreamUri))
                {
                    return BadRequest();
                }

                var upstream = await services.Proxy.OpenImageAsync(upstreamUri, cancellationToken).ConfigureAwait(false);
                return await RelayImageAsync(upstream, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Echoes a signed nonce, for the config page's connection test (see <see cref="Proxy.ProxyUrlSigner.PingUrl"/>).</summary>
    [HttpGet("ping")]
    public Task<IActionResult> Ping([FromQuery] string? n, [FromQuery] long e, [FromQuery] string? s, CancellationToken cancellationToken)
        => Guard(
            () =>
            {
                var services = _provider.Get();
                IActionResult result = string.IsNullOrEmpty(n) || !services.Signer.VerifyPing(n, e, s)
                    ? StatusCode(StatusCodes.Status403Forbidden)
                    : Content(n, "text/plain");
                return Task.FromResult(result);
            },
            cancellationToken);

    // Separate from RelayAsync: images need their Content-Type normalized (the CDN's "image/jpg" breaks
    // Jellyfin's own image cache/converter -- see ProxyUrlSigner.ImageUrl), not forwarded verbatim like video's is.
    /// <summary>The largest poster relayed; anything bigger isn't a poster (an HTML error page, a misnamed file).</summary>
    internal const long MaxImageBytes = 10 * 1024 * 1024;

    private async Task<IActionResult> RelayImageAsync(HttpResponseMessage upstream, CancellationToken cancellationToken)
    {
        Response.RegisterForDispose(upstream);
        if (upstream.Content.Headers.ContentLength > MaxImageBytes)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        Response.StatusCode = (int)upstream.StatusCode;

        if (Proxy.ImageTypes.Normalize(upstream.Content.Headers.ContentType?.MediaType) is not { } contentType)
        {
            // Missing or vague ("image/*"): buffer the (small) poster -- bounded -- and tell its type from its first bytes.
            var bytes = await ReadBoundedAsync(upstream.Content, MaxImageBytes, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return new EmptyResult();
            }

            Response.ContentType = Proxy.ImageTypes.Sniff(bytes);
            Response.ContentLength = bytes.Length;
            await Response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return new EmptyResult();
        }

        Response.ContentType = contentType;
        if (upstream.Content.Headers.ContentLength is { } length)
        {
            // Length known and already checked <= MaxImageBytes above: safe to stream straight through.
            Response.ContentLength = length;
            await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await body.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
            return new EmptyResult();
        }

        // No declared length (e.g. chunked): buffer with the same cap as the unknown-type path, so an oversized body
        // is a clean 502 rather than an unbounded stream to the client.
        var buffered = await ReadBoundedAsync(upstream.Content, MaxImageBytes, cancellationToken).ConfigureAwait(false);
        if (buffered is null)
        {
            Response.StatusCode = StatusCodes.Status502BadGateway;
            return new EmptyResult();
        }

        Response.ContentLength = buffered.Length;
        await Response.Body.WriteAsync(buffered, cancellationToken).ConfigureAwait(false);
        return new EmptyResult();
    }

    /// <summary>The body, or null when it's longer than <paramref name="limit"/> bytes.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        await using var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Marks a request whose body has begun streaming (its status can't change any more).</summary>
    private const string StreamingKey = "portalito-streaming";

    /// <summary>Whether the response is under way: Kestrel says so, or bytes of the body were already sent.</summary>
    private bool Started => Response.HasStarted || HttpContext.Items.ContainsKey(StreamingKey);

    /// <summary>How many times a video's upstream connection is reopened when it breaks mid-stream.</summary>
    internal const int MaxResumes = 3;

    /// <summary>
    /// Sends a live segment read whole (<see cref="PortalitoProxyService.FetchWholeSegmentAsync"/>) with its exact length,
    /// or its upstream status with no body. Says so in the log when the CDN broke off and the segment had to be fetched
    /// again, since that used to reach the player as a stutter.
    /// </summary>
    private async Task<IActionResult> SendWholeSegmentAsync(WholeSegment segment, string channel, CancellationToken cancellationToken)
    {
        if (segment.Body is null && segment.Problem is not null)
        {
            _logger.LogWarning("Live {Channel}: answering {Status} for a segment: {Problem}", channel, (int)segment.Status, segment.Problem);
            Live.LiveActivity.Add(Live.LiveActivityKind.Problem, channel, $"segmento fallido ({(int)segment.Status}: {segment.Problem})");
        }
        else if (segment.Refetches > 0)
        {
            _logger.LogInformation("Live {Channel}: the CDN broke off a segment {Count} time(s) ({Problem}); sent whole after fetching it again", channel, segment.Refetches, segment.Problem);
        }

        if (segment.Body is not { } body)
        {
            return StatusCode((int)segment.Status);
        }

        // ffmpeg reads a segment at its own pace; Kestrel's minimum data rate would cut a slow read short, which is the
        // short segment this whole fetch exists to avoid (see RelayAsync).
        if (HttpContext.Features.Get<IHttpMinResponseDataRateFeature>() is { } minRate)
        {
            minRate.MinDataRate = null;
        }

        Response.StatusCode = (int)segment.Status;
        Response.ContentType = MpegTs;
        Response.ContentLength = body.Length;
        HttpContext.Items[StreamingKey] = true;
        try
        {
            await Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The player hung up mid-write (a seek or a stop): the segment itself was fetched whole, nothing to report.
            _logger.LogDebug("Live {Channel}: the player went away while a segment was being sent", channel);
        }

        return new EmptyResult();
    }

    /// <param name="reopen">
    /// For a file (VOD): opens the same file again from a byte range (<c>bytes=N-M</c>), so a CDN connection that breaks
    /// mid-stream is picked up where it stopped instead of ending the player's stream early (ffmpeg takes a short read
    /// for the end of the file and playback just stops). Null for anything else.
    /// </param>
    private async Task<IActionResult> RelayAsync(HttpResponseMessage upstream, string contentType, bool forwardRangeHeaders, CancellationToken cancellationToken, Func<string, CancellationToken, Task<HttpResponseMessage>>? reopen = null)
    {
        // ffmpeg (transcoding, not just relaying) can read this response far slower and burstier than a plain
        // client -- Kestrel's default MinResponseDataRate (240 B/s, enforced per write, not averaged) silently
        // aborts a slow write and truncates the stream with no server-side exception. Measured live 2026-09-21:
        // VOD playback stopped cleanly (ffmpeg exit code 0, not a crash) at inconsistent, short points (49s once,
        // ~6 min another time), while a plain curl through this SAME proxy pulled the identical 976MB file
        // completely in 11s -- proving the proxy's own body copy and the CDN's file are both fine; only a slow
        // CONSUMER trips this. Safe to disable here: this endpoint only ever serves already-authenticated,
        // signed, short-lived URLs to ffmpeg itself, not arbitrary internet clients, so the slow-loris protection
        // this feature exists for doesn't apply.
        var minRate = HttpContext.Features.Get<IHttpMinResponseDataRateFeature>();
        if (minRate is not null)
        {
            minRate.MinDataRate = null;
        }

        Response.RegisterForDispose(upstream);
        Response.StatusCode = (int)upstream.StatusCode;

        var headers = upstream.Content.Headers;
        Response.ContentType = forwardRangeHeaders ? headers.ContentType?.ToString() ?? contentType : contentType;
        if (headers.ContentLength is { } length)
        {
            Response.ContentLength = length;
        }

        if (forwardRangeHeaders)
        {
            if (headers.ContentRange is { } contentRange)
            {
                Response.Headers.ContentRange = contentRange.ToString();
            }

            if (upstream.Headers.AcceptRanges.Count > 0)
            {
                Response.Headers.AcceptRanges = string.Join(", ", upstream.Headers.AcceptRanges);
            }

            // The validators a player needs to send a meaningful If-Range (which is forwarded upstream).
            if (upstream.Headers.ETag is { } etag)
            {
                Response.Headers.ETag = etag.ToString();
            }

            if (headers.LastModified is { } lastModified)
            {
                Response.Headers.LastModified = lastModified.ToString("R");
            }
        }

        if (!HttpMethods.IsHead(Request.Method))
        {
            await CopyResumingAsync(upstream, reopen, cancellationToken).ConfigureAwait(false);
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Copies the upstream body to the player. When reading from upstream fails part-way through a ranged-capable file
    /// (<paramref name="reopen"/> given, a 200 or 206 with a known extent), the rest is fetched again from the next byte
    /// -- up to <see cref="MaxResumes"/> times -- and the player never sees the break. A failure writing to the player
    /// (it went away) just ends the copy.
    /// </summary>
    private async Task CopyResumingAsync(HttpResponseMessage upstream, Func<string, CancellationToken, Task<HttpResponseMessage>>? reopen, CancellationToken cancellationToken)
    {
        var extent = Extent(upstream);
        var total = upstream.StatusCode == System.Net.HttpStatusCode.PartialContent ? upstream.Content.Headers.ContentRange?.Length : upstream.Content.Headers.ContentLength;
        var position = extent?.From ?? 0;
        var resumes = 0;
        var buffer = new byte[81920];
        var current = upstream;
        var body = await current.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (extent is { } done && position > done.To && IsUpstreamBreak(ex, cancellationToken))
                {
                    // Every byte was already sent; upstream just closed badly after the last one.
                    return;
                }
                catch (Exception ex) when (reopen is not null && extent is { } range && position <= range.To && resumes < MaxResumes
                                           && IsUpstreamBreak(ex, cancellationToken))
                {
                    resumes++;
                    _logger.LogInformation("{Path}: upstream broke at byte {Position} of {Total} ({Reason}); resuming ({Attempt}/{Max})", Request.Path, position, range.To + 1, ex.Message, resumes, MaxResumes);
                    var next = await reopen($"bytes={position}-{range.To}", cancellationToken).ConfigureAwait(false);
                    // The same file: the range asked for, out of the same total (a re-resolved session could point at
                    // another copy whose bytes don't line up).
                    var resumed = next.Content.Headers.ContentRange;
                    if (next.StatusCode != System.Net.HttpStatusCode.PartialContent || resumed?.From != position
                        || (total is { } size && resumed.Length is { } length && length != size))
                    {
                        next.Dispose();
                        _logger.LogWarning("{Path}: upstream wouldn't resume at byte {Position}; the stream ends early", Request.Path, position);
                        throw;
                    }

                    await body.DisposeAsync().ConfigureAwait(false);
                    Response.RegisterForDispose(next);
                    current = next;
                    body = await current.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (read == 0)
                {
                    return;
                }

                HttpContext.Items[StreamingKey] = true;
                await Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                position += read;
                if (_cdnReader is not null)
                {
                    Portal.PortalMeter.AddCdnBytes(_cdnReader, read);
                }
            }
        }
        finally
        {
            await body.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The absolute byte range a response carries: its Content-Range, or the whole file for a plain 200 with a length.</summary>
    internal static (long From, long To)? Extent(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent && headers.ContentRange is { From: { } from, To: { } to })
        {
            return (from, to);
        }

        return response.StatusCode == System.Net.HttpStatusCode.OK && headers.ContentLength is > 0 and var length
            ? (0, length - 1)
            : null;
    }

    /// <summary>Whether a read failed because the upstream connection broke (not because the player went away).</summary>
    internal static bool IsUpstreamBreak(Exception ex, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
           && ex is HttpRequestException or IOException or OperationCanceledException;

    // Maps failures to gateway-style statuses. Once the body has started streaming the status can no longer change, so
    // those exceptions propagate and Kestrel aborts the connection.
    private async Task<IActionResult> Guard(Func<Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        // The player closed the connection (ffprobe reading just the start, a seek, a stop): nothing went wrong, and the
        // exception would only reach Jellyfin's middleware as "the response has already started" noise.
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is OperationCanceledException or IOException or HttpRequestException)
        {
            _logger.LogDebug("{Path}: the player closed the connection", Request.Path);
            return new EmptyResult();
        }
        // Every failure is logged with its reason: ffmpeg only ever reports the bare status, which is all the
        // server log had to go on when live playback broke (a 503 with the portal's reason nowhere to be seen).
        catch (ArgumentException ex) when (!Started)
        {
            _logger.LogWarning("{Path}: bad request ({Reason})", Request.Path, ex.Message);
            return Failed(StatusCodes.Status400BadRequest);
        }
        catch (PortalException ex) when (!Started)
        {
            _logger.LogWarning("{Path}: portal failure, answering 503 ({Reason})", Request.Path, ex.Message);
            return Failed(StatusCodes.Status503ServiceUnavailable);
        }
        // HttpIOException ("the response ended prematurely") is an IOException: upstream failing before the first byte.
        catch (Exception ex) when (!Started && ex is HttpRequestException or IOException)
        {
            _logger.LogWarning("{Path}: upstream unreachable, answering 502 ({Reason})", Request.Path, ex.Message);
            return Failed(StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!Started)
        {
            _logger.LogWarning("{Path}: upstream timed out, answering 504", Request.Path);
            return Failed(StatusCodes.Status504GatewayTimeout);
        }
        // Upstream broke after the stream had started and couldn't be resumed: the connection is aborted (so the player
        // sees an error, not a clean end), with the reason logged once here.
        catch (Exception ex) when (Started && ex is IOException or HttpRequestException or OperationCanceledException)
        {
            _logger.LogWarning("{Path}: upstream broke mid-stream ({Reason}); aborting the player's connection", Request.Path, ex.Message);
            HttpContext.Abort();
            return new EmptyResult();
        }
    }

    /// <summary>
    /// An error status, without the upstream's length/range headers a relay may already have copied (Kestrel would
    /// reset the connection over a Content-Length the error body doesn't have).
    /// </summary>
    private IActionResult Failed(int status)
    {
        Response.Headers.ContentRange = default;
        Response.Headers.AcceptRanges = default;
        Response.Headers.ETag = default;
        Response.Headers.LastModified = default;
        Response.ContentLength = null;
        return StatusCode(status);
    }
}
