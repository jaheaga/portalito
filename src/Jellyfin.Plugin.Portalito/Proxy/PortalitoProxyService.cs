using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Crypto;
using Jellyfin.Plugin.Portalito.Portal;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>Identity headers the CDN expects alongside Content-Auth / Content-License.</summary>
public sealed record ProxyIdentity(string AppId, string AppVersion, string UserAgent);

/// <summary>A live or IPTV playlist answer: the rewritten body, or the status to answer with when there is none.</summary>
/// <param name="Status">200 with a body; otherwise what to answer.</param>
/// <param name="Body">The rewritten playlist, or <c>null</c>.</param>
/// <param name="NoFreeIdentity">Whether it failed because every portal identity is playing another channel.</param>
public sealed record PlaylistResult(HttpStatusCode Status, string? Body, bool NoFreeIdentity = false, string? Why = null);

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

    /// <summary>The most a live segment may weigh to be read whole (an HD one is a few MB); a bigger body is refused (502).</summary>
    public const int MaxWholeSegment = 32 * 1024 * 1024;

    /// <summary>
    /// How long a live segment may take once its first fetch has answered -- reading it, and any refetches and stalls
    /// after a break -- before it is given up (504): past that it has likely left the live window, and the player is
    /// better off moving on. The first open keeps its own budget (<see cref="OpenSegmentAsync"/>'s retries).
    /// </summary>
    public static readonly TimeSpan SegmentDeadline = TimeSpan.FromSeconds(20);

    /// <summary>How long a live segment's body may go without a single byte before the fetch counts as stalled and is retried.</summary>
    public static readonly TimeSpan SegmentBodyTimeout = TimeSpan.FromSeconds(10);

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

    // Stable segment numbers per live channel; owned by the runtime so a rebuilt proxy keeps them (LiveSequencers).
    private readonly LiveSequencers _sequencers;

    // One portal identity per live channel (several channels at once); null = every channel on the main client.
    private readonly LiveIdentityPool? _pool;

    private readonly HttpClient _http;
    private readonly IStreamResolver _resolver;
    private readonly ProxyUrlSigner _signer;
    private readonly IContentAuthSigner _contentAuth;
    private readonly ProxyIdentity _identity;
    private readonly TimeProvider _clock;
    private readonly Microsoft.Extensions.Logging.ILogger _logger;
    private readonly StreamSessionCache<LiveStream> _live;
    private readonly StreamSessionCache<VodStream> _vod;

    public PortalitoProxyService(
        HttpClient http,
        IStreamResolver resolver,
        ProxyUrlSigner signer,
        IContentAuthSigner contentAuth,
        ProxyIdentity identity,
        TimeProvider clock,
        LiveSequencers? sequencers = null,
        LiveIdentityPool? pool = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _sequencers = sequencers ?? new LiveSequencers();
        _pool = pool;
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

        // With a pool, a request whose identity failed (signed out, license in use elsewhere) or that the channel moved off
        // tries once more on the identity the pool gives next: the player's first open would otherwise fail while other
        // identities are free.
        for (var move = 0; ; move++)
        {
            // Only worth it when a healthy identity is free to move to: otherwise the retry repeats the same failing
            // sign-in or play request on the same identity.
            var mayMove = _pool is not null && move == 0 && _pool.HasHealthyFree(_clock.GetUtcNow());
            try
            {
                var (result, identityFailed) = await GetLivePlaylistOnceAsync(channel, cancellationToken).ConfigureAwait(false);
                if (mayMove && identityFailed)
                {
                    continue;
                }

                return result;
            }
            catch (PortalException ex) when (mayMove && (ex is LiveIdentityLostException || PortalClient.IsIdentityError(ex)))
            {
            }
        }
    }

    /// <summary>One try on the identity the pool gives; <c>IdentityFailed</c> when it marked that identity failed (worth a move).</summary>
    private async Task<(PlaylistResult Result, bool IdentityFailed)> GetLivePlaylistOnceAsync(string channel, CancellationToken cancellationToken)
    {
        if (RouteLive(channel, playlist: true) is not { } route)
        {
            return (new PlaylistResult(HttpStatusCode.ServiceUnavailable, null, NoFreeIdentity: true), false);
        }

        try
        {
            for (var round = 0; round < 2; round++)
            {
                var session = await LiveSessionAsync(channel, route, cancellationToken).ConfigureAwait(false);

                var lastStatus = HttpStatusCode.BadGateway;
                var reResolve = false;
                foreach (var cdn in OrderCdns(channel, session.Cdns))
                {
                    var playlistUri = new Uri($"http://{cdn.Host}/live/{Uri.EscapeDataString(session.CdnCode)}.m3u8");
                    var (status, text, finalUri) = await FetchPlaylistAsync(playlistUri, cdn, session.License, cancellationToken).ConfigureAwait(false);

                    if (text is not null)
                    {
                        _lastGoodCdn[channel] = cdn.Host;
                        var sequencer = _sequencers.For("portal:" + channel, _clock.GetUtcNow());
                        var numbered = sequencer.Renumber(text, finalUri);
                        if (sequencer.LastShift != 0)
                        {
                            // Counted by the daily check, with the panel's restarts below.
                            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(_logger, "live/{Channel}: the CDN shifted its segment numbers by {Shift}; kept steady", channel, -sequencer.LastShift);
                            Live.LiveActivity.Add(Live.LiveActivityKind.Smoothed, channel, $"the CDN shifted the numbering by {-sequencer.LastShift}; kept steady");
                        }

                        var body = HlsRewriter.Rewrite(numbered, finalUri, url => _signer.SegmentUrl(channel, url, SegmentUrlValidity));
                        return (new PlaylistResult(HttpStatusCode.OK, body), false);
                    }

                    lastStatus = status;

                    // A rejected signature or a shared-license conflict is about the session, not the CDN: re-resolve once
                    // (for a conflict, at most once per ConflictBackoff).
                    if (IsAuthFailure(status) || (status == HttpStatusCode.Conflict && ConflictMayReResolve(route.Key)))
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
                    _live.Invalidate(route.Key, session);
                    continue;
                }

                // A 409 on a license this very request just obtained: something else plays on this identity (an account
                // signed in elsewhere, say). With a pool it is avoided for a while, and the channel moves to a healthy free
                // one if there is one. A 409 without a fresh re-resolve (backoff) may be a concurrent request's newer license.
                // Only while the cached session is still the one this request resolved: a concurrent re-resolve on the same key
                // (a segment's 401, say) replaces the license, and then this 409 is the proxy's own doing.
                if (round == 1 && lastStatus == HttpStatusCode.Conflict && _pool is not null && route.Lease is { } lease
                    && _live.TryGetFresh(route.Key, out var current) && ReferenceEquals(current, session))
                {
                    return (new PlaylistResult(lastStatus, null), _pool.Failed(lease, _clock.GetUtcNow()));
                }

                return (new PlaylistResult(lastStatus, null), false);
            }

            return (new PlaylistResult(HttpStatusCode.BadGateway, null), false);
        }
        finally
        {
            LeaveRoute(route);
        }
    }

    /// <summary>
    /// Fetches an Xtream live channel's HLS playlist from <paramref name="upstream"/> (the account's own
    /// <c>/live/.../{id}.m3u8</c>), follows a master playlist to its best variant once, and rewrites every segment URL
    /// through <paramref name="mapSegment"/> (a signed <c>xseg</c> route). Unlike the portal path there is no CDN
    /// resolution, license or Content-Auth -- the account URL carries its own credentials and the segments are plain
    /// fetches. A non-playlist response (a raw-TS-only panel) is reported as BadGateway rather than served.
    /// </summary>
    public async Task<PlaylistResult> GetXtreamPlaylistAsync(Uri upstream, Func<string, string> mapSegment, CancellationToken cancellationToken)
        => (await FetchXtreamPlaylistAsync(upstream, mapSegment, PlaylistTimeout, null, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>
    /// How long an IPTV channel's first playlist may take: a panel starts a channel nobody is watching when it is asked
    /// for, and answers only once its first segment exists (measured 2026-12-09: 15-21 s, against 1-2 s for one running).
    /// </summary>
    public static readonly TimeSpan XtreamColdPlaylistTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The most an IPTV playlist may weigh; a live one is a few KB.</summary>
    public const int MaxPlaylistBytes = 1024 * 1024;

    /// <summary>How long one IPTV playlist answer serves every viewer of the channel; well under a segment's length.</summary>
    public static readonly TimeSpan XtreamPlaylistShare = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long an IPTV channel's playlist may list nothing new before its panel session is given up for a new one. A
    /// channel the panel restarts leaves the old session answering with the same list for good, and ffmpeg ends a stream
    /// whose playlist it reloaded three times for nothing (about 20 s; measured 2026-12-09: players ended 2-5 minutes
    /// in, with no error). Segments are 9-12 s long, so a healthy channel lists a new one well within this.
    /// </summary>
    public static readonly TimeSpan XtreamStallAfter = TimeSpan.FromSeconds(16);

    /// <summary>The stall limit for a playlist whose segments may be <paramref name="targetDuration"/> long: one and a half of them, at least <see cref="XtreamStallAfter"/>.</summary>
    internal static TimeSpan StallAfter(TimeSpan? targetDuration)
        => targetDuration is { } target && target * 1.5 > XtreamStallAfter ? target * 1.5 : XtreamStallAfter;

    /// <summary>How long an IPTV channel nobody asks for keeps its panel session; past it the next request starts a new one.</summary>
    public static readonly TimeSpan XtreamSessionIdle = TimeSpan.FromSeconds(60);

    // One panel session per IPTV live channel being watched: the playlist URL the panel redirected to, and its last answer.
    private sealed class XtreamLiveSession
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Uri? Playlist { get; set; }

        public string? Body { get; set; }

        public DateTimeOffset BodyAt { get; set; }

        public long LastUsedTicks;

        public RestartNumbers Numbers { get; } = new();

        public DateTimeOffset AdvancedAt { get; set; }

        // Stall replacements in a row that didn't get the channel moving, and when the next one may be tried.
        public int FruitlessReplacements { get; set; }

        public DateTimeOffset MayReplaceAt { get; set; }

        // Which source the session reads: null the channel's own, else the backup feed's key; and where the next stall's
        // backups start, so each stall tries the next ones.
        public string? SourceKey { get; set; }

        public int NextBackup { get; set; }

        // The first segments from each source gone over to, as served (Discontinuities), and whether the next list starts one.
        public List<long> Marks { get; } = new();

        public bool MarkNext { get; set; }

        // The last failure to open a session, kept a moment for the requests queued behind it.
        public PlaylistResult? Failure { get; set; }

        public DateTimeOffset FailureAt { get; set; }
    }

    /// <summary>How long a request for an IPTV playlist with nothing new may be held while the list is asked again.</summary>
    public static readonly TimeSpan XtreamHold = TimeSpan.FromSeconds(25);

    /// <summary>How often a held request asks the panel again.</summary>
    public static readonly TimeSpan XtreamHoldPoll = TimeSpan.FromSeconds(2);

    /// <summary>When a new segment is overdue: past the playlist's target duration (10 s when it gives none) and a little more.</summary>
    internal static TimeSpan Overdue(TimeSpan? targetDuration) => (targetDuration ?? TimeSpan.FromSeconds(10)) + TimeSpan.FromSeconds(2);

    /// <summary>Waits between two asks of a held request (tests move their clock instead).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>How long a failure to open an IPTV channel answers the requests that were waiting behind it, instead of each asking the panel again.</summary>
    public static readonly TimeSpan XtreamFailureHold = TimeSpan.FromSeconds(5);

    // A list players can follow: segments, and not marked as ended.
    private static bool Followable(string playlist)
        => !playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal)
           && playlist.Split('\n').Any(l => l.Trim() is { Length: > 0 } t && t[0] != '#');

    /// <summary>How many backup feeds a stalled IPTV channel tries before its own again (each may take ~20 s to start).</summary>
    public const int MaxBackupsPerStall = 2;

    /// <summary>How long a failed first start of an IPTV channel may have taken and still be tried once more.</summary>
    public static readonly TimeSpan XtreamColdRetryWithin = TimeSpan.FromSeconds(25);

    /// <summary>How long after a failed first start an IPTV channel is asked again.</summary>
    public static readonly TimeSpan XtreamColdRetryAfter = TimeSpan.FromSeconds(3);

    /// <summary>
    /// The wait before a stalled IPTV channel's session may be replaced again when the last replacement didn't get it
    /// moving: 30 s, doubling to five minutes. A channel that is off the air repeats its list for good, and every new
    /// session counts against the account while the old one lingers.
    /// </summary>
    internal static TimeSpan StallRetryAfter(int fruitless)
        => TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, Math.Max(0, fruitless - 1))));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, XtreamLiveSession> _xtreamLive = new(StringComparer.Ordinal);

    /// <summary>
    /// An IPTV live channel's playlist for any number of viewers on one panel connection. The account's own playlist
    /// address (<paramref name="candidates"/>, tried in order) redirects to a session address, and every new request to
    /// the account's address opens another session: a player reloading the playlist every few seconds held two
    /// connections per viewer, and three viewers used up an account's eight (measured 2026-12-09). So the session address
    /// is kept per channel (<paramref name="channel"/>) and asked again, by every viewer of it; one that stops answering
    /// is replaced once, within the same request (<paramref name="sessionLost"/> is told why), and so is one whose playlist stopped moving (<see cref="XtreamStallAfter"/>).
    /// </summary>
    /// <param name="backups">Other feeds of the same broadcast, each a key (for the log) and its playlist address, read only
    /// when a session stalls: the channel then goes over to one that answers with a live list (at most
    /// <see cref="MaxBackupsPerStall"/> tried, then its own), its numbers carrying on and the join marked
    /// (<see cref="Discontinuities"/>). A first start or a session lost for any other reason stays on its feed.</param>
    /// <param name="switched">Told the feed gone over to: null the channel's own, else the backup's key.</param>
    public async Task<PlaylistResult> GetXtreamLivePlaylistAsync(string channel, IReadOnlyList<Uri> candidates, Func<string, string> mapSegment, CancellationToken cancellationToken, Action<string>? sessionLost = null, Func<string, string>? asAsked = null, Func<IReadOnlyList<(string Key, Uri Playlist)>>? backups = null, Action<string?>? switched = null)
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, idle) in _xtreamLive)
        {
            // Left in place while a request holds it; a later sweep takes it.
            if (now - new DateTimeOffset(Interlocked.Read(ref idle.LastUsedTicks), TimeSpan.Zero) > XtreamSessionIdle + XtreamSessionIdle && idle.Gate.CurrentCount > 0)
            {
                _xtreamLive.TryRemove(new KeyValuePair<string, XtreamLiveSession>(key, idle));
            }
        }

        var session = _xtreamLive.GetOrAdd(channel, _ => new XtreamLiveSession { LastUsedTicks = now.UtcTicks });
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _clock.GetUtcNow();
            var idleFor = now - new DateTimeOffset(Interlocked.Read(ref session.LastUsedTicks), TimeSpan.Zero);
            Interlocked.Exchange(ref session.LastUsedTicks, now.UtcTicks);
            if (session.Body is { } shared && now - session.BodyAt < XtreamPlaylistShare)
            {
                return new PlaylistResult(HttpStatusCode.OK, shared);
            }

            if (session.Failure is { } failed && now - session.FailureAt < XtreamFailureHold)
            {
                return failed;
            }

            // A list with nothing new, when a segment is overdue, is held back and asked again rather than handed out:
            // ffmpeg ends a stream whose list it reloaded three times for nothing, whatever the reason (a late segment,
            // a session being replaced, a channel the panel is starting again).
            if (idleFor > XtreamSessionIdle)
            {
                session.Playlist = null; // the panel has dropped it by now
            }

            var holdUntil = now + XtreamHold;
            while (true)
            {
                var result = await OnceAsync().ConfigureAwait(false);
                var asked = _clock.GetUtcNow();
                if (result.Body is null || session.Numbers.Advanced || asked >= holdUntil
                    || asked - session.AdvancedAt <= Overdue(session.Numbers.TargetDuration))
                {
                    return result;
                }

                await Delay(XtreamHoldPoll, cancellationToken).ConfigureAwait(false);
            }

            async Task<PlaylistResult> OnceAsync()
            {
                var stalled = false;

                // The panel is asked whether or not this viewer is still there: a session it has opened counts against the
                // account, so it is kept for the next request rather than lost with a viewer who gave up waiting (a
                // channel nobody was watching takes 15-20 s to start).
                session.Body = null;
                if (session.Playlist is { } known)
                {
                    var again = await FetchXtreamPlaylistAsync(known, mapSegment, PlaylistTimeout, session.Numbers, CancellationToken.None, asAsked, channel).ConfigureAwait(false);
                    var answered = _clock.GetUtcNow();
                    if (again.Result.Body is { } body)
                    {
                        if (session.Numbers.Advanced)
                        {
                            session.AdvancedAt = answered;
                            session.FruitlessReplacements = 0;
                        }

                        // A stalled list is still served while a replacement that didn't help is too recent to repeat.
                        if (answered - session.AdvancedAt <= StallAfter(session.Numbers.TargetDuration) || answered < session.MayReplaceAt)
                        {
                            session.Body = Discontinuities.Apply(body, session.Marks);
                            session.BodyAt = answered;
                            return again.Result with { Body = session.Body };
                        }

                        stalled = true;
                        session.FruitlessReplacements++;
                        session.MayReplaceAt = answered + StallRetryAfter(session.FruitlessReplacements);
                        sessionLost?.Invoke($"nothing new for {(answered - session.AdvancedAt).TotalSeconds:0} s");
                    }
                    else
                    {
                        sessionLost?.Invoke($"answered {(int)again.Result.Status}");
                    }

                    session.Playlist = null;
                }

                var last = new PlaylistResult(HttpStatusCode.BadGateway, null);
                var coldSince = _clock.GetUtcNow();

                // The feeds to try, in order. After a stall: the next backups (at most MaxBackupsPerStall, taking turns from
                // one stall to the next), then the channel's own. Otherwise the feed in use, then its own.
                var others = stalled || session.SourceKey is not null ? backups?.Invoke() ?? Array.Empty<(string Key, Uri Playlist)>() : Array.Empty<(string Key, Uri Playlist)>();
                var order = new List<(string? Key, IReadOnlyList<Uri> Urls)>();
                if (stalled && others.Count > 0)
                {
                    var free = others.Where(o => o.Key != session.SourceKey).ToList();
                    for (var k = 0; k < Math.Min(MaxBackupsPerStall, free.Count); k++)
                    {
                        var pick = free[(session.NextBackup + k) % free.Count];
                        order.Add((pick.Key, new[] { pick.Playlist }));
                    }

                    session.NextBackup += order.Count;
                }
                else if (session.SourceKey is { } current && others.FirstOrDefault(o => o.Key == current) is { Key: not null } inUse)
                {
                    order.Add((inUse.Key, new[] { inUse.Playlist }));
                }

                order.Add((null, candidates));

                for (var attempt = 0; ; attempt++)
                {
                    // A second pass (a quick first failure) is for the channel's own feed only: no more panel sessions on backups.
                    foreach (var (source, candidate) in order.Where(o => attempt == 0 || o.Key is null).SelectMany(o => o.Urls.Select(u => (o.Key, u))))
                    {
                        var isNew = source != session.SourceKey;

                        // A new feed's list may be turned down (ended, empty): the numbering it would have moved is put back.
                        var saved = isNew ? session.Numbers.Save() : null;
                        if (isNew)
                        {
                            session.Numbers.NewSource();
                        }

                        var (result, playlist) = await FetchXtreamPlaylistAsync(candidate, mapSegment, XtreamColdPlaylistTimeout, session.Numbers, CancellationToken.None, asAsked, channel).ConfigureAwait(false);

                        // A panel starting a feed answers first with a one-segment list marked as ended (measured 2026-12-17):
                        // never handed to viewers mid-stream, it's asked again until the feed is live.
                        for (var again = 0; isNew && result.Body is { } early && !Followable(early) && again < 3; again++)
                        {
                            await Delay(XtreamColdRetryAfter, CancellationToken.None).ConfigureAwait(false);
                            session.Numbers.Restore(saved!);
                            session.Numbers.NewSource();
                            (result, playlist) = await FetchXtreamPlaylistAsync(playlist, mapSegment, XtreamColdPlaylistTimeout, session.Numbers, CancellationToken.None, asAsked, channel).ConfigureAwait(false);
                        }

                        if (isNew && result.Body is { } notLive && !Followable(notLive))
                        {
                            result = new PlaylistResult(HttpStatusCode.BadGateway, null, Why: "the feed answered an ended or empty list");
                        }

                        if (result.Body is { } opened)
                        {
                            if (isNew)
                            {
                                // Another feed: its segments carry their own clock, so the join is marked.
                                session.SourceKey = source;
                                session.MarkNext = true;
                                switched?.Invoke(source);
                            }

                            if (session.MarkNext)
                            {
                                if (Discontinuities.FirstSequence(opened) is { } joinAt)
                                {
                                    session.Marks.Add(joinAt);
                                }

                                session.MarkNext = false;
                            }

                            var body = Discontinuities.Apply(opened, session.Marks);
                            result = result with { Body = body };
                            session.Playlist = playlist;
                            session.Failure = null;
                            session.Body = body;
                            session.BodyAt = _clock.GetUtcNow();
                            if (session.Numbers.Advanced)
                            {
                                // Its opening list is always news; only a later reload that moves says the channel is back.
                                session.AdvancedAt = session.BodyAt;
                            }

                            // A session just opened gets its time to move before it can be given up for another.
                            var grace = session.BodyAt + StallAfter(session.Numbers.TargetDuration);
                            session.MayReplaceAt = grace > session.MayReplaceAt ? grace : session.MayReplaceAt;
                            return result;
                        }

                        if (isNew)
                        {
                            session.Numbers.Restore(saved!);
                            session.Numbers.CancelNewSource();
                        }

                        last = result;
                    }

                    // A channel nobody was watching sometimes fails its first start while the panel wakes it up; it is asked
                    // once more, a moment later, when there's time left for it.
                    if (attempt > 0 || _clock.GetUtcNow() - coldSince > XtreamColdRetryWithin)
                    {
                        break;
                    }

                    await Delay(XtreamColdRetryAfter, CancellationToken.None).ConfigureAwait(false);
                }

                session.Failure = last;
                session.FailureAt = _clock.GetUtcNow();
                return last;
            }
        }
        finally
        {
            Interlocked.Exchange(ref session.LastUsedTicks, _clock.GetUtcNow().UtcTicks);
            session.Gate.Release();
        }
    }

    /// <summary>Whether the newest segments of an IPTV live playlist are fetched as soon as it lists them (see <see cref="FetchAhead"/>).</summary>
    public bool XtreamFetchAhead { get; set; } = true;

    /// <summary>How many of a playlist's newest segments are fetched ahead: what a player starting now asks for.</summary>
    public const int XtreamFetchAheadCount = 3;

    /// <summary>
    /// Starts fetching the playlist's newest segments before a player asks for them. Some panels send a segment no
    /// faster than it plays, on each connection (measured 2026-12-13: a 1080p channel of 1.33 MB/s at 1.1 MB/s a
    /// connection, any segment): fetched one after another on request, each took longer than it lasts, the player fell
    /// out of the playlist's 12 seconds and lost a segment every 20 s. Started when listed, they overlap, and each is
    /// whole when it is asked for. A segment is still fetched once (<see cref="GetXtreamSegmentAsync"/> keeps it).
    /// <paramref name="asAsked"/> turns a listed address into the one a player's request for it arrives with.
    /// </summary>
    private void FetchAhead(IReadOnlyList<string> segments, Func<string, string>? asAsked)
    {
        if (!XtreamFetchAhead)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        foreach (var (address, at) in _xtreamAhead)
        {
            if (now - at > XtreamAheadMemory)
            {
                _xtreamAhead.TryRemove(new KeyValuePair<string, DateTimeOffset>(address, at));
            }
        }

        foreach (var listed in segments.Skip(Math.Max(0, segments.Count - XtreamFetchAheadCount)))
        {
            // Under the address the player's request for it comes with, which is what the fetch is kept by.
            if (Uri.TryCreate(asAsked?.Invoke(listed) ?? listed, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                && _xtreamAhead.TryAdd(uri.AbsoluteUri, now) && !_xtreamSegments.ContainsKey(uri.AbsoluteUri))
            {
                // Nobody waits for it: a failure is found again by the request that asks for the segment.
                _ = GetXtreamSegmentAsync(uri, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    /// <summary>
    /// The bitrate an IPTV live channel was measured at, in bits a second: the recent peak of its segments' bytes over the
    /// lengths its playlist gives them (a peak, slowly let down, so a quiet stretch -- a slate, an advert -- doesn't set it
    /// low for the next viewer), keyed as <see cref="GetXtreamLivePlaylistAsync"/>'s <c>channel</c>; null until
    /// <see cref="XtreamRateSamples"/> segments were measured, or after <see cref="XtreamRateFresh"/>. What the server encodes the
    /// channel at is kept near it (<see cref="Following.LiveBitrateFilter"/>).
    /// </summary>
    public double? XtreamLiveBitrate(string channel)
        => _xtreamRates.TryGetValue(channel, out var rate) && rate.Samples >= XtreamRateSamples && _clock.GetUtcNow() - rate.At <= XtreamRateFresh ? rate.BitsPerSecond : null;

    /// <summary>How many segments a channel's bitrate is measured on before it is used.</summary>
    public const int XtreamRateSamples = 4;

    /// <summary>How long a channel's measured bitrate is taken as its own.</summary>
    public static readonly TimeSpan XtreamRateFresh = TimeSpan.FromHours(6);

    // Each listed segment's channel and length, by the address its fetch is kept under; swept like _xtreamAhead.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Channel, double Seconds, DateTimeOffset At)> _xtreamSegmentTimes = new(StringComparer.Ordinal);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double BitsPerSecond, int Samples, DateTimeOffset At)> _xtreamRates = new(StringComparer.Ordinal);

    private void NoteSegments(string channel, IReadOnlyList<(string Address, double? Seconds)> segments, Func<string, string>? asAsked)
    {
        var now = _clock.GetUtcNow();
        foreach (var (address, noted) in _xtreamSegmentTimes)
        {
            if (now - noted.At > XtreamAheadMemory)
            {
                _xtreamSegmentTimes.TryRemove(new KeyValuePair<string, (string, double, DateTimeOffset)>(address, noted));
            }
        }

        foreach (var (address, seconds) in segments)
        {
            if (seconds is { } length && Uri.TryCreate(asAsked?.Invoke(address) ?? address, UriKind.Absolute, out var uri))
            {
                _xtreamSegmentTimes.TryAdd(uri.AbsoluteUri, (channel, length, now));
            }
        }
    }

    // A whole segment of a listed channel: its bytes over its length, folded into the channel's peak (let down 2% a segment).
    private void Measure(string address, int bytes)
    {
        if (!_xtreamSegmentTimes.TryGetValue(address, out var noted) || noted.Seconds < 0.5 || bytes <= 0)
        {
            return;
        }

        var sample = bytes * 8d / noted.Seconds;
        var now = _clock.GetUtcNow();
        _xtreamRates.AddOrUpdate(
            noted.Channel,
            _ => (sample, 1, now),
            (_, old) => now - old.At > XtreamRateFresh ? (sample, 1, now) : (Math.Max(sample, old.BitsPerSecond * 0.98), old.Samples + 1, now));
    }

    /// <summary>
    /// How far apart an IPTV live channel stamps its sound and its picture, in seconds (audio minus video, see
    /// <see cref="Live.TsAvSkew"/>), from its latest whole segment, keyed as <see cref="XtreamLiveBitrate"/>; null until a
    /// segment of it was read, or after <see cref="XtreamRateFresh"/>. A channel far apart freezes in a player that plays
    /// its own playlist, so it isn't handed to one (<see cref="Following.DirectHlsFilter"/>).
    /// </summary>
    public double? XtreamAvSkew(string channel)
        => _xtreamSkews.TryGetValue(channel, out var skew) && _clock.GetUtcNow() - skew.At <= XtreamRateFresh ? skew.Seconds : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double Seconds, DateTimeOffset At)> _xtreamSkews = new(StringComparer.Ordinal);

    private void MeasureSkew(string address, byte[] body)
    {
        if (_xtreamSegmentTimes.TryGetValue(address, out var noted) && Live.TsAvSkew.Measure(body) is { } seconds)
        {
            _xtreamSkews[noted.Channel] = (seconds, _clock.GetUtcNow());
        }
    }

    /// <summary>How long a segment fetched ahead is remembered as such: longer than it stays in a list.</summary>
    public static readonly TimeSpan XtreamAheadMemory = TimeSpan.FromMinutes(10);

    // The segments fetched ahead, by address, with when. A segment is fetched ahead once, whatever became of the fetch and
    // however long it stays listed: one that failed, or whose time to be kept is over while a stalled list still names
    // it, is asked again by the player that wants it, not by every reload of the list.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _xtreamAhead = new(StringComparer.Ordinal);

    /// <summary>How long an IPTV live segment is kept for the channel's other viewers: a player starting now asks for the last three.</summary>
    public static readonly TimeSpan XtreamSegmentKeep = TimeSpan.FromSeconds(45);

    /// <summary>How long one IPTV live segment may take to arrive whole.</summary>
    public static readonly TimeSpan XtreamSegmentDeadline = TimeSpan.FromSeconds(30);

    // What a fetch answers for a "segment" without a length that doesn't end.
    private static readonly WholeSegment UnsizedSegment = new(HttpStatusCode.OK, null, 0);

    // What a fetch answers for a segment over MaxWholeSegment (a very high bitrate): relayed as it comes, like before.
    private static readonly WholeSegment OversizedSegment = new(HttpStatusCode.OK, null, 0);

    /// <summary>How long a host that sent an endless "segment" is taken to send only those (then one is read again).</summary>
    public static readonly TimeSpan XtreamUnsizedFor = TimeSpan.FromMinutes(10);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _xtreamUnsizedHosts = new(StringComparer.OrdinalIgnoreCase);

    private sealed record XtreamSegmentFetch(Lazy<Task<WholeSegment>> Segment, DateTimeOffset At);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, XtreamSegmentFetch> _xtreamSegments = new(StringComparer.Ordinal);

    /// <summary>
    /// An IPTV live segment, read whole and fetched from the panel once for every viewer of its channel: the viewers
    /// share one panel session (<see cref="GetXtreamLivePlaylistAsync"/>), and a session whose segments were each asked
    /// several times stopped being fed after a minute or two (measured 2026-12-09: three players ended at ~100 s; with
    /// each segment asked once, five players on two channels ran on two connections). The fetch belongs to no single
    /// viewer, so one that leaves doesn't break it for the others; a failed one is not kept. Null when a segment is over
    /// <see cref="MaxWholeSegment"/>, or came without a length and didn't end within the limit or the deadline -- an
    /// endless stream, not a file: the caller relays it as it comes (<see cref="OpenDirectAsync"/>). A host that sent
    /// such a stream is remembered for <see cref="XtreamUnsizedFor"/>, so its segments aren't each waited for first.
    /// </summary>
    public async Task<WholeSegment?> GetXtreamSegmentAsync(Uri upstream, CancellationToken cancellationToken)
    {
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Segment URL must be http(s).", nameof(upstream));
        }

        var now = _clock.GetUtcNow();
        if (_xtreamUnsizedHosts.TryGetValue(upstream.Authority, out var unsizedAt) && now - unsizedAt < XtreamUnsizedFor)
        {
            return null;
        }

        foreach (var (kept, old) in _xtreamSegments)
        {
            if (now - old.At > XtreamSegmentKeep)
            {
                _xtreamSegments.TryRemove(new KeyValuePair<string, XtreamSegmentFetch>(kept, old));
            }
        }

        var key = upstream.AbsoluteUri;
        var fetch = _xtreamSegments.GetOrAdd(key, _ => new XtreamSegmentFetch(new Lazy<Task<WholeSegment>>(() => FetchXtreamSegmentAsync(upstream)), now));
        WholeSegment segment;
        try
        {
            segment = await fetch.Segment.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (fetch.Segment.Value.IsFaulted)
        {
            _xtreamSegments.TryRemove(new KeyValuePair<string, XtreamSegmentFetch>(key, fetch));
            throw;
        }

        if (segment.Body is null)
        {
            _xtreamSegments.TryRemove(new KeyValuePair<string, XtreamSegmentFetch>(key, fetch));
        }

        if (ReferenceEquals(segment, UnsizedSegment))
        {
            _xtreamUnsizedHosts[upstream.Authority] = now;
            return null;
        }

        return ReferenceEquals(segment, OversizedSegment) ? null : segment;
    }

    private async Task<WholeSegment> FetchXtreamSegmentAsync(Uri upstream)
    {
        using var deadline = new CancellationTokenSource(XtreamSegmentDeadline);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
            request.Headers.TryAddWithoutValidation("User-Agent", _identity.UserAgent);
            using var response = await SendForHeadersAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new WholeSegment(response.StatusCode, null, 0);
            }

            if (response.Content.Headers.ContentLength is > MaxWholeSegment)
            {
                return OversizedSegment;
            }

            byte[]? body;
            try
            {
                body = await ReadWholeAsync(response, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (response.Content.Headers.ContentLength is null && deadline.IsCancellationRequested)
            {
                // No length, and bytes still coming at the deadline: a stream, not a file. (One that went quiet is a
                // stall like any other, below.)
                return UnsizedSegment;
            }

            if (body is null && response.Content.Headers.ContentLength is null)
            {
                return UnsizedSegment;
            }

            if (body is not null)
            {
                Measure(upstream.AbsoluteUri, body.Length);
                MeasureSkew(upstream.AbsoluteUri, body);

                // Dropped when its time is up even if nobody asks for a segment again (the last viewer left).
                _ = Task.Delay(XtreamSegmentKeep + TimeSpan.FromSeconds(5)).ContinueWith(
                    _ => { if (_xtreamSegments.TryGetValue(upstream.AbsoluteUri, out var kept) && _clock.GetUtcNow() - kept.At > XtreamSegmentKeep) { _xtreamSegments.TryRemove(new KeyValuePair<string, XtreamSegmentFetch>(upstream.AbsoluteUri, kept)); } },
                    TaskScheduler.Default);
            }

            return body is not null ? new WholeSegment(HttpStatusCode.OK, body, 0) : OversizedSegment;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new WholeSegment(HttpStatusCode.BadGateway, null, 0, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return new WholeSegment(HttpStatusCode.GatewayTimeout, null, 0, "the IPTV server stalled");
        }
    }

    /// <summary>
    /// The playlist at <paramref name="upstream"/>, rewritten (and numbered by <paramref name="numbers"/>, when given),
    /// with the address it was finally read from (after a redirect or a master playlist).
    /// </summary>
    private async Task<(PlaylistResult Result, Uri Playlist)> FetchXtreamPlaylistAsync(Uri upstream, Func<string, string> mapSegment, TimeSpan within, RestartNumbers? numbers, CancellationToken cancellationToken, Func<string, string>? asAsked = null, string? channel = null)
    {
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Stream URL must be http(s).", nameof(upstream));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(within);
        var uri = upstream;
        try
        {
            // At most one hop: a variant that is itself a master playlist is not followed further.
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", _identity.UserAgent);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

                // Relative segment URIs resolve against where the playlist actually came from, after any redirect.
                uri = response.RequestMessage?.RequestUri ?? uri;
                if (!response.IsSuccessStatusCode)
                {
                    return (new PlaylistResult(response.StatusCode, null, Why: $"answered {(int)response.StatusCode}"), uri);
                }

                // A panel that answers with the raw stream instead of a playlist never ends: stop at a playlist's size
                // (an HttpRequestException past it) rather than buffer video until the timeout.
                await response.Content.LoadIntoBufferAsync(MaxPlaylistBytes, timeout.Token).ConfigureAwait(false);

                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (!IsPlaylist(text))
                {
                    return (new PlaylistResult(HttpStatusCode.BadGateway, null, Why: "answered something that isn't a playlist"), uri);
                }

                var variant = HlsRewriter.BestVariant(text, uri);
                if (variant is null)
                {
                    var numbered = numbers?.Renumber(text) ?? text;
                    if (numbers is { Restarted: true })
                    {
                        // The stream id only: the panel's address carries the account. A feed change is said by the caller.
                        if (!numbers.Forced)
                        {
                            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(_logger, "xlive/{Id}: the IPTV panel restarted the channel; its segment numbers carry on", StreamIdOf(channel ?? uri.AbsoluteUri));
                            Live.LiveActivity.Add(Live.LiveActivityKind.Smoothed, "x" + StreamIdOf(channel ?? uri.AbsoluteUri), "the IPTV panel restarted the channel; numbering kept");
                        }


                        // A restarted channel reuses its segment names, in this list and the next ones: what is kept
                        // from its host is dropped (another channel's segments there are simply fetched once more).
                        var host = "://" + uri.Authority + "/";
                        foreach (var kept in _xtreamSegments.Keys.Where(k => k.Contains(host, StringComparison.OrdinalIgnoreCase)).ToList())
                        {
                            _xtreamSegments.TryRemove(kept, out _);
                        }

                        foreach (var ahead in _xtreamAhead.Keys.Where(k => k.Contains(host, StringComparison.OrdinalIgnoreCase)).ToList())
                        {
                            _xtreamAhead.TryRemove(ahead, out _);
                        }
                    }

                    var timed = HlsRewriter.TimedSegments(numbered, uri);
                    if (channel is not null)
                    {
                        NoteSegments(channel, timed, asAsked);
                    }

                    FetchAhead(timed.Select(t => t.Address).ToList(), asAsked);
                    return (new PlaylistResult(HttpStatusCode.OK, HlsRewriter.Rewrite(numbered, uri, mapSegment)), uri);
                }

                if (hop > 0)
                {
                    return (new PlaylistResult(HttpStatusCode.BadGateway, null), uri);
                }

                uri = new Uri(variant);
            }
        }
        catch (HttpRequestException ex)
        {
            return (new PlaylistResult(HttpStatusCode.BadGateway, null, Why: "couldn't be reached: " + ex.Message), uri);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (new PlaylistResult(HttpStatusCode.GatewayTimeout, null, Why: $"no answer within {within.TotalSeconds:0} s"), uri);
        }
    }

    /// <summary>Whether a 409 on a live session (<paramref name="key"/>, see <see cref="RouteLive"/>) may re-resolve now; starts a new backoff when it may.</summary>
    private bool ConflictMayReResolve(string key)
    {
        var now = _clock.GetUtcNow();
        if (_conflictUntil.TryGetValue(key, out var until) && now < until)
        {
            return false;
        }

        _conflictUntil[key] = now + ConflictBackoff;
        return true;
    }

    /// <summary>
    /// Which client resolves <paramref name="channel"/>'s live session and the key it is cached under: without a pool,
    /// the main client and the channel itself; with one, the identity the pool gave the channel for this request, keyed by
    /// both (a session is one identity's license). <c>null</c> when the pool gives none (see
    /// <see cref="LiveIdentityPool.Acquire"/>). A route from a pool must be handed back with <see cref="LeaveRoute"/>.
    /// </summary>
    private LiveRoute? RouteLive(string channel, bool playlist)
    {
        if (_pool is null)
        {
            return new LiveRoute(channel, _resolver, null);
        }

        if (_pool.Acquire(channel, _clock.GetUtcNow(), playlist) is not { } lease)
        {
            return null;
        }

        var key = channel + "#" + lease.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // A session cached under this key before the channel got the identity is from an earlier turn: the identity has
        // played another channel since, so that license is gone. One resolved since (by a concurrent request) is kept.
        _live.ForgetResolvedBefore(key, lease.Since);

        return new LiveRoute(key, lease.Resolver, lease);
    }

    // An IPTV channel's stream id from its panel address (".../live/user/pass/123.m3u8" -> "123").
    private static string StreamIdOf(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? Path.GetFileNameWithoutExtension(uri.AbsolutePath) : "?";

    /// <summary>The portal channels holding a portal identity now (all of them on the main client without a pool: none).</summary>
    public IReadOnlyDictionary<string, int> LiveHolders()
        => _pool?.Holders(_clock.GetUtcNow()) ?? new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>
    /// Whether a portal channel could be played now without taking anyone's license: a free healthy identity of the pool.
    /// Without a pool there's one license, and this can't tell whether someone uses it: false.
    /// </summary>
    public bool HasFreeLiveIdentity() => _pool?.HasHealthyFree(_clock.GetUtcNow()) == true;

    /// <summary>How many portal channels can play at once: the pool's identities, or one (the main client) without a pool.</summary>
    public int LiveIdentityCount => _pool?.Count ?? 1;

    /// <summary>Gives <paramref name="channel"/>'s portal identity back now (after a check), when no request of it is running.</summary>
    public bool ReleaseLiveIdentity(string channel) => _pool?.Release(channel) == true;

    private void LeaveRoute(LiveRoute route)
    {
        if (route.Lease is { } lease)
        {
            _pool?.Leave(lease, _clock.GetUtcNow());
        }
    }

    /// <summary>The cached live session for <paramref name="route"/>, resolving it with the route's identity if needed.</summary>
    private async Task<LiveStream> LiveSessionAsync(string channel, LiveRoute route, CancellationToken cancellationToken)
    {
        try
        {
            return await _live.GetAsync(
                route.Key,
                ct => _pool is not null && route.Lease is { } lease ? _pool.ResolveAsync(lease, ct) : route.Resolver.ResolveLiveAsync(channel, ct),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PortalException ex) when (_pool is not null && route.Lease is { } lease && PortalClient.IdentityFailurePause(ex) is { } pause)
        {
            // This identity can't play (signed out elsewhere, say): avoided for a while, and the channel moves off it. A
            // fault of the channel or of the network is not held against the identity.
            _pool.Failed(lease, _clock.GetUtcNow(), pause);
            throw;
        }
    }

    private sealed record LiveRoute(string Key, IStreamResolver Resolver, LiveLease? Lease);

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

    /// <summary>
    /// A portal live segment read whole (<see cref="FetchWholeSegmentAsync"/>), on the identity its channel holds for the
    /// whole read: a channel reading a slow segment still has a request in progress, so the pool never hands its identity
    /// to another channel meanwhile. A segment whose channel moved to another identity while it waited is tried once on
    /// the new one.
    /// </summary>
    public async Task<WholeSegment> FetchLiveSegmentAsync(string channel, Uri upstream, CancellationToken cancellationToken)
    {
        RequireSafeId(channel);
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Segment URL must be http(s).", nameof(upstream));
        }

        for (var move = 0; ; move++)
        {
            if (RouteLive(channel, playlist: false) is not { } route)
            {
                // No Problem: the pool logs refusals itself, once a minute per channel (one per segment would flood the log).
                return new WholeSegment(HttpStatusCode.ServiceUnavailable, null, 0);
            }

            try
            {
                return await FetchWholeSegmentAsync(ct => OpenSegmentOnRouteAsync(channel, upstream, route, ct), cancellationToken).ConfigureAwait(false);
            }
            catch (PortalException ex) when (move == 0
                && (ex is LiveIdentityLostException || (PortalClient.IsIdentityError(ex) && _pool is { } pool && pool.HasHealthyFree(_clock.GetUtcNow()))))
            {
                // The channel moved off this identity meanwhile, or this identity just failed and a healthy one is free:
                // once more on the identity the channel gets now, rather than losing the segment.
            }
            finally
            {
                LeaveRoute(route);
            }
        }
    }

    public async Task<HttpResponseMessage> OpenSegmentAsync(string channel, Uri upstream, CancellationToken cancellationToken)
    {
        RequireSafeId(channel);
        if (upstream.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Segment URL must be http(s).", nameof(upstream));
        }

        // A segment keeps the identity its channel holds, or takes a healthy free one (after a rebuild the pool starts
        // empty), but never pushes another channel out: playlists do that.
        if (RouteLive(channel, playlist: false) is not { } route)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        try
        {
            return await OpenSegmentOnRouteAsync(channel, upstream, route, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            LeaveRoute(route);
        }
    }

    private async Task<HttpResponseMessage> OpenSegmentOnRouteAsync(string channel, Uri upstream, LiveRoute route, CancellationToken cancellationToken)
    {
        var session = await LiveSessionAsync(channel, route, cancellationToken).ConfigureAwait(false);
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
                _live.Invalidate(route.Key, session);
                session = await LiveSessionAsync(channel, route, cancellationToken).ConfigureAwait(false);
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
    /// A live segment read whole before any of it is relayed, fetched again from the start when the CDN breaks off or
    /// stalls part-way (up to <see cref="SegmentAttempts"/> fetches; a stall is <see cref="SegmentBodyTimeout"/> without a byte).
    /// </summary>
    /// <remarks>
    /// Relaying a segment as it arrived let a break reach ffmpeg as a short segment; ffmpeg's HLS demuxer then fetches
    /// that segment again from its first byte and feeds the already-read audio a second time, so the copied audio track
    /// goes several seconds back in time ("Non-monotonic DTS"; measured 2026-12-08: 3 re-reads in 4 minutes of one live
    /// channel). An Android TV player then stutters and restarts the channel ("Unexpected audio track timestamp
    /// discontinuity"). A whole segment, or none, never repeats data. <paramref name="open"/> sends the request and has its
    /// own retries (<see cref="OpenSegmentAsync"/>), so a failure to open at all propagates. A non-success answer is
    /// returned as is, with no body. Portal live channels only: an IPTV panel may list an endless stream as a "segment".
    /// </remarks>
    public async Task<WholeSegment> FetchWholeSegmentAsync(Func<CancellationToken, Task<HttpResponseMessage>> open, CancellationToken cancellationToken)
    {
        // Armed once the first fetch has answered (below): the first open has OpenSegmentAsync's own retries and budget.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? lastBreak = null;
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await open(attempt == 0 ? cancellationToken : deadline.Token).ConfigureAwait(false);
                if (attempt == 0)
                {
                    deadline.CancelAfter(SegmentDeadline);
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new WholeSegment(response.StatusCode, null, attempt, lastBreak is null ? null : $"upstream answered {(int)response.StatusCode} after {attempt} break(s) (last: {lastBreak})");
                }

                if (response.Content.Headers.ContentLength is > MaxWholeSegment)
                {
                    return new WholeSegment(HttpStatusCode.BadGateway, null, attempt, $"segment of {response.Content.Headers.ContentLength} bytes is over the {MaxWholeSegment}-byte limit");
                }

                var body = await ReadWholeAsync(response, deadline.Token).ConfigureAwait(false);
                return body is null
                    ? new WholeSegment(HttpStatusCode.BadGateway, null, attempt, $"segment is over the {MaxWholeSegment}-byte limit")
                    : new WholeSegment(response.StatusCode, body, attempt, lastBreak);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new WholeSegment(HttpStatusCode.GatewayTimeout, null, attempt, $"no whole segment within {SegmentDeadline.TotalSeconds:0} s" + (lastBreak is null ? string.Empty : $" (last break: {lastBreak})"));
            }
            catch (Exception ex) when (IsSegmentBreak(ex, cancellationToken) && (response is not null || attempt > 0))
            {
                // The body broke off or stalled, or reopening after that failed (the first open's own failures are the
                // opener's to retry -- OpenSegmentAsync does -- and propagate). Fetched again from the start.
                lastBreak = ex.Message;
                if (attempt + 1 >= SegmentAttempts)
                {
                    return new WholeSegment(HttpStatusCode.BadGateway, null, attempt + 1, lastBreak);
                }
            }
            finally
            {
                response?.Dispose();
            }

            try
            {
                await Task.Delay(SegmentRetryDelay, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new WholeSegment(HttpStatusCode.GatewayTimeout, null, attempt + 1, $"no whole segment within {SegmentDeadline.TotalSeconds:0} s (last break: {lastBreak})");
            }
        }
    }

    private static bool IsSegmentBreak(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>
    /// A response's whole body; null when it is bigger than <see cref="MaxWholeSegment"/>. Throws
    /// <see cref="IOException"/> when the body ends short of its announced length (a connection closed early can end
    /// without an error), and <see cref="OperationCanceledException"/> when no byte arrives for
    /// <see cref="SegmentBodyTimeout"/> -- a stall, not a slow transfer: every chunk read restarts the clock. Without an
    /// announced length (chunked, or a body delimited by closing the connection) a clean early close can't be told from
    /// the end; the portal's CDN announces one.
    /// </summary>
    private static async Task<byte[]?> ReadWholeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var announced = response.Content.Headers.ContentLength;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(SegmentBodyTimeout);
        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);

        if (announced is { } exact and > 0)
        {
            // The announced size: read straight into it, no growing buffer and no copy.
            var body = new byte[exact];
            var filled = 0;
            int read;
            while (filled < body.Length && (read = await stream.ReadAsync(body.AsMemory(filled), stall.Token).ConfigureAwait(false)) > 0)
            {
                filled += read;
                stall.CancelAfter(SegmentBodyTimeout);
            }

            return filled == body.Length ? body : throw new IOException($"segment ended at {filled} of {exact} bytes");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(chunk, stall.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > MaxWholeSegment)
            {
                return null;
            }

            buffer.Write(chunk, 0, n);
            stall.CancelAfter(SegmentBodyTimeout);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Hands the proxy a VOD session the channel just resolved for PlaybackInfo, so the probe and ffmpeg that follow
    /// reuse it instead of asking the portal again. A session the CDN rejects is still re-resolved (see <see cref="OpenVodAsync"/>).
    /// </summary>
    public void SeedVod(string contentId, string seriesId, VodStream stream) => _vod.Seed(contentId + "|" + seriesId, stream);

    /// <summary>
    /// A VOD session already resolved for this title and still fresh (a warm-up's, or an earlier start's), so a start
    /// can skip the portal; null when there's none. Never resolves.
    /// </summary>
    public VodStream? FreshVod(string contentId, string seriesId)
        => _vod.TryGetFresh(contentId + "|" + seriesId, out var stream) ? stream : null;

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
        CancellationToken cancellationToken,
        string? reader = null)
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
                // Every request that goes out, whatever its method and whether or not it is the one returned.
                PortalMeter.Add(PortalMeter.CdnRequests, PortalMeter.Feature ?? reader);
                response = await SendForHeadersAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectFailure(ex, cancellationToken) && ++connectFailures < VodConnectAttempts)
            {
                // Nothing has reached the player yet, and a GET/HEAD is safe to repeat: try a fresh connection.
                continue;
            }

            if (!renewedAuth && (IsAuthFailure(response.StatusCode) || IsStaleVodSession(response.StatusCode)))
            {
                renewedAuth = true;
                response.Dispose();
                _vod.Invalidate(key, session);
                _resolver.ForgetVodRoute();
                continue;
            }

            return response;
        }
    }

    /// <summary>
    /// A VOD answer that may only mean the cached session went stale (a license replaced or expired after a long pause
    /// answers 404/409/410 on some edges, not 401/403): worth one fresh session before it reaches the player, or every
    /// seek and resume would fail until the cached session ages out.
    /// </summary>
    internal static bool IsStaleVodSession(System.Net.HttpStatusCode status)
        => status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.Gone;

    /// <summary>
    /// Fetches a poster from the portal's public image CDN. Unlike video, images need no Content-Auth/license --
    /// confirmed live 2026-09-23 (<c>curl -I</c> on a poster URL with no headers at all returns 200). The caller
    /// streams the body and disposes the response; the controller normalizes the CDN's non-standard
    /// <c>image/jpg</c> Content-Type on the way out.
    /// </summary>
    public async Task<HttpResponseMessage> OpenImageAsync(Uri upstream, CancellationToken cancellationToken)
    {
        if (upstream.Scheme is not ("http" or "https") || IsLocalHost(upstream))
        {
            // Poster URLs come from the portal's JSON; this server's own or LAN addresses are never a poster.
            throw new ArgumentException("Image URL must be a public http(s) address.", nameof(upstream));
        }

        // A literal host is covered above; for a DNS name, reject if it resolves to a private/loopback address, so a
        // portal-supplied hostname can't point the fetch at the LAN. Best-effort: HttpClient resolves again when it
        // connects, so this is not a complete DNS-rebinding defense (a hostile resolver could answer differently for
        // that second lookup); it does stop a host that simply resolves to the LAN. A full fix would pin the connect
        // address, which this shared client (also used for the portal/CDN, which may be on a private range) can't do.
        // A resolution failure (including a malformed/over-long host) is left to the HTTP call, as before.
        if (!IPAddress.TryParse(upstream.Host.Trim('[', ']'), out _))
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(upstream.Host, cancellationToken).ConfigureAwait(false);
                if (addresses.Any(IsLocalAddress))
                {
                    throw new ArgumentException("Image URL must be a public http(s) address.", nameof(upstream));
                }
            }
            catch (Exception ex) when (ex is not ArgumentException { ParamName: nameof(upstream) } && ex is not OutOfMemoryException)
            {
                // Couldn't resolve (DNS failure, malformed host, cancellation): fall through and let the HTTP request
                // report it, as before. The guard's own rejection above is rethrown.
            }
        }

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

        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IsLocalAddress(ip);
    }

    /// <summary>Whether an IP is loopback, link-local or in a private/CGNAT range (checked against resolved addresses too).</summary>
    internal static bool IsLocalAddress(IPAddress ip)
    {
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

/// <summary>
/// A live segment read whole (<see cref="PortalitoProxyService.FetchWholeSegmentAsync"/>): the status to relay, the body
/// when it is a success, how many earlier fetches broke off before this one, and why the last one broke (or why there
/// is no body).
/// </summary>
public sealed record WholeSegment(System.Net.HttpStatusCode Status, byte[]? Body, int Refetches, string? Problem = null);
