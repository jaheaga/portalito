using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Proxy;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class LiveLibraryTests
{
    private const long AllChannels = 1;

    private static JsonObject Categories(params (string Id, string Name)[] entries)
        => new() { ["recommendList"] = new JsonArray(entries.Select(e => (JsonNode)new JsonObject { ["columnId"] = e.Id, ["name"] = e.Name }).ToArray()) };

    [Fact]
    public void Folders_are_listed_in_portal_order_with_all_channels_first()
    {
        var folders = LiveFolders.Parse(Categories(("10", "Colombia"), ("11", "Deportes"), ("x", "Broken")), AllChannels);

        Assert.Equal(new[] { LiveFolders.AllChannelsName, "Colombia", "Deportes" }, folders.Select(f => f.Name));
        Assert.Equal(AllChannels, folders[0].Id);
    }

    [Fact]
    public void A_folder_is_found_by_name_in_any_case_and_without_accents()
    {
        var folders = LiveFolders.Parse(Categories(("10", "México"), ("11", "Deportes")), AllChannels);

        Assert.Equal(10, LiveFolders.Find(folders, "mexico", AllChannels));
        Assert.Equal(11, LiveFolders.Find(folders, " DEPORTES ", AllChannels));
        Assert.Equal(AllChannels, LiveFolders.Find(folders, "todos los canales", AllChannels));
        Assert.Null(LiveFolders.Find(folders, "Perú", AllChannels));
    }

    [Fact]
    public void A_channel_writes_a_strm_and_an_nfo_that_orders_and_hides_it()
    {
        var channel = new LiveChannelEntry("abc_123", "Canal Uno HD", "1", null);

        Assert.Equal("Canal Uno HD [portalito-abc_123]", LiveFiles.Stem(channel));
        Assert.Equal("http://srv/tv/abc_123\n", LiveFiles.Strm(channel, code => "http://srv/tv/" + code));
        var nfo = LiveFiles.Nfo(channel, "Colombia", new DateTime(2026, 12, 2, 11, 59, 0));
        Assert.Contains("<title>Canal Uno HD</title>", nfo);
        Assert.Contains("<dateadded>2026-12-02 11:59:00</dateadded>", nfo);
        Assert.Contains("<tag>portalito-siguiendo</tag>", nfo);
    }

    [Fact]
    public void Files_of_channels_no_longer_listed_are_stale_and_the_marker_stays()
    {
        var wanted = new HashSet<string> { "Uno [portalito-a]" };
        var files = new[]
        {
            "Uno [portalito-a].strm", "Uno [portalito-a].nfo", "Uno [portalito-a].jpg", "Uno [portalito-a]-thumb.jpg",
            "Dos [portalito-b].strm", "Dos [portalito-b]-thumb.jpg", "portalito-envivo-colombia.txt",
        };

        Assert.Equal(new[] { "Dos [portalito-b].strm", "Dos [portalito-b]-thumb.jpg" }, LiveFiles.Stale(files, wanted));
    }

    [Fact]
    public void The_permanent_live_url_verifies_and_is_not_interchangeable()
    {
        var signer = new ProxyUrlSigner("secret", "http://srv", TimeProvider.System);
        var url = signer.LivePlayUrl("abc_123");
        var signature = url[(url.IndexOf("s=", StringComparison.Ordinal) + 2)..];

        Assert.StartsWith("http://srv/Portalito/tv/abc_123.m3u8?s=", url);
        Assert.True(signer.VerifyLivePlay("abc_123", signature));
        Assert.False(signer.VerifyLivePlay("other", signature));
        Assert.False(signer.VerifyPlay("abc_123", string.Empty, signature));
    }

    [Fact]
    public void The_permanent_iptv_live_url_verifies_and_is_not_interchangeable()
    {
        var signer = new ProxyUrlSigner("secret", "http://srv", TimeProvider.System);
        var url = signer.XtreamLivePlayUrl("4242");
        var signature = url[(url.IndexOf("s=", StringComparison.Ordinal) + 2)..];

        Assert.StartsWith("http://srv/Portalito/xtv/4242.m3u8?s=", url);
        Assert.True(signer.VerifyXtreamLivePlay("4242", signature));
        Assert.False(signer.VerifyXtreamLivePlay("4243", signature));
        // Neither a portal channel of the same code nor the expiring IPTV route takes it.
        Assert.False(signer.VerifyLivePlay("4242", signature));
        Assert.False(signer.VerifyXtreamLivePlaylist("4242", 0, signature));
    }

    [Fact]
    public void An_iptv_category_is_found_by_name_whatever_decorates_it()
    {
        var categories = new[]
        {
            new Xtream.XtreamCategory("7", "⚽ ZONA \"UNO\" / DOS ⚽ "), new Xtream.XtreamCategory("9", "México"), new Xtream.XtreamCategory("12", "MEXICO"),
        };

        Assert.Equal("7", IptvLive.Find(categories, "zona uno dos")?.Id);
        Assert.Equal("9", IptvLive.Find(categories, " mexico ")?.Id);
        Assert.Null(IptvLive.Find(categories, "Deportes"));
        Assert.Null(IptvLive.Find(categories, "⚽"));
    }

    [Fact]
    public void An_iptv_channel_becomes_an_entry_with_a_clean_name_and_its_own_code()
    {
        var entry = IptvLive.Entry(new Xtream.XtreamLiveItem(4242, "AR | Canal Uno HD", "http://icons.test/uno.png", "7"));

        Assert.Equal("x4242", entry.Code);
        Assert.Equal("4242", IptvLive.StreamId(entry.Code));
        Assert.Equal(Channels.ChannelDisplayName.Clean("AR | Canal Uno HD"), entry.Name);
        Assert.Equal("http://icons.test/uno.png", entry.PosterUrl);
        Assert.Equal("http://srv/xtv/4242\n", LiveFiles.Strm(entry, code => "http://srv/xtv/" + IptvLive.StreamId(code)));
        Assert.EndsWith("[portalito-x4242]", LiveFiles.Stem(entry));
    }

    [Theory]
    [InlineData("ESPN 2 · AR HD #2", "ESPN 2 HD")]
    [InlineData("ESPN · SD", "ESPN SD")]
    [InlineData("ESPN · US", "ESPN")]
    [InlineData("ESPN 8", "ESPN 8")]
    public void An_iptv_channel_is_ordered_by_its_name_and_quality_alone(string clean, string expected)
        => Assert.Equal(expected, IptvLive.OrderName(clean));

    [Fact]
    public void Copies_of_an_iptv_channel_follow_one_of_each()
    {
        var names = new[] { "ESPN · SD", "ESPN · HD", "ESPN · FHD #2", "ESPN 2 · SD", "ESPN 2 · AR HD" };
        var order = LiveChannelOrder.Arrange(names.Select((n, i) => new LiveChannelEntry("x" + i, IptvLive.OrderName(n), null, null)).ToList(), numberedFeedsAreCopies: false);

        Assert.Equal(new[] { "x2", "x4" }, order.Take(2).Select(c => c.Code)); // the best ESPN, the best ESPN 2
    }

    [Fact]
    public void Channel_cards_are_wide_or_square_jpegs_with_or_without_a_logo()
    {
        using var logo = new SkiaSharp.SKBitmap(64, 64);
        using var data = SkiaSharp.SKImage.FromBitmap(logo).Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        foreach (var bytes in new[] { data.ToArray(), null, new byte[] { 1, 2, 3 } })
        {
            using var card = SkiaSharp.SKBitmap.Decode(Collage.CollageRenderer.RenderCard(bytes, "Canal Uno HD"));
            Assert.Equal(1280, card.Width);
            Assert.Equal(720, card.Height);
            using var square = SkiaSharp.SKBitmap.Decode(Collage.CollageRenderer.RenderCard(bytes, "Canal Uno HD", 800, 800));
            Assert.Equal(800, square.Height);
        }
    }
}
