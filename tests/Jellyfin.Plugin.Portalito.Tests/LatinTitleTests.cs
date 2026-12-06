using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Metadata;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LatinTitleTests
{
    private static TmdbInfo Info(string latin, string original) => new(null, null, Id: 1, Title: latin, OriginalTitle: original);

    [Fact]
    public void A_translated_title_wins_over_a_portuguese_portal_name()
        => Assert.Equal("Ant-Man y la Avispa", TmdbClient.LatinTitle("Homem-Formiga e a Vespa", Info("Ant-Man y la Avispa", "Ant-Man and the Wasp")));

    [Fact]
    public void An_original_kept_in_latin_america_wins_only_over_the_portuguese_name()
    {
        var endgame = Info("Avengers: Endgame", "Avengers: Endgame");

        Assert.True(TmdbClient.NeedsPortuguese("Vingadores: Ultimato", endgame));
        Assert.Equal("Avengers: Endgame", TmdbClient.LatinTitle("Vingadores: Ultimato", endgame, "Vingadores: Ultimato"));

        // A Spanish name TMDB has no translation for stays.
        Assert.Equal("Vengadores: Ultimátum", TmdbClient.LatinTitle("Vengadores: Ultimátum", endgame, "Vingadores: Ultimato"));
    }

    [Fact]
    public void Without_tmdb_or_with_the_same_name_the_portal_name_stays()
    {
        Assert.Equal("Coco", TmdbClient.LatinTitle("Coco", null));
        Assert.Equal("Coco", TmdbClient.LatinTitle("Coco", Info("COCO", "Coco")));
        Assert.False(TmdbClient.NeedsPortuguese("Coco", Info("Coco", "Coco")));
    }

    [Fact]
    public void The_spanish_named_twin_is_picked_over_one_matched_by_its_alias()
    {
        JsonObject Item(string id, string name, string alias)
            => new() { ["contentId"] = id, ["name"] = name, ["alias"] = alias, ["programType"] = "1", ["releaseTime"] = "2019-04-24" };
        var entry = new TmdbEntry("299534", false, "Avengers: Endgame", "Avengers: Endgame", "Avengers: Endgame", 2019, null);

        var pick = DiscoveryBrowser.PickMatch(new[] { Item("pt", "Vingadores: Ultimato", "Avengers: Endgame"), Item("es", "Avengers: Endgame", "Avengers: Endgame") }, entry);

        Assert.Equal("es", pick?["contentId"]?.GetValue<string>());
    }
}
