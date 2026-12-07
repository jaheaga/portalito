using Jellyfin.Plugin.Portalito.Live;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class LiveChannelOrderTests
{
    private static IReadOnlyList<LiveChannelEntry> Channels(params string[] names)
        => names.Select((n, i) => new LiveChannelEntry("c" + i, n, null, null)).ToList();

    private static IReadOnlyList<string> Order(params string[] names)
        => LiveChannelOrder.Arrange(Channels(names)).Select(c => c.Name).ToList();

    [Theory]
    [InlineData("RCN HD+", "rcn")]
    [InlineData("RCN COL HD", "rcn")]
    [InlineData("CARACOL COL FHD", "caracol")]
    [InlineData("WIN SPORTS PLUS+ HD", "win sports+")]
    [InlineData("WIN Sports+ COL HD", "win sports+")]
    [InlineData("WIN SPORTS PLUS+ 2 HD", "win sports+ 2")]
    [InlineData("TNT SERIES COLOMBIA HD", "tnt series")]
    [InlineData("SEÑAL COLOMBIA FHD", "senal")]
    [InlineData("TELEANTIOQUIA  HD", "teleantioquia")]
    public void A_copy_is_known_by_its_channel(string name, string brand)
        => Assert.Equal(brand, LiveChannelOrder.Brand(name));

    [Fact]
    public void One_copy_of_each_channel_comes_first_with_the_most_watched_leading()
    {
        var order = Order(
            "CANAL 1 COL HD", "NTN 24 HD", "City TV", "RCN HD", "RCN HD+", "RCN FHD", "Telepacifico", "WIN Sports HD",
            "WIN Sports COL HD", "WIN Sports+ COL HD", "WIN SPORTS PLUS+ 2 HD", "WIN SPORTS PLUS+ HD", "Win Sports 1",
            "Win Sports 2", "CARACOL COL HD", "CARACOL FHD", "Caracol 2", "TV Agro", "CARACOL INTERNACIONAL FHD");

        Assert.Equal(
            new[]
            {
                "CARACOL FHD", "RCN FHD", "CANAL 1 COL HD", "WIN Sports HD", "WIN Sports+ COL HD", "NTN 24 HD",
                "CARACOL INTERNACIONAL FHD", "City TV", "Telepacifico", "TV Agro",

                // The other copies, in the portal's order.
                "RCN HD", "RCN HD+", "WIN Sports COL HD", "WIN SPORTS PLUS+ 2 HD", "WIN SPORTS PLUS+ HD", "Win Sports 1",
                "Win Sports 2", "CARACOL COL HD", "Caracol 2",
            },
            order);
    }

    [Fact]
    public void A_numbered_channel_with_no_plain_copy_is_a_channel_of_its_own()
    {
        Assert.Equal(new[] { "DAZN 3 HD", "DAZN 1 HD", "Teletica 7 HD", "CANAL 13 CHILE HD" }, Order("Teletica 7 HD", "DAZN 3 HD", "CANAL 13 CHILE HD", "DAZN 1 HD"));
    }

    [Fact]
    public void A_channel_spelled_with_or_without_spaces_is_one_channel()
        => Assert.Equal(new[] { "TELEMEDELLIN HD", "Tele Medellin" }, Order("Tele Medellin", "TELEMEDELLIN HD"));

    [Theory]
    [InlineData("fox sports 1 usa", "fox sports")]
    [InlineData("caracol internacional", "caracol internacional")]
    [InlineData("rcn novelas", "rcn novelas")]
    [InlineData("tnt sports premium", "tnt sports")]
    public void A_channel_takes_the_place_of_the_longest_listed_name_it_starts_with(string brand, string entry)
        => Assert.Equal(LiveChannelOrder.Popular.ToList().IndexOf(entry), LiveChannelOrder.Rank(brand));

    [Fact]
    public void Channels_nobody_ranks_keep_the_portal_order()
        => Assert.Equal(new[] { "Zeta", "Alfa", "Beta" }, Order("Zeta", "Alfa", "Beta"));
}
