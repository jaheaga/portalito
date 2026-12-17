using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Recent;
using Jellyfin.Plugin.Portalito.Web;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class HomeLayoutTests
{
    private const string Data = "/data";

    // ---- library order ----

    [Fact]
    public void Arrange_puts_para_ti_then_the_season_then_the_servers_own_then_ours_and_live_last()
    {
        Guid paraTi = Guid.NewGuid(), navidad = Guid.NewGuid(), movies = Guid.NewGuid(), nuevas = Guid.NewGuid(), netflix = Guid.NewGuid(), live = Guid.NewGuid(), hidden = Guid.NewGuid();
        var ours = new[] { paraTi, nuevas, netflix, navidad, live };

        var order = RecentLibraries.Arrange(
            displayed: new[] { live, netflix, movies, navidad, nuevas, paraTi },
            ordered: new[] { live, netflix, movies, navidad, nuevas, paraTi, hidden },
            ours,
            lead: new[] { paraTi },
            seasonal: new[] { navidad },
            last: new[] { live });

        Assert.Equal(new[] { paraTi, navidad, movies, nuevas, netflix, live, hidden }, order);
    }

    [Fact]
    public void Arrange_for_someone_who_wants_live_tv_first_puts_the_live_libraries_ahead_of_para_ti()
    {
        Guid paraTi = Guid.NewGuid(), navidad = Guid.NewGuid(), movies = Guid.NewGuid(), nuevas = Guid.NewGuid(), colombia = Guid.NewGuid(), deportes = Guid.NewGuid();
        var ours = new[] { paraTi, nuevas, navidad, colombia, deportes };

        var order = RecentLibraries.Arrange(
            displayed: new[] { paraTi, navidad, movies, nuevas, colombia, deportes },
            ordered: new[] { paraTi, navidad, movies, nuevas, colombia, deportes },
            ours,
            lead: new[] { paraTi },
            seasonal: new[] { navidad },
            last: new[] { colombia, deportes },
            liveFirst: true);

        // The live libraries keep their own order among themselves, then everything else as for everyone.
        Assert.Equal(new[] { colombia, deportes, paraTi, navidad, movies, nuevas }, order);
    }

    [Fact]
    public void Arrange_out_of_season_keeps_the_library_in_its_usual_place_and_does_nothing_when_already_arranged()
    {
        Guid paraTi = Guid.NewGuid(), nuevas = Guid.NewGuid(), navidad = Guid.NewGuid();
        var ours = new[] { paraTi, nuevas, navidad };

        var order = RecentLibraries.Arrange(new[] { navidad, nuevas, paraTi }, Array.Empty<Guid>(), ours, new[] { paraTi }, Array.Empty<Guid>(), Array.Empty<Guid>());
        Assert.Equal(new[] { paraTi, nuevas, navidad }, order);

        Assert.Null(RecentLibraries.Arrange(order!, order!, ours, new[] { paraTi }, Array.Empty<Guid>(), Array.Empty<Guid>()));
    }

    [Fact]
    public void Genre_and_series_rows_follow_each_persons_taste_inside_their_band()
    {
        Guid nuevas = Guid.NewGuid(), netflix = Guid.NewGuid(), accion = Guid.NewGuid(), terror = Guid.NewGuid(), familia = Guid.NewGuid(), live = Guid.NewGuid();
        var ours = new[] { nuevas, netflix, accion, terror, familia, live };
        var taste = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Terror"] = 5, ["Suspense"] = 2, ["Familia"] = 1 };
        var affinity = new Dictionary<Guid, double>
        {
            [accion] = RecentLibraries.Affinity(new[] { "Acción", "Aventura" }, taste),
            [terror] = RecentLibraries.Affinity(new[] { "terror", "Suspense" }, taste),
            [familia] = RecentLibraries.Affinity(new[] { "Familia", "Animación" }, taste),
        };

        Assert.Equal(new[] { nuevas, netflix, terror, familia, accion, live }, RecentLibraries.Personal(ours, affinity));
        Assert.Equal(ours, RecentLibraries.Personal(ours, null));
    }

    [Fact]
    public void A_person_with_no_history_keeps_the_set_order()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();

        Assert.Equal(new[] { a, b }, RecentLibraries.Personal(new[] { a, b }, new Dictionary<Guid, double> { [a] = 0, [b] = 0 }));
    }

    [Theory]
    [InlineData(2026, 12, 1, true)]
    [InlineData(2026, 12, 31, true)]
    [InlineData(2027, 1, 6, true)]
    [InlineData(2027, 1, 7, false)]
    [InlineData(2026, 11, 30, false)]
    public void Navidad_is_in_season_from_december_first_to_epiphany(int year, int month, int day, bool inSeason)
        => Assert.Equal(inSeason, RecentLibraries.InSeason(new PluginConfiguration().SeasonalLibraries, new DateTime(year, month, day)).Contains("navidad"));

    [Fact]
    public void Seasons_that_dont_read_are_skipped()
    {
        var seasons = RecentLibraries.ParseSeasons("Navidad: 12-01 - 01-06; Verano: 13-01 - 02-01; : 01-01 - 01-02; Halloween 10-01 - 10-31;\nHalloween: 10-15 - 10-31");

        Assert.Equal(new[] { ("Navidad", 1201, 106), ("Halloween", 1015, 1031) }, seasons);
    }

    // ---- names ----

    [Fact]
    public void Renamed_libraries_keep_their_folder_and_marker()
    {
        var plan = RecentLibraries.Plan(new PluginConfiguration { TmdbApiKey = "k", RecentSeriesCatalog = "s", RecentMoviesCatalog = "m", RecentAnimeCatalog = "a" }, Data);

        var family = plan.Single(p => p.Key == "genre-family");
        Assert.Equal("En familia", family.Name);
        Assert.Equal("En familia", family.Spec!.Name);
        Assert.Equal(Path.Combine(Data, "portalito", "novedades", "categorias", "familiares"), family.Root);
        Assert.Equal("portalito-categoria-familiares.txt", family.Marker);

        Assert.Equal(new[] { "Series nuevas", "Películas nuevas", "Anime nuevo" }, plan.Where(p => p.Group == LibraryGroup.Novedades).Select(p => p.Name));
        Assert.Equal("portalito-novedades-series.txt", plan.Single(p => p.Key == LibraryPresets.NovedadesSeries).Marker);
    }

    [Fact]
    public void Para_ti_is_called_populares_para_empezar_while_it_holds_only_trending_titles()
    {
        var root = Path.Combine(Path.GetTempPath(), "ptl-starter-" + Guid.NewGuid().ToString("N"));
        try
        {
            ForYou.MarkStarter(root, starter: true);
            Assert.Equal("Populares para empezar", ForYou.TitleFor(root));

            ForYou.MarkStarter(root, starter: false);
            Assert.Equal("Para ti", ForYou.TitleFor(root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void Library_lists_name_each_para_ti_by_its_title()
    {
        Guid paraTi = Guid.NewGuid(), netflix = Guid.NewGuid();
        var json = new JsonObject
        {
            ["Items"] = new JsonArray
            {
                new JsonObject { ["Name"] = "Para ti · Ana", ["Id"] = paraTi.ToString("N") },
                new JsonObject { ["Name"] = "Netflix", ["Id"] = netflix.ToString("N") },
            },
            ["TotalRecordCount"] = 2,
        }.ToJsonString();

        var renamed = JsonNode.Parse(HomeTitlesMiddleware.RenameForYou(json, new Dictionary<Guid, string> { [paraTi] = "Para ti" }))!;

        Assert.Equal("Para ti", renamed["Items"]![0]!["Name"]!.GetValue<string>());
        Assert.Equal("Netflix", renamed["Items"]![1]!["Name"]!.GetValue<string>());
        Assert.Equal("not json", HomeTitlesMiddleware.RenameForYou("not json", new Dictionary<Guid, string> { [paraTi] = "Para ti" }));
    }

    [Theory]
    [InlineData("/UserViews", true)]
    [InlineData("/jellyfin/UserViews", true)]
    [InlineData("/Users/abc/Views", true)]
    [InlineData("/Views", false)]
    [InlineData("/Items", false)]
    public void Library_lists_are_recognized(string path, bool expected) => Assert.Equal(expected, HomeTitlesMiddleware.IsUserViews(path));

    // ---- Wholphin ----

    [Fact]
    public void Wholphin_home_follows_the_users_libraries_sized_for_a_tv()
    {
        Guid paraTi = Guid.NewGuid(), nuevas = Guid.NewGuid(), live = Guid.NewGuid();

        var home = JsonNode.Parse(WholphinHome.Build(new[]
        {
            new HomeLibrary(paraTi, HomeRowKind.ForYou, "Populares para empezar"),
            new HomeLibrary(nuevas, HomeRowKind.Library),
            new HomeLibrary(Guid.NewGuid(), HomeRowKind.Skip),
            new HomeLibrary(live, HomeRowKind.Live),
        }))!;

        Assert.Equal(1, home["version"]!.GetValue<int>());
        var rows = home["rows"]!.AsArray();
        Assert.Equal(new[] { "ContinueWatching", "NextUp", "CustomEndpoint", "ByParent", "ByParent" }, rows.Select(r => r!["type"]!.GetValue<string>()));

        Assert.Equal(160, rows[0]!["viewOptions"]!["heightDp"]!.GetValue<int>());
        Assert.True(rows[0]!["viewOptions"]!["showTitles"]!.GetValue<bool>());
        Assert.Equal(160, rows[1]!["viewOptions"]!["heightDp"]!.GetValue<int>());

        Assert.Equal("Populares para empezar", rows[2]!["title"]!.GetValue<string>());
        Assert.Equal("Portalito/ForYou", rows[2]!["endpoint"]!.GetValue<string>());
        Assert.Equal("WIDE", rows[2]!["viewOptions"]!["aspectRatio"]!.GetValue<string>());

        Assert.Equal(nuevas, Guid.Parse(rows[3]!["parentId"]!.GetValue<string>()));
        Assert.Equal("TALL", rows[3]!["viewOptions"]!["aspectRatio"]!.GetValue<string>());
        Assert.Equal("DateCreated", rows[3]!["sort"]!["sort"]!.GetValue<string>());

        Assert.Equal("SQUARE", rows[4]!["viewOptions"]!["aspectRatio"]!.GetValue<string>());
        Assert.Equal("FIT", rows[4]!["viewOptions"]!["contentScale"]!.GetValue<string>());
    }

    [Fact]
    public void Top_10_is_a_shared_mixed_library_right_after_para_ti_that_needs_tmdb()
    {
        var plan = RecentLibraries.Plan(new PluginConfiguration { TmdbApiKey = "k" }, Data, new[] { new ForYouUser(Guid.NewGuid(), "Ana") });

        // "Hoy en vivo" sits between them (the default settings have live rows).
        Assert.Equal(new[] { RecentLibraries.ForYouKey(plan[0].ForUser!.Value), RecentLibraries.TodayKey, RecentLibraries.TopKey }, plan.Take(3).Select(p => p.Key));
        var top = plan[2];
        Assert.Equal("Top 10 de hoy", top.Name);
        Assert.Null(top.Spec!.Type);
        Assert.Null(top.Spec.OnlyFor);
        Assert.True(top.Active);
        Assert.True(RecentLibraries.IsMarker(top.Marker!));

        Assert.Equal("Needs a TMDB API key", RecentLibraries.Plan(new PluginConfiguration(), Data).Single(p => p.Key == RecentLibraries.TopKey).Problem);
        Assert.False(RecentLibraries.Plan(new PluginConfiguration { TmdbApiKey = "k", DisabledLibraries = "top-10" }, Data).Single(p => p.Key == RecentLibraries.TopKey).Enabled);
    }

    [Fact]
    public void Wholphin_library_rows_can_leave_out_what_was_watched_and_top_10_keeps_everything()
    {
        Guid comedia = Guid.NewGuid(), top = Guid.NewGuid(), live = Guid.NewGuid();
        var libraries = new[]
        {
            new HomeLibrary(top, HomeRowKind.Wide, "Top 10 de hoy"),
            new HomeLibrary(comedia, HomeRowKind.Library, "Comedia"),
            new HomeLibrary(live, HomeRowKind.Live),
        };

        var rows = JsonNode.Parse(WholphinHome.Build(libraries, hideWatched: true))!["rows"]!.AsArray();
        static Dictionary<string, string> Query(JsonNode row) => row["query"]!.AsArray().ToDictionary(q => q!["key"]!.GetValue<string>(), q => q!["value"]!.GetValue<string>());

        var row = rows[3]!;
        Assert.Equal("CustomEndpoint", row["type"]!.GetValue<string>());
        Assert.Equal("Comedia", row["title"]!.GetValue<string>());
        Assert.Equal("Items", row["endpoint"]!.GetValue<string>());
        Assert.Equal(comedia.ToString("N"), Query(row)["parentId"]);
        Assert.Equal("false", Query(row)["isPlayed"]);
        Assert.Equal("DateCreated", Query(row)["sortBy"]);
        Assert.Equal("Descending", Query(row)["sortOrder"]);
        Assert.Equal("TALL", row["viewOptions"]!["aspectRatio"]!.GetValue<string>());
        Assert.Equal(172, row["viewOptions"]!["heightDp"]!.GetValue<int>());

        Assert.False(Query(rows[2]!).ContainsKey("isPlayed")); // "Top 10 de hoy": a ranking, every title
        Assert.Equal("ByParent", rows[4]!["type"]!.GetValue<string>()); // live channels: as they were

        // Off: the library row is Wholphin's own, as before.
        Assert.Equal("ByParent", JsonNode.Parse(WholphinHome.Build(libraries))!["rows"]![3]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Wholphin_draws_top_10_as_wide_cards()
    {
        var rows = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.Wide) }))!["rows"]!.AsArray();

        Assert.Equal("WIDE", rows[2]!["viewOptions"]!["aspectRatio"]!.GetValue<string>());
        Assert.Equal("THUMB", rows[2]!["viewOptions"]!["imageType"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wholphin_reads_a_personal_row_as_an_item_list_of_wide_cards_without_what_was_watched_when_asked(bool hideWatched)
    {
        var id = Guid.NewGuid();
        var rows = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(id, HomeRowKind.Mixed, "Viajes en el tiempo") }, hideWatched: hideWatched))!["rows"]!.AsArray();

        var row = rows[2]!;
        Assert.Equal("Viajes en el tiempo", row["title"]!.GetValue<string>());
        Assert.Equal("Items", row["endpoint"]!.GetValue<string>());
        Assert.Equal("WIDE", row["viewOptions"]!["aspectRatio"]!.GetValue<string>());
        var query = row["query"]!.AsArray().ToDictionary(q => q!["key"]!.GetValue<string>(), q => q!["value"]!.GetValue<string>());
        Assert.Equal(id.ToString("N"), query["parentId"]);
        Assert.Equal(hideWatched, query.ContainsKey("isPlayed"));
    }

    [Fact]
    public void Destacados_leads_the_wholphin_home_and_para_ti_continues_after_it()
    {
        var rows = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.ForYou) }, featured: true))!["rows"]!.AsArray();

        Assert.Equal("Destacados", rows[0]!["title"]!.GetValue<string>());
        Assert.Equal(200, rows[0]!["viewOptions"]!["heightDp"]!.GetValue<int>()); // "Para ti"'s size
        Assert.Equal("limit", rows[0]!["query"]![0]!["key"]!.GetValue<string>());
        Assert.Equal("6", rows[0]!["query"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("ContinueWatching", rows[1]!["type"]!.GetValue<string>());
        Assert.Equal("NextUp", rows[2]!["type"]!.GetValue<string>());
        Assert.Equal("startIndex", rows[3]!["query"]![0]!["key"]!.GetValue<string>());

        // Without a "Para ti" there's nothing to feature.
        var plain = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library) }, featured: true))!["rows"]!.AsArray();
        Assert.Equal("ContinueWatching", plain[0]!["type"]!.GetValue<string>());
        Assert.Equal("NextUp", plain[1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void A_wholphin_because_row_asks_for_its_row_by_title_too()
    {
        var rows = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library) }, because: new[] { "Porque viste A", "Porque viste B" }))!["rows"]!.AsArray();
        var second = rows.Single(r => r!["title"]?.GetValue<string>() == "Porque viste B")!["query"]!.AsArray()
            .ToDictionary(q => q!["key"]!.GetValue<string>(), q => q!["value"]!.GetValue<string>());
        Assert.Equal("1", second["slot"]);
        Assert.Equal("Porque viste B", second["title"]);
    }

    [Fact]
    public void A_because_row_is_found_by_title_and_never_lends_another_rows_titles()
    {
        var a = new BecauseRow("Porque viste A", new[] { Guid.NewGuid() });
        var b = new BecauseRow("Porque viste B", new[] { Guid.NewGuid() });
        var rows = new[] { b, a };

        Assert.Same(a, BecauseYouWatched.Pick(rows, 0, "Porque viste A"));
        Assert.Null(BecauseYouWatched.Pick(rows, 0, "Porque viste C"));
        Assert.Same(b, BecauseYouWatched.Pick(rows, 0, null));
        Assert.Null(BecauseYouWatched.Pick(rows, 2, null));
        Assert.Null(BecauseYouWatched.Pick(Array.Empty<BecauseRow>(), 0, "Porque viste A"));

        // Two rows named alike ("Dune" the film and the series): each slot keeps its own.
        var dune1 = new BecauseRow("Porque viste Dune", new[] { Guid.NewGuid() });
        var dune2 = new BecauseRow("Porque viste Dune", new[] { Guid.NewGuid() });
        Assert.Same(dune2, BecauseYouWatched.Pick(new[] { dune1, dune2 }, 1, "Porque viste Dune"));
    }

    [Fact]
    public void Kept_because_rows_survive_their_file()
    {
        var at = new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);
        var rows = new[] { new BecauseRow("Porque viste A", new[] { Guid.NewGuid(), Guid.NewGuid() }) };

        var read = BecauseYouWatched.Read(BecauseYouWatched.Write(at, rows));

        Assert.NotNull(read);
        Assert.Equal(at, read!.Value.At);
        Assert.Equal(rows[0].Title, read.Value.Rows.Single().Title);
        Assert.Equal(rows[0].Items, read.Value.Rows.Single().Items);
        Assert.Null(BecauseYouWatched.Read("not json"));
        Assert.Null(BecauseYouWatched.Read("{}"));
        Assert.Empty(BecauseYouWatched.Read("{\"At\":\"2026-12-12T20:00:00Z\",\"Rows\":[{\"Title\":null,\"Items\":[]}]}")!.Value.Rows);
    }

    [Fact]
    public void Because_rows_are_all_kept_when_they_land_after_the_same_library()
    {
        string[] Titles(IReadOnlyList<HomeLibrary> libraries)
            => JsonNode.Parse(WholphinHome.Build(libraries, because: new[] { "Porque viste A", "Porque viste B" }))!["rows"]!.AsArray()
                .Select(r => r!["title"]?.GetValue<string>()).OfType<string>().Where(t => t.StartsWith("Porque", StringComparison.Ordinal)).ToArray();

        // The new titles' row is the last library: both rows go after it, in their order.
        var lastNew = new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library), new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library, IsNew: true) };
        Assert.Equal(new[] { "Porque viste A", "Porque viste B" }, Titles(lastNew));

        // No new titles, "Para ti" or Top: still both.
        var plain = new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library), new HomeLibrary(Guid.NewGuid(), HomeRowKind.Library) };
        Assert.Equal(new[] { "Porque viste A", "Porque viste B" }, Titles(plain));
    }

    [Fact]
    public void The_web_page_is_left_alone_with_both_off_and_names_the_new_rows()
    {
        var page = "<html><body></body></html>";
        Assert.Equal(page, HomeTitlesMiddleware.WithBanner(page, featured: false, because: false));

        var id = Guid.NewGuid();
        Assert.Contains("newIds:[\"" + id.ToString("N") + "\"]", HomeTitlesMiddleware.WithBanner(page, newLibraries: new[] { id }), StringComparison.Ordinal);
        Assert.Contains("todayIds:[\"" + id.ToString("N") + "\"]", HomeTitlesMiddleware.WithBanner(page, todayLibraries: new[] { id }), StringComparison.Ordinal);
    }

    [Fact]
    public void The_web_page_loads_the_banner_once()
    {
        var page = "<html><body><div id=app></div></body></html>";
        var once = HomeTitlesMiddleware.WithBanner(page);

        Assert.Contains("<script src=\"../Portalito/Web/banner.js\" defer></script></body>", once, StringComparison.Ordinal);
        Assert.Equal(once, HomeTitlesMiddleware.WithBanner(once));
        Assert.Equal("no body", HomeTitlesMiddleware.WithBanner("no body"));
        Assert.True(HomeTitlesMiddleware.IsWebIndex("/web/index.html"));
        Assert.True(HomeTitlesMiddleware.IsWebIndex("/jellyfin/web/"));
        Assert.False(HomeTitlesMiddleware.IsWebIndex("/web/main.js"));
    }

    [Theory]
    [InlineData("Scrubs (2026)", "Scrubs")]
    [InlineData("Doctor Who", "Doctor Who")]
    [InlineData("1917", "1917")]
    public void Row_titles_drop_a_trailing_year(string name, string expected) => Assert.Equal(expected, BecauseYouWatched.CleanTitle(name));

    // ---- refresh and users ----

    [Fact]
    public void Para_ti_refreshes_when_a_title_is_marked_watched_or_a_favorite_by_hand()
    {
        Assert.True(RecentTrigger.RefreshesForYou(UserDataSaveReason.TogglePlayed, isTitle: true));
        Assert.True(RecentTrigger.RefreshesForYou(UserDataSaveReason.UpdateUserRating, isTitle: true));
        Assert.False(RecentTrigger.RefreshesForYou(UserDataSaveReason.PlaybackProgress, isTitle: true));
        Assert.False(RecentTrigger.RefreshesForYou(UserDataSaveReason.Import, isTitle: true));
        Assert.False(RecentTrigger.RefreshesForYou(UserDataSaveReason.TogglePlayed, isTitle: false));
    }

    [Fact]
    public void The_web_settings_id_is_the_one_jellyfin_saves_them_under()
        => Assert.Equal(Guid.Parse("3ce5b65d-e116-d731-65d1-efc4a30ec35c"), Users.UserSetup.WebSettingsId);

    [Fact]
    public void The_web_home_puts_continue_watching_first_and_library_tiles_last()
    {
        Assert.Equal(Jellyfin.Database.Implementations.Enums.HomeSectionType.Resume, Users.UserSetup.WebHome[0]);
        Assert.Equal(Jellyfin.Database.Implementations.Enums.HomeSectionType.SmallLibraryTiles, Users.UserSetup.WebHome[^1]);
    }

    [Fact]
    public void New_settings_are_on_by_default()
    {
        var config = new PluginConfiguration();

        Assert.True(config.ArrangeLibraries && config.WholphinHome && config.NewUserSetup && config.HideUsersFromLogin);
        Assert.Equal("Navidad: 12-01 - 01-06", config.SeasonalLibraries);
    }
}
