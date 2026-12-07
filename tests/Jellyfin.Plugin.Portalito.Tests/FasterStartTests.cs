using System.Net;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

/// <summary>Playback starts: one portal resolve per start, a cached VOD route, a bounded probe wait, and warm-ups.</summary>
public sealed class FasterStartTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("portalito-start-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---- the VOD CDN route from get_slb is shared across titles ----

    private static int Count(FakePortalTransport t, string path) => t.Requests.Count(r => r.Path == path);

    private static (WiringHarness Harness, PortalClient Portal) Portal(string authUrl = "sign_type=cfl&token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")
    {
        var h = new WiringHarness();
        h.Route = r => r.Path switch
        {
            "v10/startPlayVOD" => h.Ok(new JsonObject
            {
                ["episodeList"] = WiringHarness.Array(new JsonObject
                {
                    ["totalMovieList"] = WiringHarness.Array(new JsonObject
                    {
                        ["movieList"] = WiringHarness.Array(new JsonObject
                        {
                            ["contentId"] = "MEDIA",
                            ["licenseList"] = WiringHarness.Array(new JsonObject { ["license"] = "LIC" }),
                        }),
                    }),
                }),
            }),
            "v14/getSlbInfo" => h.Ok(new JsonObject
            {
                ["cdn_list"] = WiringHarness.Array(new JsonObject
                {
                    ["tag"] = "vod",
                    ["main_addr"] = "http://cdn.test",
                    ["url_list"] = WiringHarness.Array(new JsonObject { ["url"] = authUrl }),
                }),
            }),
            _ => FakePortalTransport.Error("x", r.Path),
        };
        return (h, new PortalClient(PortalOptions(), h.Transport, clock: h.Clock));
    }

    private static PortalOptions PortalOptions() => new()
    {
        TripleDesKeyHex = PortalCipherTests.TestKeyHex,
        Hosts = new[] { "host-a.test" },
        AppId = "com.example.app",
        ApkVersion = "12345",
        DeviceSn = "TESTSN0001",
        Portal = "portal1",
        ApiBasePath = "/api/core/",
        LoginPasswordSalt = "testsalt",
        LiveColumnCode = "live_all",
        AllChannelsColumnId = 999,
    };

    [Fact]
    public async Task Titles_resolved_minutes_apart_share_one_get_slb_until_it_ages_out()
    {
        var (h, portal) = Portal();

        await portal.ResolveVodAsync("A");
        h.Clock.Now += TimeSpan.FromMinutes(4);
        await portal.ResolveVodAsync("B", "S");

        Assert.Equal(2, Count(h.Transport, "v10/startPlayVOD"));
        Assert.Equal(1, Count(h.Transport, "v14/getSlbInfo"));

        h.Clock.Now += TimeSpan.FromMinutes(2);
        await portal.ResolveVodAsync("C");
        Assert.Equal(2, Count(h.Transport, "v14/getSlbInfo"));
    }

    [Fact]
    public async Task A_route_whose_auth_expires_soon_is_not_reused_past_its_margin()
    {
        // The auth URL lapses 12 minutes from now: reused only until 10 minutes before that.
        var (h, portal) = Portal($"sign_type=cfl&expired={new WiringHarness().Clock.Now.AddMinutes(12).ToUnixTimeSeconds()}&token=" + new string('A', 32));

        await portal.ResolveVodAsync("A");
        h.Clock.Now += TimeSpan.FromMinutes(1);
        await portal.ResolveVodAsync("B");
        Assert.Equal(1, Count(h.Transport, "v14/getSlbInfo"));

        h.Clock.Now += TimeSpan.FromMinutes(2);
        await portal.ResolveVodAsync("C");
        Assert.Equal(2, Count(h.Transport, "v14/getSlbInfo"));
    }

    [Fact]
    public async Task A_forgotten_route_is_fetched_again()
    {
        var (h, portal) = Portal();

        await portal.ResolveVodAsync("A");
        portal.ForgetVodRoute();
        await portal.ResolveVodAsync("A");

        Assert.Equal(2, Count(h.Transport, "v14/getSlbInfo"));
    }

    // ---- the proxy takes a session someone already resolved ----

    private static (PortalitoProxyService Proxy, FakeResolver Resolver, FakeUpstream Upstream, ManualClock Clock) Proxy()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_786_000_000));
        var upstream = new FakeUpstream { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) };
        var resolver = new FakeResolver { Vod = n => new VodStream("MEDIA", "resolved" + n + ".test", "auth", "LIC", null) };
        var proxy = new PortalitoProxyService(
            new HttpClient(upstream),
            resolver,
            new ProxyUrlSigner("unit-test-secret", WiringHarness.ProxyBase, clock),
            TestContentAuth.Signer(),
            new ProxyIdentity("app", "1", "ua"),
            clock);
        return (proxy, resolver, upstream, clock);
    }

    [Fact]
    public async Task A_seeded_vod_session_is_used_without_asking_the_portal()
    {
        var (proxy, resolver, upstream, _) = Proxy();

        proxy.SeedVod("C1", "S1", new VodStream("MEDIA", "seeded.test", "auth", "LIC", null));
        (await proxy.OpenVodAsync("C1", "S1", HttpMethod.Get, null, null, default)).Dispose();

        Assert.Equal(0, resolver.VodCalls);
        Assert.Equal("seeded.test", Assert.Single(upstream.Requests).Uri.Host);
    }

    [Fact]
    public async Task A_newer_seed_replaces_the_cached_session()
    {
        // The newest license the portal handed out wins: an earlier one may already have been replaced by it.
        var (proxy, resolver, upstream, _) = Proxy();

        (await proxy.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default)).Dispose();
        proxy.SeedVod("C1", string.Empty, new VodStream("MEDIA", "seeded.test", "auth", "LIC", null));
        (await proxy.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default)).Dispose();

        Assert.Equal(1, resolver.VodCalls);
        Assert.Equal(new[] { "resolved1.test", "seeded.test" }, upstream.Requests.Select(r => r.Uri.Host));
        Assert.Equal("seeded.test", proxy.FreshVod("C1", string.Empty)!.Host);
        Assert.Null(proxy.FreshVod("C2", string.Empty));
    }

    [Fact]
    public async Task A_seeded_session_the_cdn_rejects_is_re_resolved_with_a_fresh_route()
    {
        var (proxy, resolver, upstream, _) = Proxy();
        upstream.Respond = r => new HttpResponseMessage(r.Uri.Host == "seeded.test" ? HttpStatusCode.NotFound : HttpStatusCode.OK);

        proxy.SeedVod("C1", string.Empty, new VodStream("MEDIA", "seeded.test", "auth", "LIC", null));
        using var response = await proxy.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, resolver.VodCalls);
        Assert.Equal(1, resolver.RouteForgets);
    }

    [Fact]
    public void A_session_already_past_its_expiry_margin_is_not_seeded()
    {
        var (proxy, resolver, upstream, clock) = Proxy();

        proxy.SeedVod("C1", string.Empty, new VodStream("MEDIA", "seeded.test", "auth", "LIC", clock.Now.AddMinutes(1)));

        Assert.Equal("resolved1.test", Assert.Single(Run(proxy, upstream)).Uri.Host);
        Assert.Equal(1, resolver.VodCalls);
    }

    private static List<CapturedRequest> Run(PortalitoProxyService proxy, FakeUpstream upstream)
    {
        proxy.OpenVodAsync("C1", string.Empty, HttpMethod.Get, null, null, default).GetAwaiter().GetResult().Dispose();
        return upstream.Requests.ToList();
    }

    // ---- the channel: a slow probe never holds a start for long ----

    private PortalitoVodChannel Channel(WiringHarness h, FakeVodTrackProbe probe, Catalog.RuntimeStore? runtimes = null)
        => new(h, probe, new SubtitleFileCache(Path.Combine(_dir, "subs"), new HttpClient(new FakeUpstream())), new CollageService(Path.Combine(_dir, "collages")), NullLogger<PortalitoVodChannel>.Instance, runtimes)
        {
            ProbeWait = TimeSpan.FromMilliseconds(100),
        };

    private static ProbedTracks Tracks() => new(
        new[] { new MediaStream { Type = MediaStreamType.Video, Index = 0 }, new MediaStream { Type = MediaStreamType.Audio, Index = 1, Language = "spa" } },
        RunTimeTicks: 600_000_000,
        Bitrate: 1_000_000);

    [Fact]
    public async Task A_slow_probe_of_a_title_with_a_known_runtime_starts_without_tracks_and_the_next_start_has_them()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var gate = new TaskCompletionSource();
        var probe = new FakeVodTrackProbe { Respond = Tracks, Gate = gate.Task };
        var runtimes = new Catalog.RuntimeStore(null);
        runtimes.Learn("MOVIE1", 550_000_000, DateTime.UtcNow, estimated: false);
        var channel = Channel(h, probe, runtimes);

        var first = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));
        Assert.DoesNotContain(first.MediaStreams, m => m.Type == MediaStreamType.Audio);
        Assert.Null(first.AnalyzeDurationMs);

        // It still has a runtime, the one remembered: without one Jellyfin can't build the HLS playlist.
        Assert.Equal(550_000_000, first.RunTimeTicks);

        // The probe carries on in the background and fills the cache.
        gate.SetResult();
        for (var i = 0; i < 100 && (await channel.GetChannelItemMediaInfo("mov:MOVIE1", default)).Single().MediaStreams.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        var next = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));
        Assert.Contains(next.MediaStreams, m => m.Type == MediaStreamType.Audio);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task A_slow_probe_of_a_title_never_played_is_waited_for()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var gate = new TaskCompletionSource();
        var probe = new FakeVodTrackProbe { Respond = Tracks, Gate = gate.Task };
        var channel = Channel(h, probe);

        var start = channel.GetChannelItemMediaInfo("mov:MOVIE1", default);
        await Task.Delay(300);
        Assert.False(start.IsCompleted);
        gate.SetResult();

        var source = Assert.Single(await start);
        Assert.Contains(source.MediaStreams, m => m.Type == MediaStreamType.Audio);
        Assert.Equal(600_000_000, source.RunTimeTicks);
    }

    [Fact]
    public async Task A_probed_title_gets_a_short_ffmpeg_analysis_window()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var channel = Channel(h, new FakeVodTrackProbe { Respond = Tracks });

        var source = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));

        Assert.Equal(PortalitoVodChannel.ProbedAnalyzeDurationMs, source.AnalyzeDurationMs);
    }

    [Fact]
    public async Task A_probed_ts_title_gets_the_probes_own_analysis_window()
    {
        // A TS track is only found once its packets turn up: ffmpeg reads as far as the probe did, so it finds every
        // track the probe saw (Jellyfin maps them by index), and not the 200 s default.
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h, "ts");
        var channel = Channel(h, new FakeVodTrackProbe { Respond = Tracks });

        var source = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));

        Assert.Equal("ts", source.Container);
        Assert.Equal(JellyfinVodTrackProbe.ProbeAnalyzeDurationMs, source.AnalyzeDurationMs);
    }

    [Fact]
    public async Task A_start_after_a_warm_up_asks_the_portal_nothing()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        await new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock).Queue("MOVIE1", string.Empty)!;
        var channel = Channel(h, new FakeVodTrackProbe { Respond = Tracks });

        var source = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));

        Assert.StartsWith(WiringHarness.ProxyBase + "/Portalito/vod/MOVIE1?", source.Path);
        Assert.Equal(1, Count(h.Transport, "v10/startPlayVOD"));
    }

    [Fact]
    public async Task A_warm_up_never_downloads_an_answer_that_ignored_the_range()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var body = new CountingStream(64L * 1024 * 1024);
        h.Cdn.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };

        await new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock).Queue("MOVIE1", string.Empty)!;

        Assert.Equal(0, body.Consumed);
        Assert.Single(h.Cdn.Requests);
    }

    [Fact]
    public async Task A_warm_up_reads_no_more_than_its_prefetch_even_when_sent_more()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var body = new CountingStream(64L * 1024 * 1024);
        h.Cdn.Respond = _ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };

        await new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock).Queue("MOVIE1", string.Empty)!;

        Assert.InRange(body.Consumed, 1, PlaybackWarmUp.PrefetchBytes);
    }

    /// <summary>An endless-ish body that counts what was consumed from it.</summary>
    private sealed class CountingStream(long length) : Stream
    {
        public long Consumed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position { get => Consumed; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - Consumed);
            Consumed += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task An_unprobed_title_keeps_ffmpegs_full_analysis_window()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        var channel = Channel(h, new FakeVodTrackProbe());

        var source = Assert.Single(await channel.GetChannelItemMediaInfo("mov:MOVIE1", default));

        Assert.Null(source.AnalyzeDurationMs);
    }

    // ---- warm-ups ----

    [Fact]
    public async Task A_title_is_warmed_once_per_debounce_window()
    {
        var h = new WiringHarness();
        h.Route = PortalitoVodChannelTests.VodRoute(h);
        h.Cdn.Respond = _ =>
        {
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[16]) };
            partial.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 15, 100_000_000);
            return partial;
        };
        var warmUp = new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock);

        await Assert.IsAssignableFrom<Task>(warmUp.Queue("M1", string.Empty));
        Assert.Null(warmUp.Queue("M1", string.Empty));
        Assert.Equal(1, Count(h.Transport, "v10/startPlayVOD"));

        // The file's first and last megabyte were read through the proxy, on the session the warm-up resolved.
        Assert.Equal(
            new[] { "bytes=0-" + (PlaybackWarmUp.PrefetchBytes - 1), $"bytes={100_000_000 - PlaybackWarmUp.PrefetchBytes}-{100_000_000 - 1}" },
            h.Cdn.Requests.Select(r => r.Header("Range")));

        h.Clock.Now += PlaybackWarmUp.Debounce;
        await Assert.IsAssignableFrom<Task>(warmUp.Queue("M1", string.Empty));
        Assert.Equal(2, Count(h.Transport, "v10/startPlayVOD"));
    }

    [Fact]
    public async Task A_failed_warm_up_is_tried_again_on_the_next_open()
    {
        var h = new WiringHarness();
        h.Route = r => FakePortalTransport.Error("down", r.Path);
        var warmUp = new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock);

        await Assert.IsAssignableFrom<Task>(warmUp.Queue("M1", string.Empty));

        Assert.NotNull(warmUp.Queue("M1", string.Empty));
    }

    [Fact]
    public async Task No_more_than_two_warm_ups_run_at_once()
    {
        var h = new WiringHarness();
        var route = PortalitoVodChannelTests.VodRoute(h);
        using var hold = new ManualResetEventSlim(false);
        h.Route = r =>
        {
            hold.Wait(TimeSpan.FromSeconds(10));
            return route(r);
        };
        var warmUp = new PlaybackWarmUp(h, NullLogger<PlaybackWarmUp>.Instance, h.Clock);

        var first = warmUp.Queue("M1", string.Empty);
        var second = warmUp.Queue("M2", string.Empty);
        var third = warmUp.Queue("M3", string.Empty);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);
        hold.Set();
        await Task.WhenAll(first!, second!);

        // A dropped one wasn't remembered, so it's warmed on the next open.
        await Assert.IsAssignableFrom<Task>(warmUp.Queue("M3", string.Empty));
    }

    [Fact]
    public void Channel_movies_and_episodes_name_their_portal_ids_and_live_channels_none()
    {
        Assert.Equal(("M1", string.Empty), PlaybackWarmUp.PortalIds(new Movie { ExternalId = "mov:M1", ChannelId = Guid.NewGuid() }, mirrored: false));
        Assert.Equal(("E2", "S1"), PlaybackWarmUp.PortalIds(new Episode { ExternalId = "epi:S1:E2", ChannelId = Guid.NewGuid() }, mirrored: false));
        Assert.Null(PlaybackWarmUp.PortalIds(new Video { ExternalId = "lch:cx_A1_720p", ChannelId = Guid.NewGuid() }, mirrored: false));
        Assert.Null(PlaybackWarmUp.PortalIds(new Movie { ExternalId = "mov:M1" }, mirrored: false));
    }

    [Fact]
    public void A_mirrored_episode_names_the_ids_its_strm_plays()
    {
        var strm = Path.Combine(_dir, "S01E05.strm");
        var signer = new ProxyUrlSigner("unit-test-secret", WiringHarness.ProxyBase, new ManualClock(DateTimeOffset.UnixEpoch));
        File.WriteAllText(strm, signer.PlayUrl("E5", "S1"));

        Assert.Equal(("E5", "S1"), PlaybackWarmUp.PortalIds(new Episode { Path = strm }, mirrored: true));
        Assert.Null(PlaybackWarmUp.PortalIds(new Episode { Path = Path.Combine(_dir, "missing.strm") }, mirrored: true));
        Assert.Null(PlaybackWarmUp.PortalIds(new Episode { Path = Path.Combine(_dir, "S01E05.mkv") }, mirrored: true));
    }
}
