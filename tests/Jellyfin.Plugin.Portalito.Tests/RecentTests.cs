using System.Text.Json.Nodes;
using System.Xml.Linq;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Proxy;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

/// <summary>The "Novedades" libraries (Recently added): which movies they hold and the files that describe them. Synthetic data.</summary>
public class RecentTests
{
    private static readonly DateTime Today = new(2026, 12, 1);

    private readonly ProxyUrlSigner _signer = new("secret", "http://127.0.0.1:8096", TimeProvider.System);

    private static JsonObject Entry(string id, string? released, string type = "movie", string? name = null)
        => new()
        {
            ["contentId"] = id,
            ["name"] = name ?? "Title " + id,
            ["programType"] = type,
            ["releaseTime"] = released,
        };

    private static RecentMovie Movie(string id = "123", int? tmdb = null)
        => new(id, "Aquí", new DateTime(2026, 11, 27), Year: 2026, Plot: "Plot & more", Rating: 7.4f, Genres: new[] { "Drama" }, RunTimeTicks: TimeSpan.FromMinutes(104.4).Ticks, TmdbId: tmdb);

    // ---- which movies ----

    [Fact]
    public void Newest_movies_skip_series_future_and_undated_titles_newest_first()
    {
        var listing = new[]
        {
            Entry("1", "2026-11-20"),
            Entry("2", "2026-11-27"),
            Entry("3", "2026-12-10"),          // not out yet
            Entry("4", "2026-11-25", "teleplay"), // a series season
            Entry("5", null),                  // no release day
            Entry("6", "2026"),                // only a year
            Entry("2", "2026-11-27"),          // listed twice
        };

        var movies = RecentPlanner.NewestMovies(listing, Today, count: 10);

        Assert.Equal(new[] { "2", "1" }, movies.Select(m => m.ContentId));
    }

    [Fact]
    public void Newest_movies_are_capped_and_same_day_titles_keep_the_listing_order()
    {
        var listing = new[] { Entry("a", "2026-11-27"), Entry("b", "2026-11-28"), Entry("c", "2026-11-27"), Entry("d", "2026-11-01") };

        var movies = RecentPlanner.NewestMovies(listing, Today, count: 3);

        Assert.Equal(new[] { "b", "a", "c" }, movies.Select(m => m.ContentId));
    }

    [Fact]
    public void A_title_released_today_counts()
        => Assert.Single(RecentPlanner.NewestMovies(new[] { Entry("1", "2026-12-01 18:30:00") }, Today, count: 5));

    [Fact]
    public void A_known_runtime_wins_over_none()
        => Assert.Equal(42, RecentPlanner.Movie(Entry("1", "2026-11-01"), _ => 42)!.RunTimeTicks);

    [Theory]
    [InlineData("Películas", "code_a")]
    [InlineData(" películas ", "code_a")]
    [InlineData("CODE_B", "code_b")]
    [InlineData("Series", null)]
    [InlineData("  ", null)]
    public void The_catalog_is_found_by_code_or_label(string wanted, string? code)
    {
        var catalogs = new[] { new CatalogEntry("code_a", "Películas"), new CatalogEntry("code_b", "Anime") };

        Assert.Equal(code, RecentLibraries.FindCatalog(catalogs, wanted)?.Code);
    }

    [Fact]
    public void Newest_seasons_are_released_series_one_per_show_name_newest_first()
    {
        var listing = new[]
        {
            Entry("s1", "2026-11-20", "teleplay", "Alquimia T2"),
            Entry("s2", "2026-11-28", "teleplay", "Alquimia T3"),  // same show, newer season
            Entry("s3", "2026-11-25", "series", "Otra serie"),
            Entry("s4", "2026-12-24", "teleplay", "Futura"),       // not out yet
            Entry("m1", "2026-11-30"),                            // a movie
        };

        var seasons = RecentPlanner.NewestSeasons(listing, Today);

        Assert.Equal(new[] { "s2", "s3" }, seasons.Select(s => s.SeasonId));
        Assert.Equal(new DateTime(2026, 11, 28), seasons[0].Released);
    }

    [Fact]
    public void A_dated_show_and_all_its_episodes_carry_its_date()
    {
        var episodes = new[]
        {
            new MirrorEpisode("S1", "E1", 1, 1, "Uno", Aired: new DateTime(2026, 11, 2)),
            new MirrorEpisode("S1", "E2", 1, 2, "Dos", Aired: new DateTime(2026, 12, 30)), // dated ahead
            new MirrorEpisode("S1", "E3", 1, 3, "Tres"),
        };
        var show = new MirrorShow("111", "Alquimia", episodes, Added: new DateTime(2026, 11, 28));

        Assert.Equal("2026-11-28 00:00:00", XElement.Parse(FollowFiles.ShowNfo(show)).Element("dateadded")!.Value);
        Assert.Equal(
            new[] { "2026-11-28 00:00:00", "2026-11-28 00:00:00", "2026-11-28 00:00:00" },
            episodes.Select(e => XElement.Parse(FollowFiles.EpisodeNfo(show, e)).Element("dateadded")!.Value));
    }

    [Fact]
    public void A_siguiendo_show_is_not_dated()
    {
        var episode = new MirrorEpisode("S1", "E1", 1, 1, "Uno", Aired: new DateTime(2026, 11, 2));
        var show = new MirrorShow("111", "Alquimia", new[] { episode });

        Assert.Null(XElement.Parse(FollowFiles.ShowNfo(show)).Element("dateadded"));
        Assert.Null(XElement.Parse(FollowFiles.EpisodeNfo(show, episode)).Element("dateadded"));
    }

    // ---- "del momento" ranking ----

    private static Rated<string> R(string id, int daysAgo, double? rating, int? votes) => new(id, Today.AddDays(-daysAgo), rating, votes);

    [Fact]
    public void Top_rated_keeps_recent_well_voted_titles_best_first()
    {
        var candidates = new[]
        {
            R("obscure", 3, 9.8, 4),     // a handful of votes: says nothing
            R("good", 5, 8.1, 900),
            R("better", 20, 8.6, 300),
            R("unrated", 1, null, null),
            R("tie-more-votes", 10, 8.1, 5000),
            R("old", 45, 9.9, 9000),     // outside 30 days
            R("future", -3, 9.0, 100),   // not out yet
        };

        var top = RecentPlanner.TopRated(candidates, Today, minVotes: 25, minFill: 2, cap: 10);

        Assert.Equal(new[] { "better", "tie-more-votes", "good" }, top);
    }

    [Fact]
    public void Top_rated_looks_further_back_when_the_last_month_is_thin()
    {
        var candidates = new[] { R("recent", 5, 7.0, 100), R("six-weeks", 45, 8.0, 100), R("ten-weeks", 70, 9.0, 100), R("too-old", 120, 9.9, 100) };

        Assert.Equal(new[] { "six-weeks", "recent" }, RecentPlanner.TopRated(candidates, Today, 25, minFill: 2, cap: 10));
        Assert.Equal(new[] { "ten-weeks", "six-weeks", "recent" }, RecentPlanner.TopRated(candidates, Today, 25, minFill: 3, cap: 10));
        Assert.Equal(new[] { "ten-weeks", "six-weeks", "recent" }, RecentPlanner.TopRated(candidates, Today, 25, minFill: 50, cap: 10)); // never past 90 days
    }

    [Fact]
    public void A_rank_becomes_a_date_added_that_jellyfin_orders_best_first()
    {
        var first = RecentPlanner.RankAdded(Today, 0);
        var second = RecentPlanner.RankAdded(Today, 1);

        Assert.True(first > second);
        Assert.Equal(Today.Date, second.Date);
        Assert.Equal("2026-12-01 11:59:00", XElement.Parse(RecentFiles.MovieNfo(Movie() with { Added = second })).Element("dateadded")!.Value);
    }

    [Fact]
    public void A_ranked_shows_newest_episode_carries_its_rank_so_the_tv_row_follows_it()
    {
        var rank = RecentPlanner.RankAdded(Today, 3);
        var episodes = new[]
        {
            new MirrorEpisode("S1", "E1", 1, 1, "Uno", Aired: new DateTime(2026, 11, 2)),
            new MirrorEpisode("S1", "E2", 1, 2, "Dos", Aired: new DateTime(2026, 11, 9)),
            new MirrorEpisode("S1", "E3", 1, 3, "Tres", Aired: new DateTime(2026, 11, 16)),
        };
        var show = new MirrorShow("1", "X", episodes, Added: rank);

        // Every episode carries the rank (though they aired weeks ago): so Jellyfin shows the series' card.
        Assert.Equal(rank, FollowFiles.EpisodeAdded(show, episodes[0]));
        Assert.Equal(rank, FollowFiles.EpisodeAdded(show, episodes[1]));
        Assert.Equal(rank, FollowFiles.EpisodeAdded(show, episodes[2]));
    }

    [Fact]
    public void A_fresh_shows_rank_is_set_on_disk_on_tvshow_and_every_episode()
    {
        var dir = Path.Combine(Path.GetTempPath(), "portalito-redate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var episodes = new[]
            {
                new MirrorEpisode("S", "a", 1, 8, "w", Aired: new DateTime(2026, 11, 1)),
                new MirrorEpisode("S", "b", 1, 9, "x", Aired: new DateTime(2026, 11, 1)),
                new MirrorEpisode("S", "c", 2, 1, "y", Aired: new DateTime(2026, 11, 8)),
            };
            var show = new MirrorShow("1", "X", episodes, Added: new DateTime(2026, 11, 10));
            foreach (var (path, text) in FollowFiles.TextFiles(show, _signer.PlayUrl))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!);
                File.WriteAllText(Path.Combine(dir, path), text);
            }

            var rank = RecentPlanner.RankAdded(Today, 2);
            Assert.True(RecentFiles.Redate(dir, rank));
            Assert.False(RecentFiles.Redate(dir, rank)); // already so

            string Added(string file) => XElement.Load(Path.Combine(dir, file)).Element("dateadded")!.Value;
            Assert.Equal("2026-12-01 11:58:00", Added("tvshow.nfo"));
            Assert.Equal("2026-12-01 11:58:00", Added("Season 02/S02E01.nfo"));
            Assert.Equal("2026-12-01 11:58:00", Added("Season 01/S01E09.nfo"));
            Assert.Equal("2026-12-01 11:58:00", Added("Season 01/S01E08.nfo"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    // ---- category libraries ----

    [Fact]
    public void Category_libraries_parse_rows_with_optional_names()
    {
        var parsed = RecentLibraries.ParseCategories("Originales Netflix = Netflix; Disney+\n HBO = HBO Max; ;Prime Video=  ");

        Assert.Equal(
            new[] { new CategoryLibrary("Originales Netflix", "Netflix"), new CategoryLibrary("Disney+", "Disney+"), new CategoryLibrary("HBO", "HBO Max"), new CategoryLibrary("Prime Video", "Prime Video") },
            parsed);
        Assert.Empty(RecentLibraries.ParseCategories("  "));
    }

    [Fact]
    public void A_category_library_can_define_its_own_row()
    {
        var parsed = RecentLibraries.ParseCategories("Acción | discover-movies | genre=28,12 minvotes=50; Netflix");

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Acción", parsed[0].Name);
        Assert.Equal("discover-movies", parsed[0].Row!.Source);
        Assert.Equal("28,12", parsed[0].Row!.Params["genre"]); // commas belong to the row, not the list
        Assert.Null(parsed[1].Row);
        Assert.Empty(RecentLibraries.ParseCategories("Rota | no-such-source"));
    }

    [Fact]
    public void A_library_may_read_more_tmdb_pages_than_a_browsing_row()
    {
        var row = new Metadata.FeaturedRow("Acción", "discover-movies", new Dictionary<string, string> { ["pages"] = "10" });

        Assert.Equal(Metadata.TmdbLists.MaxPages, Metadata.TmdbLists.Endpoint(row)!.Value.Pages);
        Assert.Equal(10, Metadata.TmdbLists.Endpoint(row, Metadata.TmdbLists.MaxLibraryPages)!.Value.Pages);
    }

    [Fact]
    public void New_libraries_go_after_the_servers_own_in_their_order_and_a_users_own_order_stays()
    {
        Guid G(int n) => new(n, 0, 0, new byte[8]);
        var (movies, shows, live, novSeries, novPelis, netflix) = (G(1), G(2), G(3), G(10), G(11), G(12));
        var ours = new[] { novSeries, novPelis, netflix };

        // A fresh user: Jellyfin lists by name, ours mixed in; ours go last, in our order.
        Assert.Equal(new[] { movies, live, shows, novSeries, novPelis, netflix }, RecentLibraries.Order(new[] { movies, netflix, live, novPelis, novSeries, shows }, Array.Empty<Guid>(), ours));

        // A user who placed Netflix first keeps it there; only the new library is placed.
        var mine = new[] { netflix, movies, shows, live, novSeries };
        Assert.Equal(new[] { netflix, movies, shows, live, novSeries, novPelis }, RecentLibraries.Order(new[] { netflix, movies, shows, live, novSeries, novPelis }, mine, ours));

        Assert.Null(RecentLibraries.Order(mine, mine, new[] { netflix, novSeries }));
    }

    [Fact]
    public void Two_category_libraries_never_share_a_folder()
        => Assert.Single(RecentLibraries.ParseCategories("Disney+; Otra fila = Disney"));

    [Theory]
    [InlineData("Netflix", "netflix")]
    [InlineData("Apple TV", "apple-tv")]
    [InlineData("Disney+", "disney")]
    [InlineData("Películas de anime", "peliculas-de-anime")]
    [InlineData("+++", "categoria")]
    public void Category_folders_are_safe_slugs(string name, string slug)
        => Assert.Equal(slug, RecentLibraries.Slug(name));

    [Fact]
    public void A_category_is_a_visible_library_of_its_rows_kind()
    {
        var series = RecentLibraries.Category("HBO Max", series: true);
        var movies = RecentLibraries.Category("Cine", series: false);

        Assert.Equal(MediaBrowser.Model.Entities.CollectionTypeOptions.tvshows, series.Type);
        Assert.Equal(MediaBrowser.Model.Entities.CollectionTypeOptions.movies, movies.Type);
        Assert.False(series.Hidden);
        Assert.Equal("portalito-categoria-hbo-max.txt", series.MarkerFile);
        Assert.True(FollowPlaybackFilter.IsMirrored(new PluginConfiguration(), "/d", Path.Combine(RecentLibraries.CategoryRoot(new PluginConfiguration(), "/d", "HBO Max"), "Show [portalito-1]", "Season 01", "S01E01.strm")));
    }

    [Fact]
    public void A_category_show_is_dated_by_its_newest_aired_episode_not_a_future_one()
    {
        var show = new MirrorShow("1", "Los Soprano", new[]
        {
            new MirrorEpisode("S1", "E1", 1, 1, "Uno", Aired: new DateTime(1999, 1, 10)),
            new MirrorEpisode("S6", "E9", 6, 9, "Final", Aired: new DateTime(2026, 11, 20, 18, 0, 0)),
            new MirrorEpisode("S7", "E1", 7, 1, "Pronto", Aired: new DateTime(2026, 12, 15)),
            new MirrorEpisode("S7", "E2", 7, 2, "Sin fecha"),
        });

        Assert.Equal(new DateTime(2026, 11, 20), RecentPlanner.LatestAired(show, Today));
        Assert.Null(RecentPlanner.LatestAired(show with { Episodes = new[] { new MirrorEpisode("S", "E", 1, 1, "x") } }, Today));
    }

    [Theory]
    [InlineData(4, 60, true)]   // a row cut short by a portal hiccup
    [InlineData(40, 60, false)]
    [InlineData(1, 5, false)]   // a small library: nothing to compare against
    [InlineData(0, 0, false)]
    public void A_list_far_shorter_than_the_library_looks_partial(int fresh, int existing, bool partial)
        => Assert.Equal(partial, RecentPlanner.LooksPartial(fresh, existing));

    [Theory]
    [InlineData("JP", true)]
    [InlineData("JP,US", true)]         // a co-production with Japan
    [InlineData("", true)]              // TMDB didn't say: unknown isn't western
    [InlineData("US", false)]           // South Park
    [InlineData("FR", false)]           // Miraculous
    [InlineData("KR,US", false)]
    public void Anime_nuevo_keeps_shows_from_japan(string countries, bool kept)
        => Assert.Equal(kept, RecentPlanner.IsJapanese(countries.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    // ---- files ----

    [Fact]
    public void A_movie_folder_has_its_title_year_and_id()
    {
        Assert.Equal("Aquí (2026) [portalito-123]", RecentFiles.MovieFolder(Movie()));
        Assert.Equal("123", FollowFiles.ShowIdOfFolder(RecentFiles.MovieFolder(Movie())));
    }

    [Fact]
    public void A_movie_is_a_strm_that_plays_its_content_id_and_an_nfo()
    {
        var files = RecentFiles.TextFiles(Movie(), _signer.PlayUrl);

        Assert.Equal(new[] { "movie.nfo", "movie.strm" }, files.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(("123", string.Empty), FollowFiles.ParseStrm(files["movie.strm"]));
        Assert.True(_signer.VerifyPlay("123", string.Empty, new Uri(files["movie.strm"].Trim()).Query.Split("s=")[1]));
    }

    [Fact]
    public void The_nfo_dates_the_movie_by_its_release_so_recently_added_lists_new_releases_first()
    {
        var nfo = XElement.Parse(RecentFiles.MovieNfo(Movie(tmdb: 98765)));

        Assert.Equal("Aquí", nfo.Element("title")!.Value);
        Assert.Equal("2026-11-27 00:00:00", nfo.Element("dateadded")!.Value);
        Assert.Equal("2026-11-27", nfo.Element("premiered")!.Value);
        Assert.Equal("7.4", nfo.Element("rating")!.Value);
        Assert.Equal("104", nfo.Element("runtime")!.Value);
        Assert.Equal("123", nfo.Elements("uniqueid").Single(u => (string?)u.Attribute("type") == FollowFiles.ProviderKey).Value);
        Assert.Equal("98765", nfo.Elements("uniqueid").Single(u => (string?)u.Attribute("type") == "tmdb").Value);
        Assert.Equal(FollowFiles.HiddenTag, nfo.Element("tag")!.Value);
    }

    [Fact]
    public void The_nfo_leaves_out_what_the_movie_lacks()
    {
        var nfo = XElement.Parse(RecentFiles.MovieNfo(new RecentMovie("9", "X", new DateTime(2026, 1, 2))));

        Assert.Null(nfo.Element("plot"));
        Assert.Null(nfo.Element("rating"));
        Assert.Null(nfo.Element("year"));
        Assert.Single(nfo.Elements("uniqueid"));
    }

    [Fact]
    public void Images_use_jellyfins_local_names_and_a_backdrop_doubles_as_landscape()
    {
        var images = RecentFiles.Images(Movie() with { PosterUrl = "http://p", BackdropUrl = "http://b" }).ToList();

        Assert.Equal(new[] { ("poster", "http://p"), ("backdrop", "http://b"), ("landscape", "http://b") }, images);
    }

    [Fact]
    public void Tmdbs_poster_is_offered_after_the_portals_in_case_the_portals_link_is_dead()
    {
        var images = RecentFiles.Images(Movie() with { PosterUrl = "http://portal", PosterFallbackUrl = "http://tmdb" }).Where(i => i.Name == "poster");
        var same = RecentFiles.Images(Movie() with { PosterUrl = "http://tmdb", PosterFallbackUrl = "http://tmdb" }).Where(i => i.Name == "poster");

        Assert.Equal(new[] { "http://portal", "http://tmdb" }, images.Select(i => i.Url));
        Assert.Single(same);
    }

    [Fact]
    public async Task The_writer_keeps_the_first_poster_that_downloads()
    {
        var root = Path.Combine(Path.GetTempPath(), "portalito-recent-" + Guid.NewGuid().ToString("N"));
        try
        {
            var writer = new FollowWriter(root, (url, _) => Task.FromResult(url == "http://dead" ? null : new byte[] { 0xFF, 0xD8, 0xFF, 1 }));
            var movie = Movie() with { PosterUrl = "http://dead", PosterFallbackUrl = "http://tmdb" };

            await writer.WriteFolderAsync(RecentFiles.MovieFolder(movie), RecentFiles.TextFiles(movie, _signer.PlayUrl), RecentFiles.Images(movie), null, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(root, RecentFiles.MovieFolder(movie), "poster.jpg")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // ---- library ----

    [Fact]
    public void Novedades_libraries_are_visible_and_each_has_its_own_marker_and_folder()
    {
        var specs = new[] { RecentLibraries.Movies, RecentLibraries.Series, RecentLibraries.Anime };
        var config = new PluginConfiguration();

        Assert.All(specs, s => Assert.False(s.Hidden));
        Assert.True(FollowLibrary.Siguiendo.Hidden);

        // A shared marker would make one library's stale-library cleanup remove the others.
        Assert.Equal(4, specs.Select(s => s.MarkerFile).Append(FollowFiles.MarkerFile).Distinct().Count());
        Assert.Equal(3, new[] { RecentLibraries.MoviesRoot(config, "/d"), RecentLibraries.SeriesRoot(config, "/d"), RecentLibraries.AnimeRoot(config, "/d") }.Distinct().Count());
    }

    [Fact]
    public void Novedades_files_are_streamed_by_jellyfin_like_siguiendo_ones()
    {
        var data = Path.Combine(Path.GetTempPath(), "portalito-data");
        var config = new PluginConfiguration();
        var movie = Path.Combine(RecentLibraries.MoviesRoot(config, data), "Aquí (2026) [portalito-123]", "movie.strm");

        Assert.Equal(Path.Combine(data, "portalito", "novedades", "peliculas"), RecentLibraries.MoviesRoot(config, data));
        Assert.True(FollowPlaybackFilter.IsMirrored(config, data, movie));
        Assert.False(FollowPlaybackFilter.IsMirrored(config, data, Path.Combine(data, "elsewhere", "movie.strm")));
        Assert.True(string.IsNullOrEmpty(config.RecentMoviesCatalog));
    }
}
