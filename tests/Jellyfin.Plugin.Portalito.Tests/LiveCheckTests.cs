using System.Net;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LiveCheckTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    // Answers by path; anything else is a 404.
    private sealed class Routes(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(routes.TryGetValue(request.RequestUri!.AbsolutePath, out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private const string Master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=3000000\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=6000000\nhigh/index.m3u8\n";

    private const string Media = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:40\n#EXTINF:6,\nseg40.ts\n#EXTINF:6,\nseg41.ts\n";

    private static Task<LiveCheckResult> Check(Dictionary<string, Func<HttpResponseMessage>> routes)
        => new LiveChecker(new HttpClient(new Routes(routes))).CheckAsync(new Uri("http://server/Portalito/tv/ch.m3u8"), CancellationToken.None);

    [Fact]
    public async Task A_channel_whose_newest_segment_has_video_works()
    {
        var result = await Check(new()
        {
            ["/Portalito/tv/ch.m3u8"] = () => Text(Master),
            ["/Portalito/tv/low/index.m3u8"] = () => Text(Media),
            ["/Portalito/tv/low/seg41.ts"] = () => Bytes(TsAvSkewTests.Segment(90000, 90000)),
        });

        Assert.Equal(LiveCheckOutcome.Works, result.Outcome);
        Assert.Equal(0, result.Skew!.Value, 3);
    }

    [Fact]
    public async Task Sound_without_a_picture_fails()
    {
        var result = await Check(new()
        {
            ["/Portalito/tv/ch.m3u8"] = () => Text(Media),
            ["/Portalito/tv/seg41.ts"] = () => Bytes(TsAvSkewTests.Segment(null, null).Take(188 * 3).ToArray()),
        });

        Assert.Equal(LiveCheckOutcome.Fails, result.Outcome);
        Assert.Equal("the segment has no video", result.Problem);
    }

    [Fact]
    public async Task An_empty_or_finished_list_that_stays_so_fails_and_a_missing_playlist_is_gone()
    {
        LiveChecker.RetryWait = TimeSpan.Zero;
        Assert.Equal(LiveCheckOutcome.Fails, (await Check(new() { ["/Portalito/tv/ch.m3u8"] = () => Text("#EXTM3U\n#EXT-X-TARGETDURATION:6\n") })).Outcome);
        Assert.Equal(LiveCheckOutcome.Fails, (await Check(new() { ["/Portalito/tv/ch.m3u8"] = () => Text(Media + "#EXT-X-ENDLIST\n") })).Outcome);
        Assert.Equal(LiveCheckOutcome.Gone, (await Check(new())).Outcome); // the channel's own playlist: 404
    }

    [Fact]
    public async Task A_panel_starting_the_channel_with_an_ended_list_is_asked_again()
    {
        LiveChecker.RetryWait = TimeSpan.Zero;
        var asked = 0;
        var result = await Check(new()
        {
            // As measured: a one-segment list marked as ended first, the live list once the channel runs.
            ["/Portalito/tv/ch.m3u8"] = () => Text(++asked == 1 ? "#EXTM3U\n#EXT-X-TARGETDURATION:11\n#EXTINF:10.0,\nseg41.ts\n#EXT-X-ENDLIST\n" : Media),
            ["/Portalito/tv/seg41.ts"] = () => Bytes(TsAvSkewTests.Segment(90000, 90000)),
        });

        Assert.Equal(LiveCheckOutcome.Works, result.Outcome);
        Assert.Equal(2, asked);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, LiveCheckOutcome.Unknown)] // every portal identity busy
    [InlineData(HttpStatusCode.TooManyRequests, LiveCheckOutcome.Unknown)]
    [InlineData(HttpStatusCode.Forbidden, LiveCheckOutcome.Unknown)]
    [InlineData(HttpStatusCode.Conflict, LiveCheckOutcome.Unknown)]
    [InlineData(HttpStatusCode.BadGateway, LiveCheckOutcome.Fails)]
    [InlineData(HttpStatusCode.Gone, LiveCheckOutcome.Fails)]
    [InlineData(HttpStatusCode.NotFound, LiveCheckOutcome.Fails)]
    public void Statuses_read_for_the_channel_or_say_nothing(HttpStatusCode status, LiveCheckOutcome expected)
    {
        Assert.Equal(expected, LiveChecker.FromStatus(status).Outcome);
    }

    [Fact]
    public void Only_the_channels_own_playlist_missing_says_it_is_gone()
    {
        Assert.Equal(LiveCheckOutcome.Gone, LiveChecker.FromStatus(HttpStatusCode.NotFound, definite: true).Outcome);
    }

    [Fact]
    public async Task A_missing_segment_on_a_lagging_edge_is_a_failure_not_gone()
    {
        var result = await Check(new() { ["/Portalito/tv/ch.m3u8"] = () => Text(Media) }); // seg41.ts answers 404
        Assert.Equal(LiveCheckOutcome.Fails, result.Outcome);
    }

    [Fact]
    public void A_check_before_an_event_counts_but_never_hides()
    {
        var gone = new LiveCheckResult(LiveCheckOutcome.Gone, "no existe (404)");
        var fails = new LiveCheckResult(LiveCheckOutcome.Fails, "answered 502");
        Assert.False(LiveCheckStore.After(null, "X", "deportes", gone, T0, mayHide: false).Hidden);
        var once = LiveCheckStore.After(null, "X", "deportes", fails, T0);
        var twice = LiveCheckStore.After(once, "X", "deportes", fails, T0.AddHours(1), mayHide: false);
        Assert.False(twice.Hidden);
        Assert.Equal(2, twice.Failures);
    }

    [Fact]
    public void A_hidden_channel_no_library_lists_is_forgotten_after_two_weeks_a_visible_one_at_once()
    {
        var data = Path.Combine(Path.GetTempPath(), "checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LiveCheckStore(data);
            var hidden = new LiveChannelFile("x1", "A", "iptv_z", "http://h/1");
            var visible = new LiveChannelFile("x2", "B", "iptv_z", "http://h/2");
            store.Apply(new[] { (hidden, new LiveCheckResult(LiveCheckOutcome.Gone)), (visible, LiveCheckResult.Working(null)) }, T0);
            store.Apply(new[] { (hidden, new LiveCheckResult(LiveCheckOutcome.Gone)) }, T0.AddHours(1));
            store.Keep(new HashSet<string> { "x1", "x2" }, T0);

            store.Keep(new HashSet<string>(), T0.AddDays(1));
            Assert.Equal(new[] { "x1" }, store.All.Keys);

            store.Keep(new HashSet<string>(), T0.AddDays(15));
            Assert.Empty(store.All);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public async Task A_time_out_says_nothing_about_the_channel()
    {
        var result = await Check(new() { ["/Portalito/tv/ch.m3u8"] = () => throw new HttpRequestException("connection refused") });

        Assert.Equal(LiveCheckOutcome.Unknown, result.Outcome);
    }

    [Fact]
    public void Two_failures_in_a_row_hide_a_channel_one_success_brings_it_back_and_unknown_changes_nothing()
    {
        var fails = new LiveCheckResult(LiveCheckOutcome.Fails, "answered 502");
        var once = LiveCheckStore.After(null, "ESPN", "deportes", fails, T0);
        Assert.False(once.Hidden);
        var twice = LiveCheckStore.After(once, "ESPN", "deportes", fails, T0.AddHours(6));
        Assert.True(twice.Hidden);
        Assert.Equal(2, twice.Failures);

        var unknown = LiveCheckStore.After(twice, "ESPN", "deportes", new LiveCheckResult(LiveCheckOutcome.Unknown, "no answer in time"), T0.AddHours(12));
        Assert.True(unknown.Hidden);
        Assert.Equal(2, unknown.Failures);

        var back = LiveCheckStore.After(unknown, "ESPN", "deportes", LiveCheckResult.Working(0.1), T0.AddHours(18));
        Assert.False(back.Hidden);
        Assert.Equal(0, back.Failures);
        Assert.Equal(T0.AddHours(18), back.Worked);
    }

    [Fact]
    public void A_missing_playlist_hides_only_the_second_time_in_a_row()
    {
        var gone = new LiveCheckResult(LiveCheckOutcome.Gone, "no existe (404)");
        var once = LiveCheckStore.After(null, "X", "colombia", gone, T0);
        Assert.False(once.Hidden);
        Assert.True(LiveCheckStore.After(once, "X", "colombia", gone, T0.AddHours(12)).Hidden);
    }

    [Fact]
    public void A_channel_hidden_on_one_check_by_the_first_version_shows_again()
    {
        var data = Path.Combine(Path.GetTempPath(), "checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(data, "portalito"));
            File.WriteAllText(LiveCheckStore.PathIn(data), "{\"Channels\":{\"x1\":{\"Name\":\"ESPN 2\",\"Failures\":1,\"Hidden\":true,\"Last\":\"Gone\"},\"x2\":{\"Name\":\"B\",\"Failures\":2,\"Hidden\":true}}}");

            var all = new LiveCheckStore(data).All;

            Assert.False(all["x1"].Hidden);
            Assert.True(all["x2"].Hidden);
            Assert.Equal(new[] { "x2" }, LiveCheckStore.HiddenIn(data)); // what the "En vivo" sync reads
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void A_round_where_most_channels_fail_is_not_trusted()
    {
        var works = LiveCheckResult.Working(null);
        var fails = new LiveCheckResult(LiveCheckOutcome.Fails);
        var unknown = new LiveCheckResult(LiveCheckOutcome.Unknown);

        Assert.True(LiveCheckTask.Trusted(Enumerable.Repeat(works, 8).Concat(Enumerable.Repeat(fails, 2))));
        Assert.False(LiveCheckTask.Trusted(Enumerable.Repeat(works, 3).Concat(Enumerable.Repeat(fails, 5))));
        Assert.True(LiveCheckTask.Trusted(Enumerable.Repeat(fails, 3)));                           // too few to tell
        Assert.True(LiveCheckTask.Trusted(Enumerable.Repeat(works, 6).Concat(Enumerable.Repeat(unknown, 40))));
    }

    [Fact]
    public void The_store_keeps_results_across_instances_and_lists_the_hidden()
    {
        var data = Path.Combine(Path.GetTempPath(), "checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var channel = new LiveChannelFile("x1", "ESPN", "iptv_zona", "http://127.0.0.1/Portalito/xtv/1.m3u8?s=a");
            var gone = new LiveCheckResult(LiveCheckOutcome.Gone, "no existe (404)");
            new LiveCheckStore(data).Apply(new[] { (channel, gone) }, T0);
            new LiveCheckStore(data).Apply(new[] { (channel, gone) }, T0.AddHours(12));

            Assert.Equal(new[] { "x1" }, LiveCheckStore.HiddenIn(data));
            var again = new LiveCheckStore(data).All["x1"];
            Assert.Equal(channel.Url, again.Url);
            Assert.Equal(LiveCheckOutcome.Gone, again.Last);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void The_channels_are_read_from_the_libraries_once_each_without_todays_events()
    {
        var root = Path.Combine(Path.GetTempPath(), "envivo-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string folder, string file, string url)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, file), url + "\n");
            }

            Write("colombia", "WIN Sports+ [portalito-cyx_1].strm", "http://127.0.0.1/Portalito/tv/cyx_1.m3u8?s=a");
            Write("deportes", "WIN Sports+ [portalito-cyx_1].strm", "http://127.0.0.1/Portalito/tv/cyx_1.m3u8?s=a");
            Write("iptv_zona-espn", "ESPN 2 [portalito-x22].strm", "http://127.0.0.1/Portalito/xtv/22.m3u8?s=b");
            Write(RecentLibraries.TodayFolder, "Final [portalito-cyx_1].strm", "http://127.0.0.1/Portalito/tv/cyx_1.m3u8?s=a");

            var channels = LiveCheckTask.Channels(root);

            Assert.Equal(new[] { ("cyx_1", "WIN Sports+", "colombia", false), ("x22", "ESPN 2", "iptv_zona-espn", true) }, channels.Select(c => (c.Code, c.Name, c.Folder, c.Iptv)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_feed_also_in_a_zone_library_takes_that_folder_not_the_events_one()
    {
        var root = Path.Combine(Path.GetTempPath(), "envivo-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string folder, string file)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, file), "http://127.0.0.1/Portalito/xtv/1.m3u8?s=b\n");
            }

            Write("iptv__eventos", "DSPORTS · HD [portalito-x1].strm");
            Write("iptv_zona-ds", "DSPORTS · HD [portalito-x1].strm");
            Write("iptv__eventos", "LA LIGA TV 4 · FHD [portalito-x2].strm");

            var channels = LiveCheckTask.Channels(root).ToDictionary(c => c.Code);

            Assert.Equal("iptv_zona-ds", channels["x1"].Folder);
            Assert.False(channels["x1"].EventsOnly);
            Assert.True(channels["x2"].EventsOnly);
            Assert.Single(LiveThumbs.MainFeeds(channels.Values.ToList(), "DSports; La Liga TV", new Dictionary<string, LiveCheckEntry>()), m => m.Code == "x1");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void The_events_library_never_leaves_out_a_hidden_channel()
    {
        var hidden = new HashSet<string>(StringComparer.Ordinal) { "x1" };
        Assert.Empty(RecentSyncTask.HiddenFor(true, RecentLibraries.IptvEventsCategory, hidden));
        Assert.Contains("x1", RecentSyncTask.HiddenFor(true, "zona DS", hidden));
        Assert.Contains("x1", RecentSyncTask.HiddenFor(false, "deportes", hidden));
    }

    [Theory]
    [InlineData("LA LIGA TV 4 Solo Eventos · FHD", "iptv_zona-laliga", true)]
    [InlineData("DAZN 1", "iptv__eventos", true)]
    [InlineData("ESPN 2 · HD", "iptv_zona-espn-premium", false)]
    [InlineData("WIN Sports+ COL HD", "deportes", false)]
    public void Channels_on_air_only_during_a_match_are_never_checked(string name, string folder, bool eventsOnly)
    {
        Assert.Equal(eventsOnly, new LiveChannelFile("x1", name, folder, "http://127.0.0.1/a").EventsOnly);
    }

    [Fact]
    public void Inspect_reads_the_tables_and_the_streams_packets()
    {
        var content = LiveChecker.Inspect(TsAvSkewTests.Segment(90000, 90000));
        Assert.True(content.HasTables);
        Assert.True(content.HasVideo);
        Assert.True(content.HasAudio);

        Assert.False(LiveChecker.Inspect(new byte[188 * 4]).HasTables);
    }

    [Fact]
    public void Variants_and_segments_resolve_against_the_playlist()
    {
        var url = new Uri("http://server/a/b/list.m3u8");
        Assert.Equal(new[] { new Uri("http://server/a/b/low/index.m3u8"), new Uri("http://server/a/b/high/index.m3u8") }, LiveChecker.Variants(Master, url));
        Assert.Empty(LiveChecker.Segments(Master, url));
        Assert.Equal(new Uri("http://server/a/b/seg41.ts"), LiveChecker.Segments(Media, url)[^1]);
    }
}
