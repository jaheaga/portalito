using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Portal;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class DiscoveryBrowserTests
{
    private static JsonObject Tv(int id, string name, string original, string firstAir, string poster = "/p.jpg")
        => new() { ["id"] = id, ["name"] = name, ["original_name"] = original, ["first_air_date"] = firstAir, ["poster_path"] = poster };

    private static JsonObject Movie(int id, string title, string original, string released)
        => new() { ["id"] = id, ["title"] = title, ["original_title"] = original, ["release_date"] = released };

    private static string Results(params JsonObject[] results)
        => new JsonObject { ["results"] = new JsonArray(results.Select(r => (JsonNode?)r).ToArray()) }.ToJsonString();

    private static JsonObject Asset(string id, string name, string alias, string programType, string releaseTime)
        => new() { ["contentId"] = id, ["name"] = name, ["alias"] = alias, ["programType"] = programType, ["releaseTime"] = releaseTime };

    [Fact]
    public void Rows_parse_label_source_and_parameters_skipping_bad_ones()
    {
        var rows = DiscoveryBrowser.ParseRows(
            "Tendencias | trending | window=day type=tv; Series coreanas | Discover-TV | country=KR\nBroken | nosuchsource;  | trending ; Solo | popular-movies");

        Assert.Equal(new[] { "Tendencias", "Series coreanas", "Solo" }, rows.Select(r => r.Label));
        Assert.Equal("discover-tv", rows[1].Source); // lowercased
        Assert.Equal("day", rows[0].Params["window"]);
        Assert.Equal("KR", rows[1].Params["country"]);
        Assert.Empty(rows[2].Params);
    }

    [Fact]
    public void The_default_rows_are_the_seeded_tmdb_rows_with_the_platform_rows()
    {
        var rows = DiscoveryBrowser.ParseRows(Configuration.PluginConfiguration.DefaultFeaturedRows);

        Assert.Equal(
            new[]
            {
                "Tendencias", "Estrenos en cine", "Próximamente", "Películas populares", "Series populares",
                "Originales Netflix", "Apple TV+", "Disney+", "HBO", "Prime Video", "Paramount+", "BBC", "En emisión hoy",
                "Anime del momento", "Anime mejor valorado", "Películas de anime", "Shonen", "Seinen", "Shojo y Josei",
                "Isekai", "Vida escolar", "Recuentos de la vida", "Ciencia ficción y espacio", "Sobrenatural y mitología",
                "Deportes", "Mecha", "Series coreanas", "Películas mejor valoradas", "Series mejor valoradas",
            },
            rows.Select(r => r.Label));
        Assert.All(rows, r => Assert.NotNull(TmdbLists.Endpoint(r)));
        Assert.Equal("213", TmdbLists.Endpoint(rows[5])!.Value.Query["with_networks"]);
        Assert.Equal("100", TmdbLists.Endpoint(rows[5])!.Value.Query["vote_count.gte"]);
        Assert.Equal("4|332|3|100", TmdbLists.Endpoint(rows[11])!.Value.Query["with_networks"]);
        Assert.Equal("GB", TmdbLists.Endpoint(rows[11])!.Value.Query["with_origin_country"]);
        Assert.Equal("ja", TmdbLists.Endpoint(rows[13])!.Value.Query["with_original_language"]); // Anime del momento: Japanese only
        Assert.Equal("207826", TmdbLists.Endpoint(rows[16])!.Value.Query["with_keywords"]); // Shonen
        Assert.Equal("16,10764,10767", TmdbLists.Endpoint(rows[26])!.Value.Query["without_genres"]); // Series coreanas
        Assert.Equal(Configuration.PluginConfiguration.DefaultFeaturedRows, new Configuration.PluginConfiguration().FeaturedRows);
    }

    [Fact]
    public void A_network_row_lists_a_platforms_originals_by_name_or_id()
    {
        var endpoint = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("HBO | discover-tv | network=HBO,1024,nope").Single())!.Value;

        Assert.Equal("49|3186|1024", endpoint.Query["with_networks"]);
        Assert.False(endpoint.Query.ContainsKey("with_watch_providers"));

        var bbc = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("BBC | discover-tv | network=bbc country=GB").Single())!.Value;
        Assert.Equal("4|332|3|100", bbc.Query["with_networks"]);
        Assert.Equal("GB", bbc.Query["with_origin_country"]);
    }

    [Fact]
    public void A_keyword_row_filters_by_tmdb_keywords_with_comma_as_or()
    {
        var row = DiscoveryBrowser.ParseRows("Isekai | discover-tv | country=JP genre=16 keyword=237451 nokeyword=9194,195669").Single();
        var endpoint = TmdbLists.Endpoint(row)!.Value;

        Assert.Equal("237451", endpoint.Query["with_keywords"]);
        Assert.Equal("9194|195669", endpoint.Query["without_keywords"]);
        Assert.Equal("16", endpoint.Query["with_genres"]);
    }

    [Fact]
    public void A_person_row_lists_titles_with_any_of_those_people_in_the_cast()
    {
        var endpoint = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("Stand-up latino | discover-movies | person=2021651,1678526 genre=35 maxruntime=85").Single())!.Value;

        Assert.Equal("2021651|1678526", endpoint.Query["with_cast"]);
        Assert.Equal("85", endpoint.Query["with_runtime.lte"]);
    }

    [Fact]
    public void A_provider_row_lists_what_streams_there_in_a_region()
    {
        var inColombia = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("En Prime | discover-movies | provider=prime region=co").Single())!.Value;
        var noRegion = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("Netflix | discover-tv | provider=netflix").Single())!.Value;
        var unknown = TmdbLists.Endpoint(DiscoveryBrowser.ParseRows("X | discover-tv | provider=unknown").Single())!.Value;

        Assert.Equal("9|119", inColombia.Query["with_watch_providers"]);
        Assert.Equal("CO", inColombia.Query["watch_region"]);
        Assert.Equal("flatrate", inColombia.Query["with_watch_monetization_types"]);
        Assert.Equal(TmdbLists.DefaultRegion, noRegion.Query["watch_region"]);
        Assert.False(unknown.Query.ContainsKey("watch_region"));
    }

    [Fact]
    public void A_row_keeps_its_id_wherever_it_sits_in_the_list()
    {
        var tmdb = new TmdbClient(new FakeTmdbTransport(), "key", TimeProvider.System);
        var before = new DiscoveryBrowser(tmdb, TimeProvider.System, DiscoveryBrowser.ParseRows("Series populares | popular-tv; Películas de anime | discover-movies"));
        var after = new DiscoveryBrowser(tmdb, TimeProvider.System, DiscoveryBrowser.ParseRows("Series populares | popular-tv; Disney+ | discover-tv | network=disney; Películas de anime | discover-movies"));
        var anime = DiscoveryBrowser.RowKey("Películas de anime");

        Assert.Equal(1, before.IndexOfRow(anime));
        Assert.Equal(2, after.IndexOfRow(anime));
        Assert.NotEqual(anime, DiscoveryBrowser.RowKey("Disney+"));
        Assert.Equal(anime, DiscoveryBrowser.RowKey(" Películas de anime "));
        Assert.InRange(anime, 100_000_000, 999_999_999);
        Assert.Equal(-1, after.IndexOfRow(1)); // an id from when rows were numbered by position finds nothing
    }

    [Fact]
    public void Trending_defaults_to_all_titles_this_week()
    {
        var endpoint = TmdbLists.Endpoint(new FeaturedRow("T", "trending", new Dictionary<string, string>()))!.Value;

        Assert.Equal("trending/all/week", endpoint.Path);
        Assert.Null(endpoint.IsSeries);
        Assert.Equal(TmdbLists.DefaultPages, endpoint.Pages);
    }

    [Fact]
    public void Discover_maps_comma_alternatives_to_tmdb_or_filters()
    {
        var row = DiscoveryBrowser.ParseRows("Anime | discover-tv | country=JP,KR genre=16 nogenre=10764 year=2024 pages=9").Single();
        var endpoint = TmdbLists.Endpoint(row)!.Value;

        Assert.Equal("discover/tv", endpoint.Path);
        Assert.True(endpoint.IsSeries);
        Assert.Equal("JP|KR", endpoint.Query["with_origin_country"]);
        Assert.Equal("16", endpoint.Query["with_genres"]);
        Assert.Equal("10764", endpoint.Query["without_genres"]);
        Assert.Equal("2024", endpoint.Query["first_air_date_year"]);
        Assert.Equal("popularity.desc", endpoint.Query["sort_by"]);
        Assert.Equal(TmdbLists.MaxPages, endpoint.Pages); // clamped
    }

    [Fact]
    public async Task A_list_pairs_spanish_and_english_titles_and_skips_people()
    {
        var tmdb = new FakeTmdbTransport
        {
            Body = (path, q) => q["page"] != "1" ? Results()
                : q["language"] == "es-MX"
                    ? Results(
                        new JsonObject { ["id"] = 1, ["media_type"] = "tv", ["name"] = "El juego del calamar", ["original_name"] = "오징어 게임", ["first_air_date"] = "2021-09-17", ["poster_path"] = "/sq.jpg" },
                        new JsonObject { ["id"] = 9, ["media_type"] = "person", ["name"] = "Somebody" })
                    : Results(new JsonObject { ["id"] = 1, ["media_type"] = "tv", ["name"] = "Squid Game" }),
        };
        var client = new TmdbClient(tmdb, "key", TimeProvider.System);

        var entries = await client.ListAsync(new FeaturedRow("T", "trending", new Dictionary<string, string>()), CancellationToken.None);

        var entry = Assert.Single(entries);
        Assert.True(entry.IsSeries);
        Assert.Equal("El juego del calamar", entry.Title);
        Assert.Equal("Squid Game", entry.EnglishTitle);
        Assert.Equal(2021, entry.Year);
        Assert.Equal("https://image.tmdb.org/t/p/w342/sq.jpg", entry.PosterUrl);
        Assert.All(tmdb.Requests, r => Assert.Equal("trending/all/week", r.Path));
    }

    [Fact]
    public void A_series_matches_by_alias_without_its_season_marker_preferring_the_closest_season()
    {
        var entry = new TmdbEntry("1", true, "El juego del calamar", "Squid Game", "오징어 게임", 2021, null);
        var candidates = new[]
        {
            Asset("S3", "El juego del calamar T3", "Squid Game S3", "teleplay", "2025-06-27"),
            Asset("S1", "El juego del calamar T1", "Squid Game S1", "teleplay", "2021-09-17"),
            Asset("M", "Squid Game", "Squid Game", "movie", "2021-01-01"), // wrong kind
        };

        Assert.Equal("S1", PortalJson.Str(DiscoveryBrowser.PickMatch(candidates, entry)!["contentId"]));
    }

    [Fact]
    public void A_movie_must_be_within_a_year()
    {
        var entry = new TmdbEntry("2", false, "Duna", "Dune", "Dune", 2021, null);
        var candidates = new[]
        {
            Asset("OLD", "Dune", "Dune", "movie", "1985-03-04"),
            Asset("NEW", "Duna", "Dune", "movie", "2021-10-22"),
        };

        Assert.Equal("NEW", PortalJson.Str(DiscoveryBrowser.PickMatch(candidates, entry)!["contentId"]));
        Assert.Null(DiscoveryBrowser.PickMatch(new[] { candidates[0] }, entry));
    }

    [Fact]
    public void A_movie_dated_by_its_latin_american_release_still_matches_the_closest_year_winning()
    {
        var entry = new TmdbEntry("129", false, "El viaje de Chihiro", "Spirited Away", "千と千尋の神隠し", 2001, null);
        Assert.Equal("LATAM", PortalJson.Str(DiscoveryBrowser.PickMatch(new[] { Asset("LATAM", "El viaje de Chihiro", "", "movie", "2003-07-18") }, entry)!["contentId"]));

        var remake = new TmdbEntry("3", false, "Suspiria", "Suspiria", "Suspiria", 2018, null);
        var candidates = new[]
        {
            Asset("FAR", "Suspiria", "", "movie", "2015-01-01"),
            Asset("NEAR", "Suspiria", "", "movie", "2019-02-01"),
        };
        Assert.Equal("NEAR", PortalJson.Str(DiscoveryBrowser.PickMatch(candidates, remake)!["contentId"]));
        Assert.Null(DiscoveryBrowser.PickMatch(new[] { Asset("OLD", "Suspiria", "", "movie", "1977-02-01") }, remake));
    }

    [Fact]
    public void A_name_with_a_version_label_or_year_suffix_still_matches()
    {
        var titan = new TmdbEntry("1429", true, "Ataque a los titanes", "Attack on Titan", "進撃の巨人", 2013, null);
        Assert.NotNull(DiscoveryBrowser.PickMatch(new[] { Asset("AOT", "Attack on Titan - Español Latino (2013)", "", "teleplay", "2013-04-07") }, titan));
        Assert.NotNull(DiscoveryBrowser.PickMatch(new[] { Asset("AOT2", "Attack on Titan-Spanish audio (2013)", "", "teleplay", "2013-04-07") }, titan));

        var solo = new TmdbEntry("127532", true, "Solo Leveling", "Solo Leveling", "俺だけレベルアップな件", 2024, null);
        Assert.NotNull(DiscoveryBrowser.PickMatch(new[] { Asset("SL", "Solo Leveling (2024)", "", "teleplay", "2024-01-07") }, solo));
    }

    [Fact]
    public void The_latin_american_copy_of_a_movie_beats_a_closer_dated_copy_under_another_languages_name()
    {
        var entry = new TmdbEntry("299534", false, "Avengers: Endgame", "Avengers: Endgame", "Avengers: Endgame", 2019, null);
        var candidates = new[]
        {
            Asset("PT", "Vingadores: Ultimato", "Avengers: Endgame", "movie", "2019-04-25"),
            Asset("ES", "Avengers: Endgame", "Avengers: Endgame", "movie", "2020-01-01"),
        };

        Assert.Equal("ES", PortalJson.Str(DiscoveryBrowser.PickMatch(candidates, entry)!["contentId"]));
    }

    [Fact]
    public void A_year_in_the_portal_name_must_agree_so_a_remake_is_not_taken_for_the_original()
    {
        var anime = new TmdbEntry("37854", true, "One Piece", "One Piece", "ワンピース", 1999, null);
        Assert.Null(DiscoveryBrowser.PickMatch(new[] { Asset("LA", "One Piece (2023)", "", "teleplay", "2023-08-31") }, anime));

        var liveAction = new TmdbEntry("111110", true, "One Piece", "One Piece", "One Piece", 2023, null);
        Assert.NotNull(DiscoveryBrowser.PickMatch(new[] { Asset("LA", "One Piece (2023)", "", "teleplay", "2023-08-31") }, liveAction));
        Assert.Equal(2013, DiscoveryBrowser.NamedYear("Attack on Titan - Español Latino (2013)"));
        Assert.Null(DiscoveryBrowser.NamedYear("1917"));
    }

    [Theory]
    [InlineData("Attack on Titan - Español Latino (2013)", "Attack on Titan")]
    [InlineData("Los Simpson - Español Latino", "Los Simpson")]
    [InlineData("Solo Leveling (2024)", "Solo Leveling")]
    [InlineData("Akira (Castellano)", "Akira")]
    [InlineData("Stand-up latino", "Stand-up latino")] // no separator: part of the title
    [InlineData("1917", "1917")]
    public void Version_labels_and_bracketed_years_are_stripped(string name, string expected)
        => Assert.Equal(expected, DiscoveryBrowser.WithoutVersionLabels(name));

    [Theory]
    [InlineData(7.84, 12000, 7.8)]
    [InlineData(8.0, 10, 8.0)]
    [InlineData(10.0, 9, null)] // too few votes to mean anything
    [InlineData(0.0, 500, null)]
    public void A_list_entry_carries_tmdbs_vote_average_once_enough_people_voted(double average, int votes, double? expected)
    {
        var result = Tv(1, "Serie", "Series", "2020-01-01");
        result["vote_average"] = average;
        result["vote_count"] = votes;

        var entry = TmdbLists.ToEntries(new[] { result }, new Dictionary<string, JsonObject>(), isSeries: true, "https://img.test").Single();

        Assert.Equal(expected, entry.Rating);
    }

    [Fact]
    public void A_row_with_nolang_drops_those_original_languages_keeping_unknown_ones()
    {
        var results = new[] { Movie(1, "Akira", "AKIRA", "1988-07-16"), Movie(2, "Shrek", "Shrek", "2001-05-18"), Movie(3, "Sin idioma", "X", "2020-01-01"), Movie(4, "Parasyte", "P", "2020-01-01") };
        results[0]["original_language"] = "ja";
        results[1]["original_language"] = "en";
        results[3]["original_language"] = "KO";
        var entries = TmdbLists.ToEntries(results, new Dictionary<string, JsonObject>(), isSeries: false, "https://img.test");
        var row = DiscoveryBrowser.ParseRows("Animación | discover-movies | genre=16 nolang=ja,ko,zh").Single();

        var kept = TmdbLists.WithoutLanguages(entries, TmdbLists.ExcludedLanguages(row));

        Assert.Equal(new[] { "2", "3" }, kept.Select(e => e.Id));
        Assert.Equal("ja", entries[0].OriginalLanguage);
        Assert.Same(entries, TmdbLists.WithoutLanguages(entries, TmdbLists.ExcludedLanguages(DiscoveryBrowser.ParseRows("A | discover-movies | genre=16").Single())));
    }

    [Fact]
    public async Task A_row_keeps_only_portal_matches_in_tmdb_order_one_per_show()
    {
        var tmdb = new FakeTmdbTransport
        {
            Body = (path, q) => q["page"] != "1" ? Results() : Results(
                Tv(1, q["language"] == "es-MX" ? "Solo Leveling" : "Solo Leveling", "俺だけレベルアップな件", "2024-01-07"),
                Tv(2, q["language"] == "es-MX" ? "Serie inexistente" : "Missing Show", "없는 쇼", "2023-01-01"),
                Tv(3, q["language"] == "es-MX" ? "El juego del calamar" : "Squid Game", "오징어 게임", "2021-09-17")),
        };
        var portalTransport = new FakePortalTransport();
        portalTransport.Handler = r =>
        {
            if (r.Path == "v8/active")
            {
                return portalTransport.Ok(new JsonObject { ["userId"] = "u1", ["userToken"] = "tok" });
            }

            var items = r.Body["value"]!.GetValue<string>() switch
            {
                "Solo Leveling" => new[] { Asset("SL1", "Solo Leveling T1", "Ore dake reberu appu na ken S1", "teleplay", "2024-01-06"), Asset("SL2", "Solo Leveling T2", "Solo Leveling S2", "teleplay", "2025-01-06") },
                "El juego del calamar" => new[] { Asset("SQ1", "El juego del calamar T1", "Squid Game S1", "teleplay", "2021-09-17") },
                _ => Array.Empty<JsonObject>(),
            };
            return portalTransport.Ok(new JsonObject
            {
                ["searchItemList"] = new JsonArray(new JsonObject { ["itemList"] = new JsonArray(items.Select(i => (JsonNode?)i).ToArray()) }),
            });
        };
        var portal = new PortalClient(
            new PortalOptions { TripleDesKeyHex = PortalCipherTests.TestKeyHex, Hosts = new[] { "host-a.test" }, AppId = "com.example.app", DeviceSn = "TESTSN0001", Portal = "portal1" },
            portalTransport);
        var browser = new DiscoveryBrowser(new TmdbClient(tmdb, "key", TimeProvider.System), TimeProvider.System, DiscoveryBrowser.ParseRows("Anime | popular-tv"));

        var row = await browser.RowAsync(portal, 0, CancellationToken.None);

        Assert.Equal(new[] { "SL1", "SQ1" }, row.Select(t => PortalJson.Str(t.Item["contentId"]))); // unmatched show dropped, order kept
        var searches = portalTransport.Count("v3/searchByName");
        await browser.RowAsync(portal, 0, CancellationToken.None);
        Assert.Equal(searches, portalTransport.Count("v3/searchByName")); // cached
    }
}
