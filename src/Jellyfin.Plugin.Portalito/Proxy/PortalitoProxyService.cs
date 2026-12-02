using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Crypto;
using Jellyfin.Plugin.Portalito.Portal;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>Identity headers the CDN expects alongside Content-Auth / Content-License.</summary>
public sealed record ProxyIdentity(string AppId, string AppVersion, string UserAgent);

public sealed record PlaylistResult(HttpStatusCode Status, string? Body);

/// <summary>
/// The re-signing proxy logic (port of reference/live_cfl.py, plus single-file VOD forwarding), independent of ASP.NET so
/// it can be unit-tested with a fake upstream. Live playlist and every segment get a fresh Content-Auth per request.
/// </summary>
public sealed partial class PortalitoProxyService
{
    /// <summary>How long a rewritten segment URL stays valid. Live segments expire upstream within seconds anyway.</summary>
    public static readonly TimeSpan SegmentUrlValidity = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long one CDN gets to serve the live playlist (a few KB) before the next CDN is tried. The shared client has
    /// no overall timeout (it streams whole VOD files), so without this a CDN that accepts the connection and then
    /// stalls would hold the player until it gave up.
    /// </summary>
    public static readonly TimeSpan PlaylistTimeout = TimeSpan.FromSeconds(10);

    // Sent when fetching a poster/logo (see OpenImageAsync). Named, not a portal/service identity: it goes to third
    // parties such as Wikimedia Commons, which rejects requests that set no User-Agent.
    private const string ImageUserAgent = "Portalito/1.0 (Jellyfin plugin)";

    // The player asks for the live edge segment just before the CDN publishes it, so a first 404/5xx is normal and
    // clears on a quick retry (the reference client: 3 attempts ~800ms apart).
    private const int SegmentAttempts = 3;
    private static readonly TimeSpan SegmentRetryDelay = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// How long an upstream request may take to answer with headers before it counts as failed (and its retry, if any,
    /// runs). The shared client has no overall timeout -- it streams whole VOD files -- so a CDN that accepted the
    /// connection and then stalled used to hold the request until the player gave up.
    /// </summary>
    public static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// After a live playlist answered 409 (the shared license is playing on another device), how long re-resolving is
    /// skipped: ffmpeg reloads the playlist every few seconds, and each re-resolve is two portal calls and a new license
    /// that can bounce the stream between the two devices.
    /// </summary>
    public static readonly TimeSpan ConflictBackoff = TimeSpan.FromSeconds(30);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _conflictUntil = new(StringComparer.Ordinal);

    // Remembers, per channel, which CDN last served a good playlist, so failover starts from it next time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastGoodCdn = new(StringComparer.Ordinal);

    /// <summary>How many hosts that served an image are remembered per image store, and so tried when a poster's host is gone.</summary>
    internal const int ImageHostsRemembered = 3;

    // Hosts that recently served an image, per image store (a URL's first path segment), newest first. The portal's
    // JSON names several CDN hosts for one image store and retires them without notice: a retired host no longer
    // resolves at all, while the same path still serves from the hosts that are alive.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> _goodImageHosts = new(StringComparer.Ordinal);

    private readonly HttpClient _http;
    private readonly IStreamResolver _resolver;
    private readonly ProxyUrlSigner _signer;
    private readonly IContentAuthSigner _contentAuth;
    private readonly ProxyIdentity _identity;
    private readonly TimeProvider _clock;
    private readonly StreamSessionCache<LiveStream> _live;
    private readonly StreamSessionCache<VodStream> _vod;

    public PortalitoProxyService(
        HttpClient http,
        IStreamResolver resolver,
        ProxyUrlSigner signer,
        IContentAuthSigner contentAuth,
        ProxyIdentity identity,
        TimeProvider clock)
    {
        _http = http;
        _resolver = resolver;
        _signer = signer;
        _contentAuth = contentAuth;
        _identity = identity;
        _clock = clock;
        var margin = TimeSpan.FromMinutes(5);
        var maxAge = TimeSpan.FromHours(2);
        _live = new StreamSessionCache<LiveStream>(clock, s => s.ExpiresAt, margin, maxAge);
        _vod = new StreamSessionCache<VodStream>(clock, s => s.ExpiresAt, margin, maxAge);
    }

    /// <summary>
    /// Fetches the live playlist with a signed Content-Auth and rewrites its segments to the local proxy. Fails over
    /// through every CDN the portal returned (starting from the one that last worked): a non-200, a 200 whose body
    /// isn't an <c>#EXTM3U</c> playlist (a Cloudflare error page counts as failed), or a CDN that can't be reached or
    /// doesn't answer within <see cref="PlaylistTimeout"/> moves to the next CDN. A rejected signature (401/403) or a
    /// 409 "license in use elsewhere" re-resolves the session once before giving up.
    /// </summary>
    public async Task<PlaylistResult> GetLivePlaylistAsync(string channel, CancellationToken cancellationToken)
    {
        RequireSafeId(channel);

        for (var round = 0; round < 2; round++)
        {
            var session = await _live.GetAsync(channel, ct => _resolver.ResolveLiveAsync(channel, ct), cancellationToken)
                .ConfigureAwait(false);

            var lastStatus = HttpStatusCode.BadGateway;
            var reResolve = false;
            foreach (var cdn in OrderCdns(channel, session.Cdns))
            {
                var playlistUri = new Uri($"http://{cdn.Host}/live/{Uri.EscapeDataString(session.CdnCode)}.m3u8");
                var (status, text, finalUri) = await FetchPlaylistAsync(playlistUri, cdn, session.License, cancellationToken).ConfigureAwait(false);

                if (text is not null)
                {
                    _lastGoodCdn[channel] = cdn.Host;
                    var body = HlsRewriter.Rewrite(text, finalUri, url => _signer.SegmentUrl(channel, url, SegmentUrlValidity));
                    return new PlaylistResult(HttpStatusCode.OK, body);
                }

                lastStatus = status;

                // A rejected signature or a shared-license conflict is about the session, not the CDN: re-resolve once
                // (for a conflict, at most once per ConflictBackoff).
                if (IsAuthFailure(status) || (status == HttpStatusCode.Conflict && ConflictMayReResolve(channel)))
                {
                    reResolve = true;
                    break;
                }

                if (status == HttpStatusCode.Conflict)
                {
                    break;
                }

                // 404 / 5xx / unreachable / not a playlist: this CDN can't serve it right now; try the next.
            }

            if (round == 0 && reResolve)
            {
                _live.Invalidate(channel, session);
                continue;
            }

            return new PlaylistResult(lastStatus, null);
        }

        return new PlaylistResult(HttpStatusCode.BadGateway, null);
    }

    /// <summary>
    /// Fetches an Xtream live channel's HLS playlist from <paramref name="upstream"/> (the account's own
    /// <c>/live/.../{id}.m3u8</c>), follows a master playlist to its best variant once, and rewrites every segment URL
    /// through <paramref name="mapSegment"/> (a signed <c>xseg</c> route). Unlike the portal path there is no CDN
    /// resolution, license or Content-Auth -- the account URL carries its own credentials and the segments are plain
    /// fetches. A non-playlist response (a raw-TS-only panel) is reported as BadGateway rather than served.
    /// </summary>
    public async Task<PlaylistResult> GetXtreamPlaylistAsync(Uri upstream, Func<string, string> mapSegment, CancellationToken cancellationToken)
    {
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Stream URL must be http(s).", nameof(upstream));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PlaylistTimeout);
        var uri = upstream;
        try
        {
            // At most one hop: a variant that is itself a master playlist is not followed further.
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", _identity.UserAgent);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);

                // Relative segment URIs resolve against where the playlist actually came from, after any redirect.
                uri = response.RequestMessage?.RequestUri ?? uri;
                if (!response.IsSuccessStatusCode)
                {
                    return new PlaylistResult(response.StatusCode, null);
                }

                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!IsPlaylist(text))
                {
                    return new PlaylistResult(HttpStatusCode.BadGateway, null);
                }

                var variant = HlsRewriter.BestVariant(text, uri);
                if (variant is null)
                {
                    return new PlaylistResult(HttpStatusCode.OK, HlsRewriter.Rewrite(text, uri, mapSegment));
                }

                if (hop > 0)
                {
                    return new PlaylistResult(HttpStatusCode.BadGateway, null);
                }

                uri = new Uri(variant);
            }
        }
        catch (HttpRequestException)
        {
            return new PlaylistResult(HttpStatusCode.BadGateway, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PlaylistResult(HttpStatusCode.GatewayTimeout, null);
        }
    }

    /// <summary>Whether a 409 on <paramref name="channel"/> may re-resolve now; starts a new backoff when it may.</summary>
    private bool ConflictMayReResolve(string channel)
    {
        var now = _clock.GetUtcNow();
        if (_conflictUntil.TryGetValue(channel, out var until) && now < until)
        {
            return false;
        }

        _conflictUntil[channel] = now + ConflictBackoff;
        return true;
    }

    /// <summary>
    /// One CDN's media playlist: its text and the URL it came from (relative segment URIs resolve against it), or the
    /// status to report when it failed. A master playlist is followed to its highest-bandwidth variant on the same CDN.
    /// Network failures are failures of this CDN, not exceptions: the caller moves on to the next one.
    /// </summary>
    private async Task<(HttpStatusCode Status, string? Text, Uri Uri)> FetchPlaylistAsync(Uri uri, LiveCdn cdn, string license, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PlaylistTimeout);
        try
        {
            // At most one hop: a variant that is itself a master playlist is not followed further.
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                ApplyHeaders(request, SignedAuth(cdn), license, xBuffer: true);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                    .ConfigureAwait(false);

                // Relative segment URIs resolve against where the playlist actually came from, after any redirect.
                uri = response.RequestMessage?.RequestUri ?? uri;
                if (!response.IsSuccessStatusCode)
                {
                    return (response.StatusCode, null, uri);
                }

                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!IsPlaylist(text))
                {
                    return (HttpStatusCode.BadGateway, null, uri);
                }

                var variant = HlsRewriter.BestVariant(text, uri);
                if (variant is null)
                {
                    return (HttpStatusCode.OK, text, uri);
                }

                if (hop > 0)
                {
                    return (HttpStatusCode.BadGateway, null, uri);
                }

                uri = new Uri(variant);
            }
        }
        catch (HttpRequestException)
        {
            return (HttpStatusCode.BadGateway, null, uri);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The CDN's connect timeout, or PlaylistTimeout: a dead or stalled CDN.
            return (HttpStatusCode.GatewayTimeout, null, uri);
        }
    }

    /// <summary>
    /// Opens one live segment with a fresh Content-Auth, retrying a normal edge-not-yet-published 404/5xx a few times. The
    /// caller streams the body and disposes the response.
    /// </summary>
    /// <summary>
    /// Relays a plain upstream file (the IPTV/Xtream secondary source): a GET/HEAD with range forwarding and this
    /// plugin's CDN User-Agent, no portal auth. The URL is built server-side from signed params so the IPTV credentials
    /// never reach a client.
    /// </summary>
    public async Task<HttpResponseMessage> OpenDirectAsync(Uri upstream, HttpMethod method, string? range, string? ifRange, CancellationToken cancellationToken)
    {
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Stream URL must be http(s).", nameof(upstream));
        }

        using var request = new HttpRequestMessage(method, upstream);
        request.Headers.TryAddWithoutValidation("User-Agent", _identity.UserAgent);
        if (!string.IsNullOrEmpty(range))
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }

        if (!string.IsNullOrEmpty(ifRange))
        {
            request.Headers.TryAddWithoutValidation("If-Range", ifRange);
        }

        return await SendForHeadersAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> OpenSegmentAsync(string channel, Uri upstream, CancellationToken cancellationToken)
    {
        RequireSafeId(channel);
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Segment URL must be http(s).", nameof(upstream));
        }

        var session = await _live.GetAsync(channel, ct => _resolver.ResolveLiveAsync(channel, ct), cancellationToken)
            .ConfigureAwait(false);
        // The playlist that produced this segment was served by whichever CDN's host it points at; sign with that
        // CDN's own auth/token (fall back to the primary if the host isn't one we know).
        var cdn = session.Cdns.FirstOrDefault(c => string.Equals(c.Host, upstream.Authority, StringComparison.OrdinalIgnoreCase))
            ?? session.Cdns[0];
        var reAuthed = false;

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
            ApplyHeaders(request, SignedAuth(cdn), session.License, xBuffer: true);
            HttpResponseMessage response;
            try
            {
                response = await SendForHeadersAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt + 1 < SegmentAttempts
                && (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)))
            {
                // A dropped or refused connection is as transient as an edge 5xx: same retry budget.
                await Task.Delay(SegmentRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!reAuthed && IsAuthFailure(response.StatusCode))
            {
                response.Dispose();
                reAuthed = true;
                _live.Invalidate(channel, session);
                session = await _live.GetAsync(channel, ct => _resolver.ResolveLiveAsync(channel, ct), cancellationToken).ConfigureAwait(false);
                cdn = session.Cdns.FirstOrDefault(c => string.Equals(c.Host, upstream.Authority, StringComparison.OrdinalIgnoreCase)) ?? session.Cdns[0];
                attempt--; // a renewed session isn't a retry: the edge 404/5xx budget stays whole
                continue;
            }

            if (response.IsSuccessStatusCode || attempt + 1 >= SegmentAttempts || !IsRetryableStatus(response.StatusCode))
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(SegmentRetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Forwards a VOD file request, including HTTP Range so players can seek. VOD needs the auth and license but no
    /// per-request sign2 (it is a single file, not segments). The caller streams the body and disposes the response.
    /// </summary>
    public async Task<HttpResponseMessage> OpenVodAsync(
        string contentId,
        string seriesId,
        HttpMethod method,
        string? range,
        string? ifRange,
        CancellationToken cancellationToken)
    {
        RequireSafeId(contentId);
        var key = contentId + "|" + seriesId;
        var renewedAuth = false;
        var connectFailures = 0;

        while (true)
        {
            var session = await _vod.GetAsync(key, ct => _resolver.ResolveVodAsync(contentId, seriesId, ct), cancellationToken)
                .ConfigureAwait(false);

            using var request = new HttpRequestMessage(method, session.MediaUri);
            ApplyHeaders(request, session.CflAuthUrl, session.License, xBuffer: false);
            if (!string.IsNullOrEmpty(range))
            {
                request.Headers.TryAddWithoutValidation("Range", range);
            }

            if (!string.IsNullOrEmpty(ifRange))
            {
                request.Headers.TryAddWithoutValidation("If-Range", ifRange);
            }

            HttpResponseMessage response;
            try
            {
                response = await SendForHeadersAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectFailure(ex, cancellationToken) && ++connectFailures < VodConnectAttempts)
            {
                // Nothing has reached the player yet, and a GET/HEAD is safe to repeat: try a fresh connection.
                continue;
            }

            if (!renewedAuth && IsAuthFailure(response.StatusCode))
            {
                renewedAuth = true;
                response.Dispose();
                _vod.Invalidate(key, session);
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// Fetches a poster from the portal's public image CDN. Unlike video, images need no Content-Auth/license --
    /// confirmed live 2026-09-23 (<c>curl -I</c> on a poster URL with no headers at all returns 200). The caller
    /// streams the body and disposes the response; the controller normalizes the CDN's non-standard
    /// <c>image/jpg</c> Content-Type on the way out.
    /// <para>
    /// A poster whose host no longer resolves is asked, under the same path, of the hosts that recently served the same
    /// image store (see <see cref="_goodImageHosts"/>): measured 2026-11-24, about half the posters of a fresh listing
    /// named retired hosts, and each of those images served from a live host. Only a host that doesn't exist is
    /// rerouted; one that answers, even with an error, is the answer.
    /// </para>
    /// </summary>
    public async Task<HttpResponseMessage> OpenImageAsync(Uri upstream, CancellationToken cancellationToken)
    {
        if (upstream.Scheme is not ("http" or "https") || IsLocalHost(upstream))
        {
            // Poster URLs come from the portal's JSON; this server's own or LAN addresses are never a poster.
            throw new ArgumentException("Image URL must be a public http(s) address.", nameof(upstream));
        }

        try
        {
            var response = await SendImageAsync(upstream, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                RememberImageHost(upstream);
            }

            return response;
        }
        catch (HttpRequestException ex) when (IsUnknownHost(ex))
        {
            foreach (var authority in AlternateImageHosts(upstream))
            {
                var alternate = new Uri(authority + upstream.PathAndQuery);
                HttpResponseMessage response;
                try
                {
                    response = await SendImageAsync(alternate, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    RememberImageHost(alternate);
                    return response;
                }

                response.Dispose();
            }

            throw;
        }
    }

    /// <summary>Whether a request failed because its host doesn't exist (DNS), as opposed to being down or refusing.</summary>
    internal static bool IsUnknownHost(HttpRequestException ex)
        => ex.HttpRequestError == HttpRequestError.NameResolutionError
           || ex.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData };

    // The image store a URL belongs to: its first path segment ("public/" in /public/images/<id>). A host is only ever
    // tried for paths of the store it served, so a poster path never goes to an unrelated host (TMDB, Wikimedia).
    private static string ImageStore(Uri uri) => uri.Segments.Length > 2 ? uri.Segments[1] : string.Empty;

    private void RememberImageHost(Uri uri)
    {
        var store = ImageStore(uri);
        if (store.Length == 0)
        {
            return;
        }

        var authority = uri.GetLeftPart(UriPartial.Authority);
        _goodImageHosts.AddOrUpdate(
            store,
            _ => new[] { authority },
            (_, hosts) => hosts.Length > 0 && hosts[0] == authority
                ? hosts
                : hosts.Where(h => h != authority).Prepend(authority).Take(ImageHostsRemembered).ToArray());
    }

    private IEnumerable<string> AlternateImageHosts(Uri uri)
    {
        var authority = uri.GetLeftPart(UriPartial.Authority);
        return ImageStore(uri) is { Length: > 0 } store && _goodImageHosts.TryGetValue(store, out var hosts)
            ? hosts.Where(h => !string.Equals(h, authority, StringComparison.OrdinalIgnoreCase))
            : Array.Empty<string>();
    }

    private async Task<HttpResponseMessage> SendImageAsync(Uri upstream, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, upstream);

        // A descriptive User-Agent: some public image hosts (Wikimedia Commons, which backs many community channel
        // logos) answer 403 "Please set a user-agent" to a request without one. A named UA satisfies their policy and
        // is accepted by the other hosts (imgur, TMDB, the portal's own poster CDN).
        request.Headers.TryAddWithoutValidation("User-Agent", ImageUserAgent);
        return await SendForHeadersAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether a URL names this machine or a private, loopback or link-local address (by literal host).</summary>
    internal static bool IsLocalHost(Uri uri)
    {
        if (uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var b = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip)
               || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal
               || (b.Length == 4 && (b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)));
    }

    /// <summary>
    /// Sends with <see cref="HeadersTimeout"/> on the wait for headers only. The timer is disposed as soon as headers
    /// arrive, so it never cuts a body that streams for hours.
    /// </summary>
    private async Task<HttpResponseMessage> SendForHeadersAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headers.CancelAfter(HeadersTimeout);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token).ConfigureAwait(false);
    }

    private string SignedAuth(LiveCdn cdn)
        => _contentAuth.BuildContentAuth(cdn.AuthUrl, cdn.Token, _clock.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>The CDNs to try, with the one that last served this channel a good playlist moved to the front.</summary>
    private IReadOnlyList<LiveCdn> OrderCdns(string channel, IReadOnlyList<LiveCdn> cdns)
    {
        if (cdns.Count < 2 || !_lastGoodCdn.TryGetValue(channel, out var host))
        {
            return cdns;
        }

        var preferred = cdns.Where(c => c.Host == host).ToList();
        return preferred.Count == 0 ? cdns : preferred.Concat(cdns.Where(c => c.Host != host)).ToList();
    }

    // An HLS playlist starts with the #EXTM3U tag; a Cloudflare error page served as 200 does not.
    private static bool IsPlaylist(string body) => body.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal);

    // Statuses worth a quick retry: the edge segment isn't published yet (404), or the CDN is briefly unhappy (5xx / 429).
    private static bool IsRetryableStatus(HttpStatusCode status)
        => status is HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private void ApplyHeaders(HttpRequestMessage request, string contentAuth, string license, bool xBuffer)
    {
        request.Headers.TryAddWithoutValidation("Content-Auth", contentAuth);
        request.Headers.TryAddWithoutValidation("Content-License", license);
        request.Headers.TryAddWithoutValidation("User-Agent", _identity.UserAgent);
        request.Headers.TryAddWithoutValidation("App", _identity.AppId);
        request.Headers.TryAddWithoutValidation("App-Version", _identity.AppVersion);
        if (xBuffer)
        {
            request.Headers.TryAddWithoutValidation("X-Buffer", "0");
        }
    }

    /// <summary>
    /// How many connections one VOD request may try. A seek makes ffmpeg fire ~20-25 range requests within a few
    /// seconds, each a brand-new CDN connection (it drops the previous one mid-body, so none is reused); now and then one
    /// doesn't connect within the 4 s connect timeout, ffmpeg gets a 504, gives up the seek ("could not seek to
    /// position") and the playback fails. Measured 2026-10-01 resuming an episode at 18 min: 1 run in 3, always a
    /// single request.
    /// </summary>
    internal const int VodConnectAttempts = 3;

    // The connection never got an answer: a connect timeout (a TaskCanceledException not from the caller) or a refused
    // or reset connection. A CDN that answered with any status is not a connect failure.
    private static bool IsConnectFailure(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static bool IsAuthFailure(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    // Ids end up in an upstream URL path, so refuse anything that could change the path.
    private static void RequireSafeId(string id)
    {
        if (!SafeIdRegex().IsMatch(id))
        {
            throw new ArgumentException("Unsafe id.", nameof(id));
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+$")]
    private static partial Regex SafeIdRegex();
}
