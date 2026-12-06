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

    [Theory]
    [InlineData("Vingadores: Ultimato", true)]
    [InlineData("A Família Mitchell e a Revolta das Máquinas", true)]
    [InlineData("10 Coisas que Eu Odeio em Você", true)]
    [InlineData("Ant-Man y la Avispa", false)]
    [InlineData("El Hombre Araña 3", false)]
    [InlineData("Shingeki no Kyojin", false)]
    public void Portuguese_looking_names_are_checked(string name, bool check)
        => Assert.Equal(check, LatinNames.MaybePortuguese(name));

    [Fact]
    public void A_looked_up_name_is_kept_and_saved()
    {
        var path = Path.Combine(Path.GetTempPath(), "ptl-latin-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var names = new LatinNames(path);
            var key = LatinNames.KeyFor(false, "Homem de Ferro", 2008);
            Assert.False(names.TryGet(key, out _));
            names.Record(key, "Iron Man: El hombre de hierro");
            names.Record(LatinNames.KeyFor(false, "A Dona do Pedaço", 2019), null);
            names.Flush();

            var again = new LatinNames(path);
            Assert.True(again.TryGet(key, out var shown));
            Assert.Equal("Iron Man: El hombre de hierro", shown);
            Assert.True(again.TryGet(LatinNames.KeyFor(false, "A Dona do Pedaço", 2019), out var kept));
            Assert.Null(kept);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Title_names_are_read_one_per_line_or_semicolon_and_match_loosely()
    {
        var names = LatinNames.ParseOverrides("Guardiões da Galáxia = Guardianes de la Galaxia;Timão & Pumba=Timón y Pumba\n bad line \n = nothing\nOs Vingadores da Costa Oeste (1999) = Los Vengadores de la Costa Oeste");

        Assert.Equal(3, names.Count);
        Assert.Equal("Guardianes de la Galaxia", LatinNames.Override(names, "GUARDIÕES DA GALÁXIA"));
        Assert.Equal("Timón y Pumba", LatinNames.Override(names, "Timão & Pumba (1995)"));
        Assert.Equal("Los Vengadores de la Costa Oeste", LatinNames.Override(names, "Os Vingadores da Costa Oeste"));
        Assert.Null(LatinNames.Override(names, "Coco"));
        Assert.Empty(LatinNames.ParseOverrides(null));
    }
}
