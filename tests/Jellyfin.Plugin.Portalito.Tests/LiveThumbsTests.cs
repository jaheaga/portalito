using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Live;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LiveThumbsTests
{
    private static LiveChannelFile Feed(string code, string name, string folder = "colombia") => new(code, name, folder, "http://127.0.0.1/" + code);

    [Theory]
    [InlineData("CARACOL COL FHD", " CARACOL ")]
    [InlineData("CARACOL HD", " CARACOL ")]
    [InlineData("CARACOL HD2", " CARACOL HD2 ")]
    [InlineData("Caracol 2", " CARACOL 2 ")]
    [InlineData("LA LIGA TV · FHD #3", " LA LIGA TV ")]
    [InlineData("ESPN 2 · AR HD #2", " ESPN 2 ")]
    [InlineData("WIN Sports+ COL HD", " WIN SPORTS+ ")]
    public void A_feeds_channel_is_its_name_without_quality_country_or_feed_number(string name, string key)
    {
        Assert.Equal(key, LiveThumbs.ChannelKey(name));
    }

    [Theory]
    [InlineData("CARACOL COL FHD", "CARACOL")]
    [InlineData("Caracol HD2", "Caracol HD2")]
    [InlineData("LA LIGA TV · FHD #3", "LA LIGA TV")]
    [InlineData("ESPN 2 · AR HD (backup)", "ESPN 2")]
    [InlineData("Win Sports+ COL HD", "Win Sports+")]
    public void A_feeds_name_as_written_drops_quality_country_and_feed_number(string name, string shown)
    {
        Assert.Equal(shown, LiveThumbs.DisplayName(name));
        Assert.Equal(LiveThumbs.ChannelKey(name), LiveThumbs.ChannelKey(shown));
    }

    [Fact]
    public void The_channel_picker_offers_each_channel_once_by_its_most_common_name()
    {
        var files = new[]
        {
            Feed("a", "Caracol HD"), Feed("b", "Caracol COL FHD"), Feed("c", "CARACOL HD #2"),
            Feed("d", "ESPN 2 · AR HD", "iptv_x"), Feed("e", "ESPN 2 · HD", "iptv_x"),
            Feed("f", "Fox; Sports"), Feed("g", "· HD"),
        };

        Assert.Equal(new[] { "Caracol", "ESPN 2" }, LiveThumbs.ChannelNames(files));
    }

    [Fact]
    public void The_event_channel_picker_offers_iptv_channels_as_parts_that_still_match()
    {
        var files = new[]
        {
            Feed("p", "Caracol HD"), Feed("x1", "DAZN ES 1 FHD", "iptv_x"), Feed("x2", "DAZN ES 1 HD #2", "iptv_x"),
            Feed("x3", "LA LIGA TV · FHD", "iptv_y"),
        };

        var parts = LiveThumbs.IptvPartNames(files);

        Assert.Equal(new[] { "DAZN ES 1", "LA LIGA TV" }, parts);
        // Each part still gathers the feed it came from.
        Assert.True(Recent.RecentLibraries.IsEventChannel("DAZN ES 1 FHD", new[] { Recent.RecentLibraries.MatchKey(parts[0]) }));
        Assert.True(Recent.RecentLibraries.IsEventChannel("LA LIGA TV · FHD", new[] { Recent.RecentLibraries.MatchKey(parts[1]) }));
    }

    [Fact]
    public void Each_named_channel_gets_one_main_feed_the_portals_full_hd_one_that_works()
    {
        // As on the server: six Caracol feeds in the Colombia folder, two ESPN 2 feeds of the IPTV account.
        var channels = new[]
        {
            Feed("c2", "Caracol 2"), Feed("c3", "Caracol 3"), Feed("cfhd", "CARACOL COL FHD"), Feed("chd", "CARACOL COL HD"),
            Feed("cint", "CARACOL INTERNACIONAL FHD"), Feed("chd2", "CARACOL HD2"),
            Feed("x3", "ESPN 2 · AR HD", "iptv_zona-espn-premium"), Feed("x1", "ESPN 2 · HD", "iptv_zona-espn-premium"), Feed("x2", "ESPN 2 · AR HD #2", "iptv_zona-espn-premium"),
            Feed("x9", "LA LIGA TV 4 Solo Eventos · FHD", "iptv_zona-laliga"),
        };
        var none = new Dictionary<string, LiveCheckEntry>();

        var mains = LiveThumbs.MainFeeds(channels, "Caracol; ESPN 2; RCN; LaLiga TV 4 Solo Eventos", none);

        Assert.Equal(new[] { "cfhd", "x1" }, mains.Select(m => m.Code));

        // The full HD one failing its checks: the HD one takes over.
        var failing = new Dictionary<string, LiveCheckEntry> { ["cfhd"] = new() { Failures = 1 } };
        Assert.Equal("chd", LiveThumbs.MainFeeds(channels, "Caracol", failing).Single().Code);
    }

    [Fact]
    public void The_important_channels_lead_their_row_in_the_settings_order()
    {
        LiveChannelEntry E(string code, string name) => new(code, name, null, null);
        var row = new[] { E("a", "BABY FIRTS FHD"), E("c2", "Caracol 2"), E("chd", "CARACOL COL HD"), E("cfhd", "CARACOL COL FHD"), E("w", "WIN Sports COL HD"), E("z", "ZOOM TV") };

        var ordered = LiveThumbs.ImportantFirst(row, "colombia", "Win Sports; Caracol; RCN", new Dictionary<string, LiveCheckEntry>());

        Assert.Equal(new[] { "w", "cfhd", "a", "c2", "chd", "z" }, ordered.Select(c => c.Code));
        Assert.Same(row, LiveThumbs.ImportantFirst(row, "colombia", string.Empty, new Dictionary<string, LiveCheckEntry>()));
    }

    [Fact]
    public void A_broadcasts_copies_and_backups_share_its_card_but_not_another_countrys_feed()
    {
        LiveCardFile F(string code, string name, string folder) => new(code, name, folder, "/live/" + folder + "/" + name);
        var files = new[]
        {
            F("w", "WIN Sports COL HD", "colombia"), F("w", "WIN Sports COL HD", "deportes"), F("w2", "WIN Sports HD", "colombia"),
            F("w3", "WIN SPORTS · FHD #2", "iptv_zona-win"), F("wp", "WIN Sports+ COL HD", "colombia"), F("wa", "WIN Sports · AR HD", "iptv_zona-win"),
            F("e", "WIN SPORTS Solo Eventos", "iptv_zona-win"),
        };

        var shared = LiveThumbs.SameBroadcast(files, new LiveChannelFile("w", "WIN Sports COL HD", "colombia", string.Empty));

        Assert.Equal(new[] { "w@colombia", "w@deportes", "w2@colombia", "w3@iptv_zona-win" }, shared.Select(f => f.Code + "@" + f.Folder));

        // Another country's main feed shares only with that country's feeds.
        var argentine = LiveThumbs.SameBroadcast(files.Append(F("wm", "WIN Sports · MX HD", "iptv_zona-win")).ToList(), new LiveChannelFile("wa", "WIN Sports · AR HD", "iptv_zona-win", string.Empty));
        Assert.Equal(new[] { "wa" }, argentine.Select(f => f.Code));
    }

    [Fact]
    public void A_stalled_iptv_channel_backs_up_to_its_broadcasts_other_iptv_feeds()
    {
        var root = Path.Combine(Path.GetTempPath(), "envivo-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string folder, string stem)
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, stem + ".strm"), "http://x\n");
            }

            Write("iptv_zona-ds", "DSPORTS · HD [portalito-x281960]");
            Write("iptv_zona-ds", "DSPORTS · SD [portalito-x281961]");
            Write("iptv_zona-ds", "DSPORTS · FHD #2 [portalito-x281970]");
            Write("iptv_zona-ds", "DSPORTS · AR HD [portalito-x281962]");
            Write("iptv_zona-ds", "DSPORTS+ · HD [portalito-x281964]");
            Write("deportes", "DSPORTS HD [portalito-cyx_1]");

            var backups = LiveThumbs.BackupStreams(root, "281960", new HashSet<string> { "x281999" });
            Assert.Equal(new[] { 281961, 281970 }, backups); // plain before "#2"; not Argentina's, not DSPORTS+, not the portal's

            Assert.Equal(new[] { 281970 }, LiveThumbs.BackupStreams(root + "/../" + Path.GetFileName(root), "281960", new HashSet<string> { "x281961" }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Nothing_named_means_no_pictures()
    {
        Assert.Empty(LiveThumbs.MainFeeds(new[] { Feed("c", "CARACOL HD") }, string.Empty, new Dictionary<string, LiveCheckEntry>()));
    }

    [Fact]
    public void The_programme_on_now_is_the_one_whose_time_holds_now()
    {
        var now = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
        var guide = new[] { ("Noticias", now.AddHours(-2), now.AddHours(-1)), ("Día a Día", now.AddHours(-1), now.AddHours(1)), ("Novela", now.AddHours(1), now.AddHours(2)) };

        Assert.Equal("Día a Día", LiveThumbs.OnNow(guide, now));
        Assert.Null(LiveThumbs.OnNow(guide, now.AddHours(5)));
    }

    [Fact]
    public void A_public_guide_file_names_the_programme_by_channel()
    {
        var path = Path.Combine(Path.GetTempPath(), "guide-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"caracol\":[[\"2026-12-17T15:00:00+00:00\",\"2026-12-17T16:00:00+00:00\",\"Día a Día\"]],\"win sports+\":[[\"2026-12-17T15:00:00+00:00\",\"2026-12-17T17:00:00+00:00\",\"Fútbol\"]]}");
            var at = new DateTimeOffset(2026, 12, 17, 15, 30, 0, TimeSpan.Zero);

            Assert.Equal("Día a Día", LiveThumbs.OnNow(LiveThumbs.PublicGuide(path, "CARACOL COL FHD"), at));
            Assert.Equal("Fútbol", LiveThumbs.OnNow(LiveThumbs.PublicGuide(path, "WIN Sports+ COL HD"), at));
            Assert.Empty(LiveThumbs.PublicGuide(path, "RCN FHD"));
            Assert.Empty(LiveThumbs.PublicGuide(path + ".missing", "CARACOL"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(800, 800, "Día a Día")]
    [InlineData(1280, 720, null)]
    public void A_live_card_is_drawn_from_a_frame_with_or_without_a_programme(int width, int height, string? programme)
    {
        using var surface = SKSurface.Create(new SKImageInfo(1280, 720));
        surface.Canvas.Clear(SKColors.SteelBlue);
        using var image = surface.Snapshot();
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 80);
        var logo = CollageRenderer.RenderCard(null, "CARACOL", 800, 800);

        var card = CollageRenderer.RenderLiveNow(jpeg.ToArray(), logo, programme, width, height);

        using var bitmap = SKBitmap.Decode(card);
        Assert.Equal((width, height), (bitmap.Width, bitmap.Height));
        Assert.Null(CollageRenderer.RenderLiveNow(new byte[] { 1, 2 }, logo, programme, width, height));
    }

    [Fact]
    public void The_store_keeps_when_every_channel_was_last_checked()
    {
        var data = Path.Combine(Path.GetTempPath(), "checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
            new LiveCheckStore(data).SaveFullRound(at);
            Assert.Equal(at, new LiveCheckStore(data).FullRound);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }
}
