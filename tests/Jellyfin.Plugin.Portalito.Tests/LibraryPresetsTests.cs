using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class LibraryPresetsTests
{
    private const string Data = "/data";

    private static PluginConfiguration Config(string disabled = "", bool tmdb = true, bool catalogs = true, string custom = "")
        => new()
        {
            TmdbApiKey = tmdb ? "k" : string.Empty,
            RecentSeriesCatalog = catalogs ? "Series" : string.Empty,
            RecentMoviesCatalog = catalogs ? "Películas" : string.Empty,
            RecentAnimeCatalog = catalogs ? "Anime" : string.Empty,
            DisabledLibraries = disabled,
            CategoryLibraries = custom,
        };

    [Fact]
    public void Preset_keys_and_folders_are_unique()
    {
        Assert.Equal(LibraryPresets.All.Count, LibraryPresets.All.Select(p => p.Key).Distinct().Count());
        Assert.Equal(LibraryPresets.All.Count, LibraryPresets.All.Select(p => RecentLibraries.Slug(p.Name)).Distinct().Count());
    }

    [Fact]
    public void Every_row_preset_is_one_valid_row_of_movies_or_of_series()
    {
        foreach (var preset in LibraryPresets.All.Where(p => p.Group != LibraryGroup.Novedades))
        {
            var row = Assert.Single(DiscoveryBrowser.ParseRows(preset.Row));
            Assert.True(TmdbLists.Sources.TryGetValue(row.Source, out var source), preset.Key);
            Assert.NotNull(source!.IsSeries);
            Assert.Equal(preset.Group == LibraryGroup.Genres, source.IsSeries == false);
        }
    }

    [Fact]
    public void Anime_rows_are_japanese_only_and_western_animation_leaves_out_asian_languages()
    {
        string Row(string key) => LibraryPresets.All.Single(p => p.Key == key).Row!;

        Assert.Contains("lang=ja", Row("genre-anime-movies"));
        Assert.Contains("lang=ja", Row("series-anime"));
        foreach (var key in new[] { "genre-animation", "series-animated" })
        {
            var row = Assert.Single(DiscoveryBrowser.ParseRows(Row(key)));
            Assert.Equal(new[] { "ja", "ko", "zh" }, TmdbLists.ExcludedLanguages(row).Order());
        }

        Assert.DoesNotContain("10762", Row("series-animated")); // children's shows stay
    }

    [Fact]
    public void A_library_row_that_leaves_languages_out_reads_more_tmdb_pages()
    {
        FeaturedRow Row(string key) => Assert.Single(DiscoveryBrowser.ParseRows(LibraryPresets.All.Single(p => p.Key == key).Row));

        Assert.Equal(RecentSyncTask.FilteredPages, RecentSyncTask.LibraryPages(Row("series-animated"), series: true));
        Assert.Equal(RecentSyncTask.FilteredPages, RecentSyncTask.LibraryPages(Row("genre-animation"), series: false));
        Assert.True(RecentSyncTask.LibraryPages(Row("series-anime"), series: true) < RecentSyncTask.FilteredPages);
    }

    [Fact]
    public void Presets_follow_the_agreed_home_order()
    {
        Assert.Equal(
            new[] { LibraryPresets.NovedadesSeries, LibraryPresets.NovedadesMovies, LibraryPresets.NovedadesAnime },
            LibraryPresets.All.Take(3).Select(p => p.Key));
        var groups = LibraryPresets.All.Select(p => p.Group).ToList();
        Assert.Equal(groups.OrderBy(g => g), groups);
        Assert.Equal(new[] { "Netflix", "Apple TV", "Disney+", "Prime Video", "HBO Max", "Paramount+" }, LibraryPresets.All.Where(p => p.Group == LibraryGroup.Platforms).Select(p => p.Name));
    }

    [Fact]
    public void Everything_is_on_by_default()
    {
        var config = new PluginConfiguration();

        Assert.True(config.LibrariesEnabled);
        Assert.Empty(config.DisabledLibraries);
        Assert.All(RecentLibraries.Plan(Config(), Data), p => Assert.True(p.Active, p.Key));
    }

    [Fact]
    public void Switched_off_libraries_are_not_active()
    {
        var plan = RecentLibraries.Plan(Config("genre-horror, PLATFORM-PARAMOUNT;novedades-anime"), Data);

        Assert.Equal(new[] { "novedades-anime", "platform-paramount", "genre-horror" }, plan.Where(p => !p.Active).Select(p => p.Key));
        Assert.All(plan.Where(p => !p.Active), p => Assert.Null(p.Problem));
    }

    [Fact]
    public void The_master_switch_turns_every_library_off()
    {
        var config = Config(custom: "Western | discover-movies | genre=37");
        config.LibrariesEnabled = false;

        Assert.All(RecentLibraries.Plan(config, Data), p => Assert.False(p.Active));
    }

    [Fact]
    public void Novedades_without_a_catalog_says_so()
    {
        var plan = RecentLibraries.Plan(Config(catalogs: false), Data);

        Assert.All(plan.Where(p => p.Group == LibraryGroup.Novedades), p =>
        {
            Assert.False(p.Active);
            Assert.Equal("Choose a catalog", p.Problem);
        });
        Assert.All(plan.Where(p => p.Group != LibraryGroup.Novedades), p => Assert.True(p.Active));
    }

    [Fact]
    public void Row_libraries_need_the_tmdb_key_and_novedades_dont()
    {
        var plan = RecentLibraries.Plan(Config(tmdb: false), Data);

        Assert.All(plan.Where(p => p.Group is not LibraryGroup.Novedades and not LibraryGroup.Live), p => Assert.Equal("Needs a TMDB API key", p.Problem));
        Assert.All(plan.Where(p => p.Group is LibraryGroup.Novedades or LibraryGroup.Live), p => Assert.True(p.Active));
    }

    [Fact]
    public void Novedades_libraries_keep_their_folders_markers_and_stores()
    {
        var plan = RecentLibraries.Plan(Config(), Data);
        var movies = plan.Single(p => p.Key == LibraryPresets.NovedadesMovies);

        Assert.Equal("Películas", movies.Catalog);
        Assert.False(movies.Shows);
        Assert.Equal(RecentLibraries.Movies, movies.Spec);
        Assert.Equal(Path.Combine(Data, "portalito", "novedades", "peliculas"), movies.Root);
        Assert.Equal("novedades-peliculas.json", RecentLibraries.StoreOf(movies.Spec!.MarkerFile));
        Assert.Equal("categoria-netflix.json", RecentLibraries.StoreOf(plan.Single(p => p.Key == "platform-netflix").Spec!.MarkerFile));
    }

    [Fact]
    public void Custom_rows_come_after_the_built_in_ones()
    {
        var config = Config(custom: "Western | discover-movies | genre=37; Películas populares = Populares; Tendencias; Nada = Algo; Netflix | discover-tv | network=netflix");
        config.FeaturedRows = "Películas populares | popular-movies; Tendencias | trending";
        var custom = RecentLibraries.Plan(config, Data).Where(p => p.Group == LibraryGroup.Custom).ToList();

        Assert.Equal(new[] { "Western", "Populares", "Tendencias", "Algo", "Netflix" }, custom.Select(p => p.Name));
        Assert.True(custom[0].Active);
        Assert.True(custom[1].Active);
        Assert.Equal("The row mixes movies and series", custom[2].Problem);
        Assert.Equal("No Destacado row called \"Nada\"", custom[3].Problem);
        Assert.Equal("Same name as a built-in library", custom[4].Problem);
    }

    [Fact]
    public void Live_libraries_come_last_one_per_folder()
    {
        var config = Config(custom: "Western | discover-movies | genre=37");
        Assert.Equal("Colombia; Deportes", new PluginConfiguration().LiveLibraryFolders);

        var plan = RecentLibraries.Plan(config, Data);
        Assert.Equal(
            new[] { "Series animadas", "Western", "En vivo · Colombia", "En vivo · Deportes" },
            plan.TakeLast(4).Select(p => p.Name));

        var deportes = plan.Single(p => p.Key == "live-deportes");
        Assert.Equal(LibraryGroup.Live, deportes.Group);
        Assert.Equal("Deportes", deportes.LiveFolder);
        Assert.True(deportes.Active);
        Assert.Equal(MediaBrowser.Model.Entities.CollectionTypeOptions.homevideos, deportes.Spec!.Type);
        Assert.Equal(Path.Combine(Data, "portalito", "novedades", "envivo", "deportes"), deportes.Root);
        Assert.True(RecentLibraries.IsMarker(deportes.Spec.MarkerFile));
    }

    [Fact]
    public void Live_folders_parse_in_order_without_repeats()
        => Assert.Equal(new[] { "México", "Deportes" }, RecentLibraries.ParseLiveFolders("México;\n Deportes ; deportes; MEXICO; ;"));

    [Fact]
    public void Iptv_live_folders_parse_with_their_row_names()
    {
        Assert.Equal("Kids Niños", RecentLibraries.ParseIptvLiveFolders("Infantiles = Kids/Niños")[0].Name);
        var folders = RecentLibraries.ParseIptvLiveFolders("⚽ ZONA \"UNO\" / DOS ⚽ = Uno ;\n Deportes+ ; deportes ; = Nada ; ⚽⚽ ; Cine = ");

        Assert.Equal(
            new[] { ("⚽ ZONA \"UNO\" / DOS ⚽", "Uno"), ("Deportes+", "Deportes+"), ("Cine", "Cine") },
            folders.Select(f => (f.Category, f.Name)));
        Assert.Equal("ZONA UNO DOS", RecentLibraries.PlainName("⚽ ZONA \"UNO\" / DOS ⚽"));
    }

    [Fact]
    public void Iptv_live_libraries_follow_the_portal_ones_in_their_own_folders()
    {
        var config = Config();
        config.XtreamBaseUrl = "http://iptv.test";
        config.XtreamUsername = "u";
        config.XtreamPassword = "p";
        config.IptvLiveLibraryFolders = "ZONA UNO = Uno; Deportes; Otra = Colombia";

        var plan = RecentLibraries.Plan(config, Data);
        Assert.Equal(
            new[] { "En vivo · Colombia", "En vivo · Deportes", "En vivo · Uno", "En vivo · Deportes", "En vivo · Colombia" },
            plan.TakeLast(5).Select(p => p.Name));

        var uno = plan.Single(p => p.Key == "iptv-live-zona-uno");
        Assert.True(uno.Iptv);
        Assert.True(uno.Active);
        Assert.Equal(LibraryGroup.Live, uno.Group);
        Assert.Equal("ZONA UNO", uno.LiveFolder);
        Assert.Equal(Path.Combine(Data, "portalito", "novedades", "envivo", "iptv_zona-uno"), uno.Root);
        Assert.Equal("portalito-envivo-iptv_zona-uno.txt", uno.Spec!.MarkerFile);
        Assert.True(RecentLibraries.IsMarker(uno.Spec.MarkerFile));

        // A category named like a portal folder can't be a second library of the same name, and isn't kept as one.
        var deportes = plan.Single(p => p.Key == "iptv-live-deportes");
        Assert.Equal("Same name as another library", deportes.Problem);
        Assert.False(deportes.Active);
        Assert.False(deportes.Wanted);
        Assert.NotEqual(plan.Single(p => p.Key == "live-deportes").Root, Path.Combine(Data, "portalito", "novedades", "envivo", RecentLibraries.IptvLiveFolderName("Deportes")));
        Assert.Equal("Same name as another library", plan.Single(p => p.Key == "iptv-live-otra").Problem);
    }

    [Fact]
    public void Iptv_event_channels_make_one_library_after_the_iptv_categories()
    {
        var config = Config();
        config.XtreamBaseUrl = "http://iptv.test";
        config.XtreamUsername = "u";
        config.XtreamPassword = "p";
        config.IptvLiveLibraryFolders = "ZONA UNO = Uno";
        Assert.DoesNotContain(RecentLibraries.Plan(config, Data), p => p.LiveFolder == RecentLibraries.IptvEventsCategory);

        config.IptvEventChannels = "LA LIGA TV; DAZN";
        var plan = RecentLibraries.Plan(config, Data);
        var events = plan.Last();
        Assert.Equal("iptv-live__events", events.Key);
        Assert.Equal("En vivo · Eventos", events.Name);
        Assert.True(events.Iptv);
        Assert.True(events.Active);
        Assert.Equal(RecentLibraries.IptvEventsCategory, events.LiveFolder);
        Assert.Equal(Path.Combine(Data, "portalito", "novedades", "envivo", "iptv__eventos"), events.Root);
        Assert.Equal("portalito-envivo-iptv__eventos.txt", events.Spec!.MarkerFile);
        Assert.True(RecentLibraries.IsMarker(events.Spec.MarkerFile));

        // An account category named "Eventos" or "Events" is a library of its own, in its own folder, under its own key.
        config.IptvLiveLibraryFolders = "Eventos = Eventos IPTV; Events = Events IPTV";
        plan = RecentLibraries.Plan(config, Data);
        Assert.NotEqual(plan.Single(p => p.Key == "iptv-live-eventos").Root, plan.Single(p => p.Key == "iptv-live__events").Root);
        Assert.Single(plan, p => p.Key == "iptv-live-events");

        // Other name parts are other contents: a change of them alone calls for a sync.
        var before = RecentTrigger.Signature(config, Data);
        config.IptvEventChannels = "LA LIGA TV; DAZN; PARAMOUNT+";
        Assert.True(RecentTrigger.Changes(before, RecentTrigger.Signature(config, Data)).Fill);

        // The stand-in category can't be chosen as an account category.
        Assert.Empty(RecentLibraries.ParseIptvLiveFolders(RecentLibraries.IptvEventsCategory));
    }

    [Theory]
    [InlineData("LA LIGA TV 4 Solo Eventos · FHD #2", true)]
    [InlineData("la liga tv 3 multi audio", true)]
    [InlineData("DAZN 1 FHD opc-3", true)]
    [InlineData("ESP-4: DAZN Formula 1 HD", true)]
    [InlineData("PARAMOUNT+ FHD", true)]
    [InlineData("Paramount Network", false)]
    [InlineData("DAZNX", false)]
    [InlineData("LIGA ENDESA 2", false)]
    public void Event_channels_are_matched_by_parts_of_their_names(string name, bool matches)
    {
        var parts = RecentLibraries.ParseIptvEventChannels("LA LIGA TV; dazn;  ; PARAMOUNT+; DAZN");
        Assert.Equal(3, parts.Count);
        Assert.Equal(matches, RecentLibraries.IsEventChannel(name, parts));
    }

    [Theory]
    [InlineData("Adultos (xxx)", true)]
    [InlineData("ADULTOS PREMIUM", true)]
    [InlineData("XXX", true)]
    [InlineData("CANALES +18", true)]
    [InlineData("DEPORTES", false)]
    [InlineData("24/7 PREMIUM REDCOL TV", false)]
    public void Adult_categories_are_never_searched_for_event_channels(string category, bool adult)
        => Assert.Equal(adult, RecentLibraries.IsAdultCategory(category));

    [Fact]
    public void Iptv_live_libraries_need_the_iptv_source()
    {
        var config = Config();
        config.IptvLiveLibraryFolders = "ZONA UNO";

        var uno = RecentLibraries.Plan(config, Data).Single(p => p.Key == "iptv-live-zona-uno");
        Assert.Equal("Needs the IPTV source", uno.Problem);
        Assert.False(uno.Active);
        Assert.DoesNotContain(RecentLibraries.Plan(Config(), Data), p => p.Iptv);
    }

    [Fact]
    public void A_live_folder_dropped_from_the_list_is_stale()
    {
        var before = RecentLibraries.Plan(Config(), Data).Where(p => p.Group == LibraryGroup.Live)
            .Select(p => new ExistingLibrary(p.Name, p.Root!, p.Spec!.MarkerFile)).ToList();
        var config = Config();
        config.LiveLibraryFolders = "Deportes";

        Assert.Equal(new[] { "En vivo · Colombia" }, RecentLibraries.Stale(before, RecentLibraries.Plan(config, Data)).Select(s => s.Name));
    }

    [Fact]
    public void Only_our_marker_files_count()
    {
        Assert.True(RecentLibraries.IsMarker("portalito-novedades-peliculas.txt"));
        Assert.True(RecentLibraries.IsMarker("portalito-categoria-netflix.txt"));
        Assert.False(RecentLibraries.IsMarker("portalito-siguiendo.txt"));
        Assert.False(RecentLibraries.IsMarker("notes.txt"));
    }

    [Fact]
    public void Libraries_switched_off_renamed_or_moved_are_stale_and_the_rest_are_not()
    {
        var plan = RecentLibraries.Plan(Config("genre-horror", custom: "Nuevo nombre | discover-movies | genre=37"), Data);
        ExistingLibrary Existing(string key)
        {
            var p = plan.Single(l => l.Key == key);
            return new ExistingLibrary(p.Name, p.Root!, p.Spec!.MarkerFile);
        }

        var kept = Existing("genre-action");
        var off = Existing("genre-horror");
        var renamed = new ExistingLibrary("Viejo nombre", Path.Combine(Data, "portalito", "novedades", "categorias", "viejo-nombre"), "portalito-categoria-viejo-nombre.txt");
        var moved = kept with { Location = "/elsewhere/accion" };

        var stale = RecentLibraries.Stale(new[] { kept, off, renamed, moved }, plan);

        Assert.Equal(new[] { off, renamed, moved }, stale);
    }

    [Fact]
    public void Libraries_that_are_on_but_cant_be_built_right_now_are_never_stale()
    {
        // Every library exists on the server, built with a full configuration.
        var full = Config(custom: "Populares = Mis populares");
        full.FeaturedRows = "Populares | popular-movies";
        var existing = RecentLibraries.Plan(full, Data)
            .Where(p => p.Spec is not null)
            .Select(p => new ExistingLibrary(p.Name, p.Root!, p.Spec!.MarkerFile))
            .ToList();
        Assert.Equal(28, existing.Count);

        // The TMDB key cleared for a while, the catalogs blanked by mistake, the Destacado row renamed: nothing goes.
        var broken = Config(tmdb: false, catalogs: false, custom: "Populares = Mis populares");
        broken.FeaturedRows = "Renombrada | popular-movies";
        Assert.Empty(RecentLibraries.Stale(existing, RecentLibraries.Plan(broken, Data)));

        // Removing the custom entry (or switching libraries off) does remove them.
        Assert.Equal(new[] { "Mis populares" }, RecentLibraries.Stale(existing, RecentLibraries.Plan(Config(), Data)).Select(s => s.Name));
    }

    [Fact]
    public void Nothing_is_removed_while_the_plugin_is_not_configured()
    {
        // Settings Jellyfin couldn't load come back as defaults: no hosts, no custom libraries.
        Assert.False(LibraryCleaner.CanClean(new PluginConfiguration()));
        Assert.True(LibraryCleaner.CanClean(new PluginConfiguration { Hosts = "host-a" }));
    }

    [Fact]
    public void Libraries_a_user_ordered_but_cannot_see_keep_their_place()
    {
        Guid G(int n) => new(n, 0, 0, new byte[8]);
        var (movies, hidden, ours) = (G(1), G(2), G(10));

        Assert.Equal(new[] { movies, ours, hidden }, RecentLibraries.Order(new[] { movies, ours }, new[] { movies, hidden }, new[] { ours }));
    }

    [Fact]
    public void A_save_removes_what_disappeared_and_fills_what_appeared()
    {
        var before = RecentTrigger.Signature(Config(), Data);

        Assert.Equal((false, false), RecentTrigger.Changes(before, RecentTrigger.Signature(Config(), Data)));
        Assert.Equal((true, false), RecentTrigger.Changes(before, RecentTrigger.Signature(Config("genre-horror"), Data)));
        Assert.Equal((false, true), RecentTrigger.Changes(RecentTrigger.Signature(Config("genre-horror"), Data), before));

        var otherCatalog = Config();
        otherCatalog.RecentMoviesCatalog = "Estrenos";
        Assert.Equal((true, true), RecentTrigger.Changes(before, RecentTrigger.Signature(otherCatalog, Data)));

        var unrelated = Config();
        unrelated.EpgTimeZone = "America/Bogota";
        unrelated.SortFeaturedByRating = false;
        Assert.Equal((false, false), RecentTrigger.Changes(before, RecentTrigger.Signature(unrelated, Data)));
    }

    [Fact]
    public void A_library_switched_back_on_returns_to_its_place()
    {
        Guid G(int n) => new(n, 0, 0, new byte[8]);
        var (movies, series, pelis, accion, terror, netflix) = (G(1), G(10), G(11), G(12), G(13), G(14));
        var ours = new[] { series, pelis, accion, terror, netflix };
        var ordered = new[] { movies, series, pelis, accion, netflix };

        Assert.Equal(
            new[] { movies, series, pelis, accion, terror, netflix },
            RecentLibraries.Order(new[] { movies, series, pelis, accion, netflix, terror }, ordered, ours));

        // The first of ours goes before the later ones already placed.
        Assert.Equal(
            new[] { movies, series, pelis, accion, netflix },
            RecentLibraries.Order(new[] { movies, pelis, accion, netflix, series }, new[] { movies, pelis, accion, netflix }, new[] { series, pelis, accion, netflix }));
    }
}
