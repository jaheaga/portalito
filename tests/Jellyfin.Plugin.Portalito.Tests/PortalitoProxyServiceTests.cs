using System.Net;
using System.Text;
using Jellyfin.Plugin.Portalito.Crypto;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

internal sealed record CapturedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

internal sealed class FakeUpstream : HttpMessageHandler
{
    public List<CapturedRequest> Requests { get; } = new();

    public Func<CapturedRequest, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var captured = new CapturedRequest(request.Method, request.RequestUri!, headers);
        Requests.Add(captured);
        return Task.FromResult(Respond(captured));
    }
}

/// <summary>A response body that delivers its first <c>breakAfter</c> bytes and then fails (or, <c>quietly</c>, just ends), announcing the full length.</summary>
internal sealed class BreakingContent : HttpContent
{
    private readonly byte[] _bytes;
    private readonly int _breakAfter;
    private readonly bool _quietly;

    public BreakingContent(byte[] bytes, int breakAfter, bool quietly = false)
    {
        _bytes = bytes;
        _breakAfter = breakAfter;
        _quietly = quietly;
        Headers.ContentLength = bytes.Length;
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new BreakingStream(_bytes, _breakAfter, _quietly));

    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => throw new NotSupportedException();

    protected override bool TryComputeLength(out long length)
    {
        length = _bytes.Length;
        return true;
    }

    private sealed class BreakingStream(byte[] bytes, int breakAfter, bool quietly) : MemoryStream(bytes, 0, breakAfter)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            return read > 0 || quietly ? read : throw new IOException("connection reset by peer");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = base.Read(buffer.Span);
            return read > 0 || quietly ? ValueTask.FromResult(read) : ValueTask.FromException<int>(new IOException("connection reset by peer"));
        }
    }
}

internal sealed class FakeResolver : IStreamResolver
{
    public int LiveCalls { get; private set; }

    public int VodCalls { get; private set; }

    public string? LastVodSeries { get; private set; }

    public int RouteForgets { get; private set; }

    public void ForgetVodRoute() => RouteForgets++;

    public Func<int, LiveStream> Live { get; set; } = _ => throw new InvalidOperationException("no live session scripted");

    public Func<int, VodStream> Vod { get; set; } = _ => throw new InvalidOperationException("no vod session scripted");

    public Task<LiveStream> ResolveLiveAsync(string channelCode, CancellationToken cancellationToken)
        => Task.FromResult(Live(++LiveCalls));

    public Task<VodStream> ResolveVodAsync(string contentId, string seriesContentId, CancellationToken cancellationToken)
    {
        LastVodSeries = seriesContentId;
        return Task.FromResult(Vod(++VodCalls));
    }
}

public class PortalitoProxyServiceTests
{
    // Synthetic token + moment; expected Content-Auth is computed from the same test signer, never a captured value.
    private const string Token = "00112233445566778899aabbccddeeff";
    private const long KatMoment = 1786228951248L;
    private const string BaseAuth = "user_id=1&sign_type=cfl&token=" + Token;
    private static readonly IContentAuthSigner ContentAuth = TestContentAuth.Signer();
    private const string ProxyBase = "http://127.0.0.1:8096";

    private readonly ManualClock _clock = new(DateTimeOffset.FromUnixTimeMilliseconds(KatMoment));
    private readonly FakeUpstream _upstream = new();
    private readonly FakeResolver _resolver = new();
    private readonly ProxyUrlSigner _signer;
    private readonly PortalitoProxyService _service;

    public PortalitoProxyServiceTests()
    {
        _signer = new ProxyUrlSigner("unit-test-secret", ProxyBase, _clock);
        _service = new PortalitoProxyService(
            new HttpClient(_upstream),
            _resolver,
            _signer,
            ContentAuth,
            new ProxyIdentity("com.example.app", "12345", "ua"),
            _clock);
        _service.Delay = (wait, _) => { _clock.Now += wait; return Task.CompletedTask; };
        _service.XtreamFetchAhead = false; // the tests below count the requests a player causes
        _resolver.Live = _ => new LiveStream("chan1", "cfl.test", BaseAuth, "LIC-live", Token, null);
        _resolver.Vod = _ => new VodStream("MEDIA123", "vod.test", "vod-auth-base", "LIC-vod", null);
    }

    private static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(text, Encoding.UTF8) };

    // ---- live playlist ----

    [Fact]
    public async Task Playlist_is_fetched_with_the_kat_signed_content_auth_and_player_headers()
    {
        _upstream.Respond = _ => Text("#EXTM3U\n");

        await _service.GetLivePlaylistAsync("chan1", default);

        var req = Assert.Single(_upstream.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("http://cfl.test/live/chan1.m3u8", req.Uri.ToString());
        Assert.Equal(
            ContentAuth.BuildContentAuth(BaseAuth, Token, KatMoment),
            req.Header("Content-Auth"));
        Assert.Equal("LIC-live", req.Header("Content-License"));
        Assert.Equal("ua", req.Header("User-Agent"));
        Assert.Equal("com.example.app", req.Header("App"));
        Assert.Equal("12345", req.Header("App-Version"));
        Assert.Equal("0", req.Header("X-Buffer"));
    }

    [Fact]
    public async Task Playlist_is_requested_under_the_signals_play_code_not_the_channel_code()
    {
        // The license authorizes the signal named by playCode; asking for the channel code with it is a 401
        // (the reference client, measured: cx-EXAMPLE is served as cx-2EF7E10E40C1ac19D6A9F3ED4CD2).
        _resolver.Live = _ => new LiveStream("cx-EXAMPLE", "cfl.test", BaseAuth, "LIC-live", Token, null, "cx-2EF7E10E40C1ac19D6A9F3ED4CD2");
        _upstream.Respond = _ => Text("#EXTM3U\n");

        await _service.GetLivePlaylistAsync("cx-EXAMPLE", default);

        Assert.Equal("http://cfl.test/live/cx-2EF7E10E40C1ac19D6A9F3ED4CD2.m3u8", Assert.Single(_upstream.Requests).Uri.ToString());
    }

    [Fact]
    public async Task Playlist_segments_are_rewritten_to_verifiable_proxy_urls()
    {
        _upstream.Respond = _ => Text(
            "#EXTM3U\n#EXTINF:4,\nhttp://tdgao.test/live/chan1/a.ts\n#EXTINF:4,\nhttp://nmbde.test/live/chan1/b.ts\n");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        var lines = result.Body!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var segLines = lines.Where(l => l.StartsWith(ProxyBase, StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, segLines.Length);
        Assert.DoesNotContain(lines, l => l.StartsWith("http://tdgao", StringComparison.Ordinal) || l.StartsWith("http://nmbde", StringComparison.Ordinal));

        var q = System.Web.HttpUtility.ParseQueryString(new Uri(segLines[0]).Query);
        Assert.Equal("http://tdgao.test/live/chan1/a.ts", q["u"]);
        Assert.True(_signer.VerifySegment(q["c"]!, q["u"]!, long.Parse(q["e"]!), q["s"]));
    }

    [Fact]
    public async Task Playlist_session_is_cached_across_fetches()
    {
        _upstream.Respond = _ => Text("#EXTM3U\n");

        await _service.GetLivePlaylistAsync("chan1", default);
        await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(1, _resolver.LiveCalls);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Playlist_upstream_error_status_is_returned_without_a_body()
    {
        _upstream.Respond = _ => Text("nope", HttpStatusCode.NotFound);

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.NotFound, result.Status);
        Assert.Null(result.Body);
    }

    // ---- Xtream live playlist ----

    [Fact]
    public async Task Xtream_playlist_rewrites_segments_and_uses_a_plain_user_agent_without_portal_auth()
    {
        _upstream.Respond = _ => Text(
            "#EXTM3U\n#EXTINF:4,\nhttp://cdn.test/live/9/a.ts\n#EXTINF:4,\nhttp://cdn.test/live/9/b.ts\n");

        var upstream = new Uri("http://panel.test/live/u/p/9.m3u8");
        var result = await _service.GetXtreamPlaylistAsync(
            upstream, url => _signer.XtreamSegmentUrl(url, PortalitoProxyService.SegmentUrlValidity), default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        var lines = result.Body!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var segLines = lines.Where(l => l.StartsWith(ProxyBase + "/Portalito/xseg.ts", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, segLines.Length);
        Assert.DoesNotContain(lines, l => l.StartsWith("http://cdn.test", StringComparison.Ordinal));

        var q = System.Web.HttpUtility.ParseQueryString(new Uri(segLines[0]).Query);
        Assert.Equal("http://cdn.test/live/9/a.ts", q["u"]);
        Assert.True(_signer.VerifyXtreamSegment(q["u"]!, long.Parse(q["e"]!), q["s"]));

        // Plain fetch: the plugin's User-Agent, and none of the portal's Content-Auth/License/App headers.
        var req = Assert.Single(_upstream.Requests);
        Assert.Equal("http://panel.test/live/u/p/9.m3u8", req.Uri.ToString());
        Assert.Equal("ua", req.Header("User-Agent"));
        Assert.Null(req.Header("Content-Auth"));
        Assert.Null(req.Header("Content-License"));
    }

    [Fact]
    public async Task Xtream_playlist_follows_a_master_to_its_best_variant()
    {
        _upstream.Respond = req => req.Uri.AbsolutePath.EndsWith("9.m3u8", StringComparison.Ordinal)
            ? Text("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000\nhttp://panel.test/live/u/p/9_low.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=4000000\nhttp://panel.test/live/u/p/9_hi.m3u8\n")
            : Text("#EXTM3U\n#EXTINF:4,\nhttp://cdn.test/hi/a.ts\n");

        var result = await _service.GetXtreamPlaylistAsync(
            new Uri("http://panel.test/live/u/p/9.m3u8"), url => _signer.XtreamSegmentUrl(url, PortalitoProxyService.SegmentUrlValidity), default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal("http://panel.test/live/u/p/9_hi.m3u8", _upstream.Requests[^1].Uri.ToString()); // highest bandwidth
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(result.Body!.Split('\n').First(l => l.Contains("xseg.ts"))).Query);
        Assert.Equal("http://cdn.test/hi/a.ts", q["u"]);
    }

    // The panel as measured: the account's address redirects to a new session address every time it is asked.
    private void ScriptPanel(Func<Uri, HttpResponseMessage?>? session = null)
    {
        var opened = 0;
        _upstream.Respond = req =>
        {
            if (req.Uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal))
            {
                var redirected = Text("#EXTM3U\n#EXTINF:4,\n/hls/a.ts\n");
                redirected.RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://panel.test/session{++opened}"));
                return redirected;
            }

            return session?.Invoke(req.Uri) ?? Text("#EXTM3U\n#EXTINF:4,\n/hls/b.ts\n");
        };
    }

    private Task<PlaylistResult> XtreamLive(string channel = "9")
        => _service.GetXtreamLivePlaylistAsync(
            channel,
            new[] { new Uri($"http://panel.test/live/u/p/{channel}.m3u8"), new Uri($"http://panel.test/live/u/p/{channel}.ts") },
            url => url,
            default);

    [Fact]
    public async Task Xtream_live_viewers_of_a_channel_share_one_panel_session()
    {
        ScriptPanel();

        var first = await XtreamLive();
        Assert.Contains("http://panel.test/hls/a.ts", first.Body);
        // Another viewer right away: the same answer, without asking the panel.
        Assert.Equal(first.Body, (await XtreamLive()).Body);
        Assert.Single(_upstream.Requests);

        // Later reloads ask the session's own address, never the account's again.
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        Assert.Contains("http://panel.test/hls/b.ts", (await XtreamLive()).Body);
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        Assert.Equal(
            new[] { "http://panel.test/live/u/p/9.m3u8", "http://panel.test/session1", "http://panel.test/session1" },
            _upstream.Requests.Select(r => r.Uri.ToString()));

        // Another channel has its own.
        await XtreamLive("12");
        Assert.Equal("http://panel.test/live/u/p/12.m3u8", _upstream.Requests[^1].Uri.ToString());
    }

    [Fact]
    public async Task Xtream_live_session_that_stops_answering_is_replaced_within_the_request()
    {
        var gone = false;
        ScriptPanel(uri => gone && uri.AbsolutePath == "/session1" ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null);
        await XtreamLive();

        gone = true;
        _clock.Now += TimeSpan.FromSeconds(10);
        var result = await XtreamLive();

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(
            new[] { "http://panel.test/live/u/p/9.m3u8", "http://panel.test/session1", "http://panel.test/live/u/p/9.m3u8" },
            _upstream.Requests.Select(r => r.Uri.ToString()));
        _clock.Now += TimeSpan.FromSeconds(10);
        await XtreamLive();
        Assert.Equal("http://panel.test/session2", _upstream.Requests[^1].Uri.ToString());
    }

    [Fact]
    public async Task Xtream_live_session_whose_playlist_stops_moving_is_replaced_and_numbers_go_on()
    {
        // The panel restarted the channel: the old session lists the same segments for good, a new one starts from 0.
        var opened = 0;
        var why = new List<string>();
        _upstream.Respond = req =>
        {
            if (req.Uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal))
            {
                var list = Text(++opened == 1
                    ? "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:10,\n/hls/a/9_7.ts\n#EXTINF:10,\n/hls/b/9_8.ts\n"
                    : "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10,\n/hls/n/9_0.ts\n");
                list.RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://panel.test/session{opened}"));
                return list;
            }

            return Text("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:10,\n/hls/a/9_7.ts\n#EXTINF:10,\n/hls/b/9_8.ts\n");
        };
        Task<PlaylistResult> Ask() => _service.GetXtreamLivePlaylistAsync(
            "9", new[] { new Uri("http://panel.test/live/u/p/9.m3u8") }, url => url, default, why.Add);

        await Ask();
        _clock.Now += TimeSpan.FromSeconds(10);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:7", (await Ask()).Body); // late, not yet given up
        Assert.Empty(why);

        _clock.Now += TimeSpan.FromSeconds(10);
        var restarted = await Ask();

        Assert.Equal(new[] { "nothing new for 20 s" }, why);
        Assert.Equal("http://panel.test/live/u/p/9.m3u8", _upstream.Requests[^1].Uri.ToString());
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:9", restarted.Body); // right after 7 and 8
        Assert.Contains("http://panel.test/hls/n/9_0.ts", restarted.Body);
    }

    // Channel 9 lists the same two segments for good (from 7); its backup, channel 10, is moving (from 500). The backup
    // starts with a one-segment ended list when tenthEnded is above 0, that many times.
    private (List<string> Why, List<string?> Went, Func<Task<PlaylistResult>> Ask) StallingChannelWithBackup(int tenthEnded = 0, bool ownFails = false)
    {
        var why = new List<string>();
        var went = new List<string?>();
        var ended = tenthEnded;
        var tenthAsked = 0;
        _upstream.Respond = req =>
        {
            // Channel 10's account address (/live/u/p/10.m3u8) or its session (/s10).
            var tenth = req.Uri.AbsolutePath.Contains("10", StringComparison.Ordinal);
            if (!tenth && ownFails)
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            if (tenth)
            {
                tenthAsked++;
            }

            var list = Text(tenth
                ? ended-- > 0 ? "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10,\n/hls/z/10_start.ts\n#EXT-X-ENDLIST\n"
                    : $"#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:{500 + tenthAsked}\n#EXTINF:10,\n/hls/z/10_{500 + tenthAsked}.ts\n#EXTINF:10,\n/hls/z/10_{501 + tenthAsked}.ts\n"
                : "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:10,\n/hls/a/9_7.ts\n#EXTINF:10,\n/hls/b/9_8.ts\n");
            list.RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri(tenth ? "http://panel.test/s10" : "http://panel.test/s9"));
            return list;
        };
        IReadOnlyList<(string Key, Uri Playlist)> Backups() => new[] { ("10", new Uri("http://panel.test/live/u/p/10.m3u8")) };
        _service.Delay = (wait, _) =>
        {
            _clock.Now += wait; // waits pass on the test's clock
            return Task.CompletedTask;
        };
        return (why, went, () => _service.GetXtreamLivePlaylistAsync(
            "9", new[] { new Uri("http://panel.test/live/u/p/9.m3u8") }, url => url, default, why.Add, backups: Backups, switched: went.Add));
    }

    [Fact]
    public async Task Xtream_live_channel_that_stalls_goes_over_to_a_backup_feed_numbers_carrying_on_and_the_join_marked()
    {
        var (why, went, ask) = StallingChannelWithBackup();

        await ask();
        _clock.Now += TimeSpan.FromSeconds(20);
        var switched = await ask();

        Assert.Equal(new[] { "nothing new for 20 s" }, why);
        Assert.Equal(new string?[] { "10" }, went);
        Assert.Contains("http://panel.test/hls/z/10_501.ts", switched.Body);

        // Right after 7 and 8, not the backup's own 501: players following the numbers neither jump nor go back.
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:9\n", switched.Body);
        var lines = switched.Body!.Split('\n');
        Assert.Equal("#EXT-X-DISCONTINUITY", lines[Array.FindIndex(lines, l => l.StartsWith("#EXTINF", StringComparison.Ordinal)) - 1]);
        Assert.Single(lines, l => l == "#EXT-X-DISCONTINUITY");
    }

    [Fact]
    public async Task A_backup_feed_starting_with_an_ended_list_is_asked_again_before_viewers_get_it()
    {
        var (_, went, ask) = StallingChannelWithBackup(tenthEnded: 2);

        await ask();
        _clock.Now += TimeSpan.FromSeconds(20);
        var switched = await ask();

        Assert.Equal(new string?[] { "10" }, went);
        Assert.DoesNotContain("#EXT-X-ENDLIST", switched.Body);
        Assert.DoesNotContain("10_start", switched.Body);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:9\n", switched.Body); // the turned-down lists moved no numbers
    }

    [Fact]
    public async Task A_backup_that_stays_ended_is_turned_down_and_the_own_feed_keeps_its_numbers()
    {
        var (_, went, ask) = StallingChannelWithBackup(tenthEnded: 9);

        await ask();
        _clock.Now += TimeSpan.FromSeconds(20);
        var back = await ask();

        Assert.Empty(went);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:7\n", back.Body); // its own feed, as numbered before
        Assert.DoesNotContain("10_", back.Body);
    }

    [Fact]
    public async Task A_channel_that_fails_to_open_stays_on_its_own_feed()
    {
        // Not a stall: the channel's own answer is what the viewer (and the live checks) must see.
        var (_, went, ask) = StallingChannelWithBackup(ownFails: true);

        var result = await ask();

        Assert.Null(result.Body);
        Assert.Empty(went);
        Assert.DoesNotContain(_upstream.Requests, r => r.Uri.AbsolutePath.Contains("/10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Xtream_live_channel_that_stays_stalled_is_not_given_a_new_session_every_time()
    {
        // Off the air: every session lists the same segments for good.
        var opened = 0;
        _upstream.Respond = req =>
        {
            var list = Text("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:10,\n/hls/a/9_7.ts\n");
            if (req.Uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal))
            {
                list.RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://panel.test/session{++opened}"));
            }

            return list;
        };

        var until = _clock.Now + TimeSpan.FromSeconds(180);
        while (_clock.Now < until)
        {
            await XtreamLive(); // held while the list has nothing new
            _clock.Now += TimeSpan.FromSeconds(5);
        }

        // The first at once, one after 16 s, then 30 s, 60 s and 120 s apart: not one every 16 s (eleven in three minutes).
        Assert.InRange(opened, 3, 4);
        Assert.Equal(TimeSpan.FromSeconds(30), PortalitoProxyService.StallRetryAfter(1));
        Assert.Equal(TimeSpan.FromSeconds(300), PortalitoProxyService.StallRetryAfter(9));
    }

    [Fact]
    public async Task Xtream_live_channel_that_cant_be_opened_answers_the_requests_behind_it_without_asking_again()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var failed = await XtreamLive();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Equal("answered 503", failed.Why);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await XtreamLive()).Status);
        Assert.Equal(4, _upstream.Requests.Count); // the two addresses, then once more after the first start failed

        _clock.Now += PortalitoProxyService.XtreamFailureHold + TimeSpan.FromSeconds(1);
        await XtreamLive();
        Assert.Equal(8, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_channel_whose_first_start_fails_is_asked_once_more_a_moment_later()
    {
        var asks = 0;
        _upstream.Respond = _ => ++asks <= 2
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Text("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10,\n/hls/9_0.ts\n");
        var before = _clock.Now;

        var result = await XtreamLive();

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Contains("9_0.ts", result.Body);
        Assert.Equal(3, _upstream.Requests.Count);
        Assert.Equal(PortalitoProxyService.XtreamColdRetryAfter, _clock.Now - before);
    }

    [Fact]
    public async Task Xtream_live_channel_whose_first_start_took_too_long_is_not_asked_again()
    {
        _upstream.Respond = _ =>
        {
            _clock.Now += TimeSpan.FromSeconds(15);
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        };

        Assert.Equal(HttpStatusCode.BadGateway, (await XtreamLive()).Status);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    // Waits for the fetches nobody awaits: until the upstream has been asked `count` times, and a moment more for any extra.
    private async Task Settled(int count)
    {
        for (var i = 0; i < 200 && _upstream.Requests.Count < count; i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(60);
    }

    private int SegmentAsks => _upstream.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal));

    private static string FourSegments(int first)
        => "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXT-X-MEDIA-SEQUENCE:" + first + "\n"
           + string.Concat(Enumerable.Range(first, 4).Select(n => $"#EXTINF:3,\n/hls/9_{n}.ts\n"));

    [Fact]
    public async Task Xtream_live_playlist_has_its_newest_segments_fetched_before_a_player_asks()
    {
        _service.XtreamFetchAhead = true;
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 7 }) }
            : Text(FourSegments(5));

        await XtreamLive();
        await Settled(4);

        // The playlist and its three newest segments, not the oldest.
        Assert.Equal(4, _upstream.Requests.Count);
        Assert.DoesNotContain(_upstream.Requests, r => r.Uri.AbsolutePath == "/hls/9_5.ts");

        // Asked for by the player, a fetched segment isn't fetched again.
        Assert.Equal(new byte[] { 7 }, (await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/9_8.ts"), default))!.Body);
        Assert.Equal(4, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_channel_is_measured_from_its_segments_and_lengths()
    {
        _service.XtreamFetchAhead = true;
        var first = 5;
        var size = 500_000; // over 2 s: 2 Mbit/s
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[size]) }
            : Text("#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:" + first + "\n"
                + string.Concat(Enumerable.Range(first, 4).Select(n => $"#EXTINF:2.000,\n/hls/9_{n}.ts\n")));
        Assert.Null(_service.XtreamLiveBitrate("9"));

        await XtreamLive();
        await Settled(4);
        Assert.Null(_service.XtreamLiveBitrate("9")); // three segments: not enough yet

        first++;
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(2_000_000, _service.XtreamLiveBitrate("9")!.Value, 1);
        Assert.Null(_service.XtreamLiveBitrate("10"));

        // A heavier segment raises it at once; a quiet stretch lets it down slowly, not to its own level.
        size = 1_000_000;
        first++;
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(4_000_000, _service.XtreamLiveBitrate("9")!.Value, 1);
        size = 50_000;
        first++;
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(3_920_000, _service.XtreamLiveBitrate("9")!.Value, 1);

        // Not for ever.
        _clock.Now += PortalitoProxyService.XtreamRateFresh + TimeSpan.FromMinutes(1);
        Assert.Null(_service.XtreamLiveBitrate("9"));
    }

    [Fact]
    public async Task Xtream_live_channel_sound_and_picture_skew_is_measured_from_its_segments()
    {
        _service.XtreamFetchAhead = true;
        var segment = TsAvSkewTests.Segment(5_000 * 90000L, 1_400 * 90000L); // sound an hour behind
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(segment) }
            : Text(FourSegments(5));
        Assert.Null(_service.XtreamAvSkew("9"));

        await XtreamLive();
        await Settled(4);

        Assert.Equal(-3600, _service.XtreamAvSkew("9")!.Value, 3);
        Assert.Null(_service.XtreamAvSkew("10"));

        // Not for ever.
        _clock.Now += PortalitoProxyService.XtreamRateFresh + TimeSpan.FromMinutes(1);
        Assert.Null(_service.XtreamAvSkew("9"));
    }

    [Fact]
    public async Task Xtream_live_segment_without_a_length_is_not_measured()
    {
        _service.XtreamFetchAhead = true;
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) }
            : Text("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXTINF:,\n/hls/9_5.ts\n#EXTINF:abc,\n/hls/9_6.ts\n/hls/9_7.ts\n");

        await XtreamLive();
        await Settled(4);
        Assert.Null(_service.XtreamLiveBitrate("9"));
    }

    [Fact]
    public async Task Xtream_live_segment_is_fetched_ahead_once_whatever_became_of_it()
    {
        _service.XtreamFetchAhead = true;
        var first = 5;
        var broken = true;
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? broken ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 7 }) }
            : Text(FourSegments(first));

        // Segments that fail aren't kept: every reload of the same list would ask for them again.
        await XtreamLive();
        await Settled(4);
        Assert.Equal(3, SegmentAsks);
        for (var i = 0; i < 4; i++)
        {
            _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
            await XtreamLive();
        }

        await Settled(0);
        Assert.Equal(3, SegmentAsks);

        // A new segment listed is one more fetch, and only one.
        first++;
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(4, SegmentAsks);

        // A list that stops moving: its segments' time to be kept ends (another fetch sweeps them out), and they are
        // still not fetched ahead again; the player that wants one fetches it.
        broken = false;
        first++;
        _clock.Now += PortalitoProxyService.XtreamPlaylistShare + TimeSpan.FromSeconds(1);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(5, SegmentAsks);
        _clock.Now += PortalitoProxyService.XtreamSegmentKeep + TimeSpan.FromSeconds(5);
        await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/other.ts"), default);
        await XtreamLive();
        await Settled(0);
        Assert.Equal(6, SegmentAsks); // "other", nothing else
        Assert.NotNull((await _service.GetXtreamSegmentAsync(new Uri($"http://panel.test/hls/9_{first + 3}.ts"), default))!.Body);
        Assert.Equal(7, SegmentAsks);

        // Remembered for its time only.
        Assert.True(PortalitoProxyService.XtreamAheadMemory > PortalitoProxyService.XtreamSegmentKeep);
    }

    [Theory]
    [InlineData("user", "pass", "/hls/tok/9_{0}.ts")]
    [InlineData("user", "pass", "9_{0}.ts?token=a%2Fb+c&x=1")]
    [InlineData("user", "pass", "http://panel.test:8080/live/user/pass/9_{0}.ts")]
    [InlineData("user", "p@ss", "http://cdn.test/live/user/p@ss/9/{0}.ts")]
    [InlineData("us er", "p ss", "http://cdn.test/live/us%20er/p%20ss/9/{0}.ts")]
    [InlineData("acc123", "pass", "http://cdn.test/live/9/{0}.ts?username=acc123&password=pass&token=x")]
    [InlineData("acc123", "p@ss", "http://cdn.test/live/9/{0}.ts?username=acc123&password=p%40ss&token=x")]
    [InlineData("acc123", "p@ss", "http://cdn.test/live/9/{0}.ts?username=acc123&password=p@ss&token=x")]
    public async Task Xtream_live_segment_fetched_ahead_is_the_one_the_players_request_finds(string user, string pass, string form)
    {
        _service.XtreamFetchAhead = true;
        var client = new Jellyfin.Plugin.Portalito.Xtream.XtreamClient(new HttpClient(), new Jellyfin.Plugin.Portalito.Xtream.XtreamOptions("http://panel.test", user, pass));
        var list = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n" + string.Concat(Enumerable.Range(5, 4).Select(n => "#EXTINF:3,\n" + string.Format(System.Globalization.CultureInfo.InvariantCulture, form, n) + "\n"));
        _upstream.Respond = req => req.Uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal)
            ? Text(list)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 7 }) };

        // As PortalitoProxyController asks for the list...
        var result = await _service.GetXtreamLivePlaylistAsync(
            "9",
            new[] { new Uri("http://panel.test/live/u/p/9.m3u8") },
            url => _signer.XtreamSegmentUrl(client.MaskCredentials(url), PortalitoProxyService.SegmentUrlValidity),
            default,
            asAsked: url => client.RestoreCredentials(client.MaskCredentials(url)));
        Assert.NotNull(result.Body);
        await Settled(4);
        Assert.Equal(4, _upstream.Requests.Count);

        // ... and as it answers a player that follows the list's newest three addresses (XtreamSegment, line for line).
        var lines = result.Body!.Split('\n').Where(l => l.Contains("/Portalito/xseg.ts?", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, lines.Length);
        foreach (var line in lines.Skip(1))
        {
            var q = System.Web.HttpUtility.ParseQueryString(new Uri(line).Query);
            Assert.True(_signer.VerifyXtreamSegment(q["u"]!, long.Parse(q["e"]!, System.Globalization.CultureInfo.InvariantCulture), q["s"]));
            Assert.True(Uri.TryCreate(client.RestoreCredentials(q["u"]!), UriKind.Absolute, out var upstreamUri));
            Assert.NotNull(await _service.GetXtreamSegmentAsync(upstreamUri!, default));
        }

        Assert.Equal(4, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_channel_that_restarts_has_its_reused_names_fetched_ahead_again()
    {
        _service.XtreamFetchAhead = true;
        var run = 1;
        _upstream.Respond = req => req.Uri.AbsolutePath.StartsWith("/hls/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new[] { (byte)run }) }
            : Text(run == 1
                ? FourSegments(5)
                : "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:3,\n/hls/9_0.ts\n#EXTINF:3,\n/hls/9_6.ts\n#EXTINF:3,\n/hls/9_7.ts\n#EXTINF:3,\n/hls/9_8.ts\n");

        await XtreamLive();
        await Settled(4);
        Assert.Equal(3, SegmentAsks); // 6, 7, 8

        // The channel starts again (its numbers go back to 0) and lists names it used before, with other contents.
        run = 2;
        _clock.Now += TimeSpan.FromSeconds(10);
        await XtreamLive();
        await Settled(8);
        Assert.Equal(6, SegmentAsks); // 6, 7, 8 again
        Assert.Equal(new byte[] { 2 }, (await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/9_7.ts"), default))!.Body);
        Assert.Equal(6, SegmentAsks);
    }

    [Fact]
    public async Task Xtream_live_channel_that_restarts_drops_the_segments_kept_under_its_reused_names()
    {
        var run = 1;
        _upstream.Respond = req => req.Uri.AbsolutePath.EndsWith(".ts", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new[] { (byte)run }) }
            : Text(run == 1
                ? "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXTINF:10,\n/hls/9_5.ts\n#EXTINF:10,\n/hls/9_6.ts\n"
                : "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:9,\n/hls/9_0.ts\n#EXTINF:9,\n/hls/9_5.ts\n");
        Task<PlaylistResult> Ask() => _service.GetXtreamLivePlaylistAsync("9", new[] { new Uri("http://panel.test/live/u/p/9.m3u8") }, url => url, default);
        var reused = new Uri("http://panel.test/hls/9_5.ts");

        await Ask();
        Assert.Equal(new byte[] { 1 }, (await _service.GetXtreamSegmentAsync(reused, default))!.Body);

        run = 2;
        _clock.Now += TimeSpan.FromSeconds(10);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:7", (await Ask()).Body);
        Assert.Equal(new byte[] { 2 }, (await _service.GetXtreamSegmentAsync(reused, default))!.Body);
    }

    [Fact]
    public async Task Xtream_live_playlist_with_nothing_new_is_held_until_the_overdue_segment_comes()
    {
        var asks = 0;
        _upstream.Respond = req =>
        {
            var late = ++asks < 4; // the opening answer and two reloads
            return Text("#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:7\n#EXTINF:10,\n/hls/9_7.ts\n" + (late ? string.Empty : "#EXTINF:10,\n/hls/9_8.ts\n"));
        };
        await XtreamLive();

        // Not overdue yet: handed out as it is.
        _clock.Now += TimeSpan.FromSeconds(8);
        Assert.DoesNotContain("9_8.ts", (await XtreamLive()).Body);

        // Overdue: asked again every 2 s until the segment is listed.
        _clock.Now += TimeSpan.FromSeconds(5);
        var before = _clock.Now;
        Assert.Contains("9_8.ts", (await XtreamLive()).Body);
        Assert.Equal(PortalitoProxyService.XtreamHoldPoll, _clock.Now - before);
        Assert.Equal(4, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_channel_left_idle_starts_a_new_session()
    {
        ScriptPanel();
        await XtreamLive();

        _clock.Now += PortalitoProxyService.XtreamSessionIdle + TimeSpan.FromSeconds(1);
        await XtreamLive();

        Assert.Equal(
            new[] { "http://panel.test/live/u/p/9.m3u8", "http://panel.test/live/u/p/9.m3u8" },
            _upstream.Requests.Select(r => r.Uri.ToString()));
    }

    [Fact]
    public async Task Xtream_live_channel_the_panel_refuses_tries_the_other_address_and_reports_the_last_answer()
    {
        _upstream.Respond = req => new HttpResponseMessage(req.Uri.AbsolutePath.EndsWith(".ts", StringComparison.Ordinal) ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable);

        var result = await XtreamLive();

        Assert.Null(result.Body);
        Assert.Equal(HttpStatusCode.Forbidden, result.Status);
        Assert.Equal(4, _upstream.Requests.Count); // both addresses, twice (a first start is asked once more)
    }

    [Fact]
    public async Task Xtream_live_segment_is_fetched_once_for_every_viewer_and_a_failed_one_again()
    {
        var bytes = new byte[] { 0x47, 1, 2, 3 };
        var fail = true;
        _upstream.Respond = req => fail
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        var a = new Uri("http://panel.test/hls/t/9_1.ts");

        Assert.Equal(HttpStatusCode.NotFound, (await _service.GetXtreamSegmentAsync(a, default))!.Status);
        fail = false;
        var first = await _service.GetXtreamSegmentAsync(a, default);
        var second = await _service.GetXtreamSegmentAsync(a, default);

        Assert.Equal(bytes, first!.Body);
        Assert.Same(first.Body, second!.Body);
        Assert.Equal(2, _upstream.Requests.Count); // the failure, then one fetch for both viewers
        Assert.Equal("ua", _upstream.Requests[^1].Header("User-Agent"));

        // Another segment is its own fetch; one kept past its time is asked again.
        await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_2.ts"), default);
        _clock.Now += PortalitoProxyService.XtreamSegmentKeep + TimeSpan.FromSeconds(1);
        await _service.GetXtreamSegmentAsync(a, default);
        Assert.Equal(4, _upstream.Requests.Count);
    }

    private static HttpResponseMessage Unsized(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(bytes)) };
        response.Content.Headers.ContentLength = null;
        return response;
    }

    [Fact]
    public async Task Xtream_live_segment_without_an_announced_length_is_still_shared_when_it_ends()
    {
        _upstream.Respond = _ => Unsized(new byte[] { 0x47, 1 });
        var a = new Uri("http://panel.test/hls/t/9_1.ts");

        var first = await _service.GetXtreamSegmentAsync(a, default);
        Assert.Equal(new byte[] { 0x47, 1 }, first!.Body);
        Assert.Same(first.Body, (await _service.GetXtreamSegmentAsync(a, default))!.Body);
        Assert.Single(_upstream.Requests);
    }

    [Fact]
    public async Task Xtream_live_segment_without_a_length_or_an_end_is_left_to_be_relayed()
    {
        _upstream.Respond = _ => Unsized(new byte[PortalitoProxyService.MaxWholeSegment + 1]);

        Assert.Null(await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_1.ts"), default));
        // The host is remembered: its next segment isn't read first just to find out.
        Assert.Null(await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_2.ts"), default));
        Assert.Single(_upstream.Requests);
        _clock.Now += PortalitoProxyService.XtreamUnsizedFor + TimeSpan.FromSeconds(1);
        await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_3.ts"), default);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_segment_over_the_whole_read_limit_is_left_to_be_relayed()
    {
        _upstream.Respond = _ =>
        {
            var big = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47 }) };
            big.Content.Headers.ContentLength = PortalitoProxyService.MaxWholeSegment + 1L;
            return big;
        };

        Assert.Null(await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_1.ts"), default));
        // Not taken for a host that gives no lengths: the next segment is asked.
        Assert.Null(await _service.GetXtreamSegmentAsync(new Uri("http://panel.test/hls/t/9_2.ts"), default));
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Xtream_live_session_opened_for_a_viewer_who_left_is_kept_for_the_next()
    {
        ScriptPanel();
        using var gone = new CancellationTokenSource();
        var respond = _upstream.Respond;
        _upstream.Respond = req => { gone.Cancel(); return respond(req); }; // the viewer gives up while the panel starts the channel

        await _service.GetXtreamLivePlaylistAsync("9", new[] { new Uri("http://panel.test/live/u/p/9.m3u8") }, url => url, gone.Token);
        _clock.Now += TimeSpan.FromSeconds(5);
        await XtreamLive();

        Assert.Equal(new[] { "http://panel.test/live/u/p/9.m3u8", "http://panel.test/session1" }, _upstream.Requests.Select(r => r.Uri.ToString()));
    }

    [Fact]
    public async Task Xtream_playlist_bigger_than_a_playlist_is_refused()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[PortalitoProxyService.MaxPlaylistBytes + 1]) };

        var result = await _service.GetXtreamPlaylistAsync(new Uri("http://panel.test/live/u/p/9.ts"), url => url, default);

        Assert.Equal(HttpStatusCode.BadGateway, result.Status);
    }

    [Fact]
    public async Task Xtream_playlist_reports_bad_gateway_when_the_upstream_is_not_a_playlist()
    {
        // A raw-TS-only panel returns stream bytes, not an m3u8: not something this HLS route can serve.
        _upstream.Respond = _ => Text("\x47\x40\x00\x10 not a playlist");

        var result = await _service.GetXtreamPlaylistAsync(
            new Uri("http://panel.test/live/u/p/9.m3u8"), url => url, default);

        Assert.Equal(HttpStatusCode.BadGateway, result.Status);
        Assert.Null(result.Body);
    }

    [Fact]
    public async Task Playlist_401_re_resolves_once_and_retries()
    {
        _resolver.Live = n => new LiveStream("chan1", "cfl" + n + ".test", BaseAuth, "LIC" + n, Token, null);
        _upstream.Respond = r => r.Uri.Host == "cfl1.test" ? Text("", HttpStatusCode.Unauthorized) : Text("#EXTM3U\n");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(2, _resolver.LiveCalls);
        Assert.Equal(new[] { "cfl1.test", "cfl2.test" }, _upstream.Requests.Select(r => r.Uri.Host));
        Assert.Equal("LIC2", _upstream.Requests[1].Header("Content-License"));
    }

    [Fact]
    public async Task Playlist_persistent_401_gives_up_after_one_retry()
    {
        _upstream.Respond = _ => Text("", HttpStatusCode.Unauthorized);

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.Unauthorized, result.Status);
        Assert.Equal(2, _resolver.LiveCalls);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Playlist_fails_over_to_an_alternate_cdn_within_one_session()
    {
        _resolver.Live = _ => new LiveStream("chan1", "cfl1.test", BaseAuth, "LIC-live", Token, null, null,
            new[] { new LiveCdn("cfl2.test", BaseAuth, Token) });
        _upstream.Respond = r => r.Uri.Host == "cfl1.test" ? Text("", HttpStatusCode.NotFound) : Text("#EXTM3U\n");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(1, _resolver.LiveCalls); // one session, not a re-resolve
        Assert.Equal(new[] { "cfl1.test", "cfl2.test" }, _upstream.Requests.Select(r => r.Uri.Host));
    }

    [Fact]
    public async Task Playlist_fails_over_past_a_cdn_that_cannot_be_reached()
    {
        // DNS failure / connection refused: an exception, not a status. It used to escape the failover loop and
        // answer 502 without ever trying the second CDN.
        _resolver.Live = _ => new LiveStream("chan1", "cfl1.test", BaseAuth, "LIC-live", Token, null, null,
            new[] { new LiveCdn("cfl2.test", BaseAuth, Token) });
        _upstream.Respond = r => r.Uri.Host == "cfl1.test" ? throw new HttpRequestException("connection refused") : Text("#EXTM3U\n");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(new[] { "cfl1.test", "cfl2.test" }, _upstream.Requests.Select(r => r.Uri.Host));
    }

    [Fact]
    public async Task Playlist_fails_over_past_a_cdn_that_times_out()
    {
        // SocketsHttpHandler's ConnectTimeout surfaces as a TaskCanceledException the caller didn't ask for.
        _resolver.Live = _ => new LiveStream("chan1", "cfl1.test", BaseAuth, "LIC-live", Token, null, null,
            new[] { new LiveCdn("cfl2.test", BaseAuth, Token) });
        _upstream.Respond = r => r.Uri.Host == "cfl1.test" ? throw new TaskCanceledException("connect timed out") : Text("#EXTM3U\n");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Playlist_with_every_cdn_unreachable_reports_a_gateway_status_instead_of_throwing()
    {
        _upstream.Respond = _ => throw new HttpRequestException("no route to host");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Null(result.Body);
        Assert.Equal(HttpStatusCode.BadGateway, result.Status);
        Assert.Equal(1, _resolver.LiveCalls);
    }

    [Fact]
    public async Task Playlist_cancelled_by_the_player_still_propagates()
    {
        using var cts = new CancellationTokenSource();
        _upstream.Respond = _ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.GetLivePlaylistAsync("chan1", cts.Token));
    }

    [Fact]
    public async Task Master_playlist_is_followed_to_its_best_variant_and_relative_segments_resolve_against_it()
    {
        _upstream.Respond = r => r.Uri.AbsolutePath switch
        {
            "/live/chan1.m3u8" => Text("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000\nlo/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=3000000\nhi/index.m3u8\n"),
            "/live/hi/index.m3u8" => Text("#EXTM3U\n#EXTINF:4,\nseg1.ts\n"),
            _ => Text("", HttpStatusCode.NotFound),
        };

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(new[] { "/live/chan1.m3u8", "/live/hi/index.m3u8" }, _upstream.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.NotNull(_upstream.Requests[1].Header("Content-Auth")); // the variant is signed like the master
        var seg = result.Body!.Split('\n').Single(l => l.StartsWith(ProxyBase, StringComparison.Ordinal));
        Assert.Equal("http://cfl.test/live/hi/seg1.ts", System.Web.HttpUtility.ParseQueryString(new Uri(seg).Query)["u"]);
    }

    [Fact]
    public async Task Playlist_remembers_the_cdn_that_worked_and_tries_it_first_next_time()
    {
        _resolver.Live = _ => new LiveStream("chan1", "cfl1.test", BaseAuth, "LIC-live", Token, null, null,
            new[] { new LiveCdn("cfl2.test", BaseAuth, Token) });
        _upstream.Respond = r => r.Uri.Host == "cfl1.test" ? Text("", HttpStatusCode.NotFound) : Text("#EXTM3U\n");

        await _service.GetLivePlaylistAsync("chan1", default);
        _upstream.Requests.Clear();
        await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal("cfl2.test", Assert.Single(_upstream.Requests).Uri.Host);
    }

    [Fact]
    public async Task Playlist_200_that_is_not_a_playlist_is_treated_as_a_failure()
    {
        // A Cloudflare error page served as 200 must not be handed to the player as a playlist.
        _upstream.Respond = _ => Text("<html>error</html>");

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Null(result.Body);
        Assert.Equal(HttpStatusCode.BadGateway, result.Status);
        Assert.Equal(1, _resolver.LiveCalls);
    }

    [Fact]
    public async Task Playlist_409_re_resolves_once_then_reports_the_conflict()
    {
        _upstream.Respond = _ => Text("", HttpStatusCode.Conflict);

        var result = await _service.GetLivePlaylistAsync("chan1", default);

        Assert.Equal(HttpStatusCode.Conflict, result.Status);
        Assert.Equal(2, _resolver.LiveCalls);
    }

    [Theory]
    [InlineData("../etc")]
    [InlineData("a/b")]
    [InlineData("a?b")]
    [InlineData("")]
    public async Task Unsafe_channel_ids_are_refused_before_any_upstream_call(string channel)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.GetLivePlaylistAsync(channel, default));
        Assert.Empty(_upstream.Requests);
        Assert.Equal(0, _resolver.LiveCalls);
    }

    // ---- live segments ----

    [Fact]
    public async Task Each_segment_request_gets_a_fresh_start_moment_and_matching_sign2()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47, 1, 2 }) };
        var seg = new Uri("http://tdgao.test/live/chan1/a.ts");

        using (await _service.OpenSegmentAsync("chan1", seg, default))
        {
        }

        _clock.Now = _clock.Now.AddMilliseconds(1234);
        using (await _service.OpenSegmentAsync("chan1", seg, default))
        {
        }

        Assert.Equal(2, _upstream.Requests.Count);
        Assert.Equal(seg, _upstream.Requests[0].Uri);
        Assert.Equal(
            ContentAuth.BuildContentAuth(BaseAuth, Token, KatMoment),
            _upstream.Requests[0].Header("Content-Auth"));

        var secondMoment = KatMoment + 1234;
        Assert.Equal(
            ContentAuth.BuildContentAuth(BaseAuth, Token, secondMoment),
            _upstream.Requests[1].Header("Content-Auth"));
        Assert.NotEqual(_upstream.Requests[0].Header("Content-Auth"), _upstream.Requests[1].Header("Content-Auth"));
        Assert.Equal(1, _resolver.LiveCalls);
    }

    [Fact]
    public async Task A_segment_the_cdn_breaks_off_is_fetched_again_and_returned_whole()
    {
        var full = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = _upstream.Requests.Count == 1 ? new BreakingContent(full, breakAfter: 400) : new ByteArrayContent(full),
        };
        var seg = new Uri("http://h.test/a.ts");

        var whole = await _service.FetchWholeSegmentAsync(ct => _service.OpenSegmentAsync("chan1", seg, ct), default);

        Assert.Equal(HttpStatusCode.OK, whole.Status);
        Assert.Equal(full, whole.Body);
        Assert.Equal(1, whole.Refetches);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task A_segment_that_ends_short_of_its_length_without_an_error_is_fetched_again()
    {
        var full = new byte[] { 0x47, 1, 2, 3, 4, 5, 6, 7 };
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = _upstream.Requests.Count == 1 ? new BreakingContent(full, breakAfter: 3, quietly: true) : new ByteArrayContent(full),
        };

        var whole = await _service.FetchWholeSegmentAsync(ct => _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), ct), default);

        Assert.Equal(full, whole.Body);
        Assert.Equal(1, whole.Refetches);
    }

    [Fact]
    public async Task A_segment_that_keeps_breaking_is_a_502_with_nothing_sent()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new BreakingContent(new byte[100], breakAfter: 10) };

        var whole = await _service.FetchWholeSegmentAsync(ct => _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), ct), default);

        Assert.Equal(HttpStatusCode.BadGateway, whole.Status);
        Assert.Null(whole.Body);
        Assert.Equal(3, _upstream.Requests.Count);
        Assert.Contains("connection reset", whole.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refetch_whose_connection_fails_is_tried_again_while_attempts_remain()
    {
        var full = new byte[] { 0x47, 1, 2, 3 };
        var opens = 0;

        var whole = await _service.FetchWholeSegmentAsync(
            _ => ++opens switch
            {
                1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new BreakingContent(full, breakAfter: 2) }),
                2 => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(full) }),
            },
            default);

        Assert.Equal(full, whole.Body);
        Assert.Equal(2, whole.Refetches);
        Assert.Equal(3, opens);
    }

    [Fact]
    public async Task A_first_open_that_fails_is_left_to_the_opener_and_not_retried_again()
    {
        var opens = 0;

        await Assert.ThrowsAsync<HttpRequestException>(() => _service.FetchWholeSegmentAsync(
            _ =>
            {
                opens++;
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("refused"));
            },
            default));

        Assert.Equal(1, opens);
    }

    [Fact]
    public async Task A_segment_error_status_comes_back_as_is_without_a_body()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new ByteArrayContent(new byte[] { 1 }) };

        var whole = await _service.FetchWholeSegmentAsync(ct => _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), ct), default);

        Assert.Equal(HttpStatusCode.Forbidden, whole.Status);
        Assert.Null(whole.Body);
    }

    [Fact]
    public async Task Segment_body_streams_through()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47, 1, 2, 3 }) };

        using var response = await _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new byte[] { 0x47, 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Segment_401_re_resolves_and_retries_with_the_new_session()
    {
        _resolver.Live = n => new LiveStream("chan1", "cfl.test", BaseAuth, "LIC" + n, Token, null);
        _upstream.Respond = r => r.Header("Content-License") == "LIC1"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47 }) };

        using var response = await _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _resolver.LiveCalls);
    }

    [Fact]
    public async Task Segment_retries_a_not_yet_published_edge_segment_then_succeeds()
    {
        var calls = 0;
        _upstream.Respond = _ => ++calls == 1
            ? Text("", HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47 }) };

        using var response = await _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Segment_retries_a_dropped_connection_then_succeeds()
    {
        var calls = 0;
        _upstream.Respond = _ => ++calls == 1
            ? throw new HttpRequestException("connection reset")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x47 }) };

        using var response = await _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Segment_whose_connection_keeps_failing_throws_after_three_attempts()
    {
        _upstream.Respond = _ => throw new HttpRequestException("connection reset");

        await Assert.ThrowsAsync<HttpRequestException>(() => _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default));
        Assert.Equal(3, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Segment_that_stays_404_gives_up_after_three_attempts()
    {
        _upstream.Respond = _ => Text("", HttpStatusCode.NotFound);

        using var response = await _service.OpenSegmentAsync("chan1", new Uri("http://h.test/a.ts"), default);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(3, _upstream.Requests.Count);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://h.test/a.ts")]
    public async Task Segment_urls_must_be_http(string url)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.OpenSegmentAsync("chan1", new Uri(url), default));
        Assert.Empty(_upstream.Requests);
    }

    // ---- VOD ----

    [Fact]
    public async Task Vod_forwards_range_and_identity_headers_without_signing()
    {
        _upstream.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[100]) };
            r.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(100, 199, 5000);
            return r;
        };

        using var response = await _service.OpenVodAsync("CONTENT1", "SERIES1", HttpMethod.Get, "bytes=100-199", "\"etag\"", default);

        var req = Assert.Single(_upstream.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("http://vod.test/vod/MEDIA123_media.mp4", req.Uri.ToString());
        Assert.Equal("vod-auth-base", req.Header("Content-Auth"));
        Assert.Equal("LIC-vod", req.Header("Content-License"));
        Assert.Equal("ua", req.Header("User-Agent"));
        Assert.Equal("com.example.app", req.Header("App"));
        Assert.Equal("12345", req.Header("App-Version"));
        Assert.Equal("bytes=100-199", req.Header("Range"));
        Assert.Equal("\"etag\"", req.Header("If-Range"));
        Assert.Null(req.Header("X-Buffer"));

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(5000, response.Content.Headers.ContentRange!.Length);
        Assert.Equal("SERIES1", _resolver.LastVodSeries);
    }

    [Fact]
    public async Task Vod_without_range_sends_no_range_header_and_supports_head()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);

        using var response = await _service.OpenVodAsync("CONTENT1", string.Empty, HttpMethod.Head, null, null, default);

        var req = Assert.Single(_upstream.Requests);
        Assert.Equal(HttpMethod.Head, req.Method);
        Assert.Null(req.Header("Range"));
        Assert.Null(req.Header("If-Range"));
    }

    [Fact]
    public async Task Vod_retries_a_connection_that_timed_out_with_the_same_range()
    {
        var calls = 0;
        _upstream.Respond = _ => ++calls <= 2
            ? throw new TaskCanceledException("connect timed out")
            : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[10]) };

        using var response = await _service.OpenVodAsync("CONTENT1", string.Empty, HttpMethod.Get, "bytes=142551000-", null, default);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(3, _upstream.Requests.Count);
        Assert.All(_upstream.Requests, r => Assert.Equal("bytes=142551000-", r.Header("Range")));
        Assert.Equal(1, _resolver.VodCalls);
    }

    [Fact]
    public async Task Vod_whose_connection_keeps_failing_gives_up_after_three_attempts()
    {
        _upstream.Respond = _ => throw new HttpRequestException("connection refused");

        await Assert.ThrowsAsync<HttpRequestException>(() => _service.OpenVodAsync("CONTENT1", string.Empty, HttpMethod.Get, null, null, default));
        Assert.Equal(PortalitoProxyService.VodConnectAttempts, _upstream.Requests.Count);
    }

    [Fact]
    public async Task Vod_cancelled_by_the_player_is_not_retried()
    {
        using var cts = new CancellationTokenSource();
        _upstream.Respond = _ =>
        {
            cts.Cancel();
            throw new TaskCanceledException("player went away");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.OpenVodAsync("CONTENT1", string.Empty, HttpMethod.Get, null, null, cts.Token));
        Assert.Single(_upstream.Requests);
    }

    [Fact]
    public async Task Vod_session_is_cached_per_content_and_series()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);

        (await _service.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default)).Dispose();
        (await _service.OpenVodAsync("C1", string.Empty, HttpMethod.Get, "bytes=0-9", null, default)).Dispose();
        Assert.Equal(1, _resolver.VodCalls);

        (await _service.OpenVodAsync("C1", "S1", HttpMethod.Get, null, null, default)).Dispose();
        Assert.Equal(2, _resolver.VodCalls);
    }

    [Fact]
    public async Task Vod_401_re_resolves_and_retries()
    {
        _resolver.Vod = n => new VodStream("MEDIA123", "vod" + n + ".test", "auth" + n, "LIC" + n, null);
        _upstream.Respond = r => new HttpResponseMessage(r.Uri.Host == "vod1.test" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);

        using var response = await _service.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _resolver.VodCalls);
    }

    [Fact]
    public async Task Portal_failures_propagate_to_the_caller()
    {
        _resolver.Live = _ => throw new PortalException("portal down");

        await Assert.ThrowsAsync<PortalException>(() => _service.GetLivePlaylistAsync("chan1", default));
    }

    // ---- images ----

    [Fact]
    public async Task Image_is_fetched_with_a_plain_user_agent_and_no_portal_auth_headers()
    {
        _upstream.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };

        using var response = await _service.OpenImageAsync(new Uri("https://cdn.test/poster.jpg"), default);

        var req = Assert.Single(_upstream.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("https://cdn.test/poster.jpg", req.Uri.ToString());
        Assert.Null(req.Header("Content-Auth"));
        Assert.Null(req.Header("Content-License"));
        // A named User-Agent is sent: some hosts (Wikimedia) answer 403 without one. It must not be the portal identity.
        Assert.NotNull(req.Header("User-Agent"));
        Assert.Contains("Portalito", req.Header("User-Agent"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://h.test/a.jpg")]
    public async Task Image_urls_must_be_http(string url)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.OpenImageAsync(new Uri(url), default));
        Assert.Empty(_upstream.Requests);
    }

    [Fact]
    public async Task A_lasting_409_re_resolves_at_most_once_per_backoff()
    {
        _upstream.Respond = _ => Text("", HttpStatusCode.Conflict);

        await _service.GetLivePlaylistAsync("chan1", default);
        Assert.Equal(2, _resolver.LiveCalls); // first conflict: one re-resolve

        await _service.GetLivePlaylistAsync("chan1", default);
        Assert.Equal(2, _resolver.LiveCalls); // within the backoff: the conflict is reported as-is

        _clock.Now += PortalitoProxyService.ConflictBackoff;
        await _service.GetLivePlaylistAsync("chan1", default);
        Assert.Equal(3, _resolver.LiveCalls);
    }

    [Theory]
    [InlineData("http://127.0.0.1/p.jpg", true)]
    [InlineData("http://localhost:8096/p.jpg", true)]
    [InlineData("http://192.168.0.10/p.jpg", true)]
    [InlineData("http://10.1.2.3/p.jpg", true)]
    [InlineData("http://172.20.0.2/p.jpg", true)]
    [InlineData("http://169.254.1.1/p.jpg", true)]
    [InlineData("http://[::1]/p.jpg", true)]
    [InlineData("http://nas.local/p.jpg", true)]
    [InlineData("https://cdn.example.test/p.jpg", false)]
    [InlineData("http://8.8.8.8/p.jpg", false)]
    public void Posters_on_this_machine_or_the_lan_are_refused(string url, bool local)
        => Assert.Equal(local, PortalitoProxyService.IsLocalHost(new Uri(url)));
}
