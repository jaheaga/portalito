using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class ForYouTests
{
    private const string Data = "/data";
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ForYouUser Ana = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "Ana");
    private static readonly ForYouUser Beto = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Beto");

    private static ForYouSeed Seed(int? id, bool series = false, int daysAgo = 1, bool favorite = false, bool finished = false, string title = "t")
        => new(id, series, title, 2020, Now.AddDays(-daysAgo), favorite, finished);

    private static TmdbEntry Entry(string id, bool series = false, int? year = 2020) => new(id, series, "T" + id, null, null, year, null);

    private static PluginConfiguration Config(string disabled = "", bool tmdb = true)
        => new() { TmdbApiKey = tmdb ? "k" : string.Empty, DisabledLibraries = disabled };

    // ---- seeds and scoring ----

    [Fact]
    public void Weight_halves_every_ninety_days_and_rewards_favorites_and_finished_titles()
    {
        Assert.Equal(1.0, ForYou.Weight(Seed(1, daysAgo: 0), Now), 6);
        Assert.Equal(0.5, ForYou.Weight(Seed(1, daysAgo: 90), Now), 6);
        Assert.Equal(1.5, ForYou.Weight(Seed(1, daysAgo: 0, favorite: true), Now), 6);
        Assert.Equal(1.2, ForYou.Weight(Seed(1, daysAgo: 0, finished: true), Now), 6);
    }

    [Fact]
    public void Seeds_collapse_per_title_keep_the_latest_play_and_skip_titles_without_an_id()
    {
        var picked = ForYou.PickSeeds(new[] { Seed(7, true, daysAgo: 40), Seed(7, true, daysAgo: 2, favorite: false), Seed(7, true, daysAgo: 90, favorite: true), Seed(null), Seed(7, false, daysAgo: 1) }, Now);

        Assert.Equal(2, picked.Count);
        var show = Assert.Single(picked, s => s.IsSeries);
        Assert.Equal(Now.AddDays(-2), show.LastPlayed);
        Assert.True(show.Favorite);
    }

    [Fact]
    public void Seeds_are_capped_heaviest_first()
    {
        var picked = ForYou.PickSeeds(Enumerable.Range(1, ForYou.MaxSeeds + 15).Select(i => Seed(i, daysAgo: i)), Now);

        Assert.Equal(ForYou.MaxSeeds, picked.Count);
        Assert.Equal(1, picked[0].TmdbId);
    }

    [Fact]
    public void A_title_recommended_by_several_recent_seeds_ranks_first()
    {
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1), new[] { Entry("10"), Entry("20") }),
            (Seed(2), new[] { Entry("30"), Entry("20") }),
            (Seed(3), new[] { Entry("40"), Entry("20") }),
        };

        var ranked = ForYou.Rank(lists, new HashSet<string>(), Now);

        Assert.Equal("20", ranked[0].Id);
    }

    [Fact]
    public void Seen_and_unreleased_titles_are_left_out()
    {
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1), new[] { Entry("10"), Entry("20", year: Now.Year + 1), Entry("30") }),
        };

        var ranked = ForYou.Rank(lists, new HashSet<string> { ForYou.Key(false, "10") }, Now);

        Assert.Equal(new[] { "30" }, ranked.Select(e => e.Id));
    }

    [Fact]
    public void The_mix_follows_the_seeds_but_never_drops_below_a_quarter_of_either_kind()
    {
        // Only series watched: movies still take about a quarter of every prefix.
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1, series: true), Enumerable.Range(1, 12).Select(i => Entry("s" + i, series: true)).Concat(Enumerable.Range(1, 12).Select(i => Entry("m" + i))).ToList()),
        };

        var ranked = ForYou.Rank(lists, new HashSet<string>(), Now);
        var firstEight = ranked.Take(8).Count(e => !e.IsSeries);

        Assert.Equal(2, firstEight);
        Assert.Equal(24, ranked.Count);
    }

    [Fact]
    public void Interleave_fills_with_the_other_kind_when_one_runs_out()
    {
        var result = ForYou.Interleave(new[] { Entry("s1", true), Entry("m1"), Entry("m2"), Entry("m3") }, 0.5);

        Assert.Equal(new[] { "s1", "m1", "m2", "m3" }, result.Select(e => e.Id));
    }

    [Fact]
    public void Trending_tops_up_after_the_recommendations_without_repeats_or_seen_titles()
    {
        var result = ForYou.WithFallback(
            new[] { Entry("1"), Entry("2", true) },
            new[] { Entry("2", true), Entry("3"), Entry("4") },
            new HashSet<string> { ForYou.Key(false, "3") });

        Assert.Equal(new[] { "1", "2", "4" }, result.Select(e => e.Id));
    }

    // ---- imported history ----

    [Fact]
    public void Imported_history_reads_jellyfin_dates_and_skips_entries_without_title_or_id()
    {
        var seeds = ForYou.ParseImported("""
            [
              {"tmdbId": 1396, "isSeries": true, "title": "Breaking Bad", "year": 2008, "lastPlayed": "2026-11-30 21:15:00.1234567", "favorite": true, "finished": true},
              {"tmdbId": null, "isSeries": false, "title": "Sin id", "year": 2026, "lastPlayed": null},
              {"tmdbId": null, "title": ""},
              {"plays": 3, "tmdbId": "603", "title": "The Matrix"}
            ]
            """);

        Assert.Equal(3, seeds.Count);
        Assert.Equal(new DateTime(2026, 11, 30, 21, 15, 0, DateTimeKind.Utc), seeds[0].LastPlayed!.Value.AddTicks(-1234567));
        Assert.True(seeds[0].IsSeries && seeds[0].Favorite && seeds[0].Finished);
        Assert.Null(seeds[1].TmdbId);
        Assert.Equal(603, seeds[2].TmdbId);
    }

    [Fact]
    public void Imported_history_round_trips()
    {
        var seeds = new[] { Seed(1396, true, favorite: true, title: "Breaking Bad") };

        var back = ForYou.ParseImported(ForYou.SerializeImported(seeds));

        Assert.Equal(seeds[0], back[0]);
    }

    // ---- planning ----

    [Fact]
    public void Every_user_gets_a_para_ti_library_first_each_in_its_own_folder()
    {
        var plan = RecentLibraries.Plan(Config(), Data, new[] { Ana, Beto });

        Assert.Equal(new[] { "Para ti · Ana", "Para ti · Beto" }, plan.Take(2).Select(p => p.Name));
        Assert.All(plan.Take(2), p =>
        {
            Assert.Equal(LibraryGroup.ForYou, p.Group);
            Assert.True(p.Active);
            Assert.Null(p.Spec!.Type);
            Assert.Equal(p.ForUser, p.Spec.OnlyFor);
        });
        Assert.NotEqual(plan[0].Root, plan[1].Root);
        Assert.NotEqual(plan[0].Marker, plan[1].Marker);
        Assert.True(RecentLibraries.IsMarker(plan[0].Marker!));
    }

    [Fact]
    public void Para_ti_turns_off_per_user_or_as_a_group()
    {
        var one = RecentLibraries.Plan(Config(RecentLibraries.ForYouKey(Ana.Id)), Data, new[] { Ana, Beto });
        Assert.False(one.Single(p => p.ForUser == Ana.Id).Enabled);
        Assert.True(one.Single(p => p.ForUser == Beto.Id).Enabled);

        var all = RecentLibraries.Plan(Config(RecentLibraries.ForYouGroupKey), Data, new[] { Ana, Beto });
        Assert.All(all.Where(p => p.Group == LibraryGroup.ForYou), p => Assert.False(p.Enabled));
    }

    [Fact]
    public void Without_a_tmdb_key_para_ti_waits_but_is_never_removed()
    {
        var full = RecentLibraries.Plan(Config(), Data, new[] { Ana });
        var existing = full.Where(p => p.Group == LibraryGroup.ForYou).Select(p => new ExistingLibrary(p.Name, p.Root!, p.Marker!)).ToList();

        var plan = RecentLibraries.Plan(Config(tmdb: false), Data, new[] { Ana });

        Assert.False(plan[0].Active);
        Assert.Empty(RecentLibraries.Stale(existing, plan));
    }

    [Fact]
    public void A_user_who_is_gone_has_their_para_ti_removed()
    {
        var existing = RecentLibraries.Plan(Config(), Data, new[] { Ana, Beto })
            .Where(p => p.Group == LibraryGroup.ForYou)
            .Select(p => new ExistingLibrary(p.Name, p.Root!, p.Marker!))
            .ToList();

        var stale = RecentLibraries.Stale(existing, RecentLibraries.Plan(Config(), Data, new[] { Ana }));

        Assert.Equal(new[] { "Para ti · Beto" }, stale.Select(s => s.Name));
    }

    [Fact]
    public void Para_ti_is_put_first_even_where_the_user_moved_it()
    {
        Guid movies = Guid.NewGuid(), novedades = Guid.NewGuid(), paraTi = Guid.NewGuid(), hidden = Guid.NewGuid();
        var ours = new[] { paraTi, novedades };

        // New: before everything, the server's own libraries included.
        Assert.Equal(new[] { paraTi, movies, novedades }, RecentLibraries.Order(new[] { movies, novedades, paraTi }, new[] { movies, novedades }, ours, new[] { paraTi }));

        // Moved down by the user: back to the front; a library they ordered but can't see keeps its place.
        Assert.Equal(new[] { paraTi, movies, novedades, hidden }, RecentLibraries.Order(new[] { movies, novedades, paraTi }, new[] { movies, novedades, paraTi, hidden }, ours, new[] { paraTi }));

        // Already first: nothing to do.
        Assert.Null(RecentLibraries.Order(new[] { paraTi, movies, novedades }, new[] { paraTi, movies, novedades }, ours, new[] { paraTi }));
    }

    [Fact]
    public void A_finished_title_refreshes_para_ti_at_most_every_half_hour_never_for_live_tv()
    {
        Assert.True(RecentTrigger.ShouldRefreshForYou(true, false, DateTime.MinValue, Now));
        Assert.False(RecentTrigger.ShouldRefreshForYou(false, false, DateTime.MinValue, Now));
        Assert.False(RecentTrigger.ShouldRefreshForYou(true, true, DateTime.MinValue, Now));
        Assert.False(RecentTrigger.ShouldRefreshForYou(true, false, Now.AddMinutes(-10), Now));
        Assert.True(RecentTrigger.ShouldRefreshForYou(true, false, Now.AddMinutes(-31), Now));
    }

    [Fact]
    public void Para_ti_titles_carry_their_owners_tag_so_others_can_block_them()
    {
        var tag = Following.FollowLibrary.OwnerTag(Ana.Id);
        Assert.Equal("portalito-parati-11111111111111111111111111111111", tag);

        var movie = RecentFiles.MovieNfo(new RecentMovie("M1", "Película", new DateTime(2020, 1, 1), OwnerTag: tag));
        Assert.Contains("<tag>" + tag + "</tag>", movie, StringComparison.Ordinal);
        Assert.DoesNotContain("portalito-parati-", RecentFiles.MovieNfo(new RecentMovie("M1", "Película", new DateTime(2020, 1, 1))), StringComparison.Ordinal);

        var show = Following.FollowFiles.ShowNfo(new Following.MirrorShow("S1", "Serie", Array.Empty<Following.MirrorEpisode>(), OwnerTag: tag));
        Assert.Contains("<tag>" + tag + "</tag>", show, StringComparison.Ordinal);
    }
}
