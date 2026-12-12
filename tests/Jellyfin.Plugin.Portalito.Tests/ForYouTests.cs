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

    // ---- engagement ----

    private static ForYouSeed Show(int id, int? episodes, int daysAgo = 1, bool favorite = false, bool abandoned = false)
        => new(id, true, "s" + id, 2020, Now.AddDays(-daysAgo), favorite, episodes > 0, EpisodesPlayed: episodes, Abandoned: abandoned);

    [Fact]
    public void A_series_counts_by_the_episodes_played_from_half_to_full()
    {
        Assert.Equal(0.5, ForYou.Weight(Show(1, 0, daysAgo: 0), Now), 6);
        Assert.Equal(0.85, ForYou.Weight(Show(1, 3, daysAgo: 0), Now), 6);
        Assert.Equal(1.2, ForYou.Weight(Show(1, 6, daysAgo: 0), Now), 6);
        Assert.Equal(1.2, ForYou.Weight(Show(1, 40, daysAgo: 0), Now), 6);

        // Imported history has no episode count: its finished flag still counts.
        Assert.Equal(1.2, ForYou.Weight(Show(1, null, daysAgo: 0) with { Finished = true }, Now), 6);
    }

    [Fact]
    public void A_dropped_title_weighs_against_unless_it_is_a_favorite()
    {
        Assert.Equal(-0.5, ForYou.Weight(Seed(1, daysAgo: 0) with { Abandoned = true }, Now), 6);
        Assert.Equal(-0.25, ForYou.Weight(Seed(1, daysAgo: 90) with { Abandoned = true }, Now), 6);
        Assert.Equal(1.5, ForYou.Weight(Seed(1, daysAgo: 0, favorite: true) with { Abandoned = true }, Now), 6);
    }

    [Fact]
    public void The_legacy_scoring_is_the_one_before_engagement()
    {
        Assert.Equal(1.2, ForYou.Weight(Show(1, 1, daysAgo: 0), Now, ForYouModel.Legacy), 6);
        Assert.Equal(1.0, ForYou.Weight(Seed(1, daysAgo: 0) with { Abandoned = true }, Now, ForYouModel.Legacy), 6);
    }

    [Theory]
    [InlineData(false, 10, 100, 20, false, true)] // stopped at 10%, left 20 days ago
    [InlineData(false, 0, 100, 20, false, true)] // no resume point: stopped in the first minutes
    [InlineData(false, 10, 100, 5, false, false)] // too recent: may come back to it
    [InlineData(false, 50, 100, 20, false, false)] // halfway: not dropped
    [InlineData(true, 0, 100, 20, false, false)] // finished
    [InlineData(false, 10, 100, 20, true, false)] // a favorite
    [InlineData(false, 10, 0, 20, false, false)] // unknown length with a resume point: can't tell
    public void A_movie_is_dropped_when_stopped_early_and_left(bool played, long position, long runtime, int daysAgo, bool favorite, bool expected)
        => Assert.Equal(expected, ForYou.IsAbandonedMovie(played, position, runtime == 0 ? null : runtime, Now.AddDays(-daysAgo), favorite, Now));

    [Theory]
    [InlineData(1, 10, 20, false, true)]
    [InlineData(0, 8, 20, false, true)] // started the first episode and left it
    [InlineData(2, 3, 20, false, false)] // only one more out: waiting, not dropped
    [InlineData(3, 10, 20, false, false)] // three watched: engaged
    [InlineData(1, 10, 5, false, false)] // too recent
    [InlineData(1, 10, 20, true, false)] // a favorite
    public void A_series_is_dropped_after_a_couple_of_episodes_with_more_waiting(int played, int available, int daysAgo, bool favorite, bool expected)
        => Assert.Equal(expected, ForYou.IsAbandonedSeries(played, available, Now.AddDays(-daysAgo), favorite, Now));

    [Fact]
    public void Merged_copies_count_the_most_episodes_and_are_dropped_only_if_every_copy_is()
    {
        var picked = ForYou.PickSeeds(new[] { Show(7, 1, abandoned: true), Show(7, 4, abandoned: false), Seed(8) with { Abandoned = true } }, Now);

        var show = Assert.Single(picked, s => s.IsSeries);
        Assert.Equal(4, show.EpisodesPlayed);
        Assert.False(show.Abandoned);
        Assert.True(Assert.Single(picked, s => !s.IsSeries).Abandoned);
    }

    [Fact]
    public void Merge_keeps_every_title_where_pick_seeds_caps()
    {
        var seeds = Enumerable.Range(1, ForYou.MaxSeeds + 15).Select(i => Seed(i, daysAgo: i)).Append(Seed(1, daysAgo: 400)).ToList();

        Assert.Equal(ForYou.MaxSeeds + 15, ForYou.Merge(seeds).Count);
        Assert.Equal(ForYou.MaxSeeds, ForYou.PickSeeds(seeds, Now).Count);
    }

    [Fact]
    public void Dropped_titles_do_not_count_towards_enough_history()
    {
        var two = new[] { Seed(1), Seed(2), Seed(3) with { Abandoned = true } };

        Assert.False(ForYou.Enough(two, Now));
        Assert.True(ForYou.Enough(two.Append(Seed(4)), Now));
    }

    [Fact]
    public void What_a_dropped_title_recommends_sinks_and_what_only_it_recommends_is_left_out()
    {
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1, daysAgo: 0), new[] { Entry("10"), Entry("20") }),
            (Seed(2, daysAgo: 0) with { Abandoned = true }, new[] { Entry("10"), Entry("30") }),
        };

        var ranked = ForYou.Rank(lists, new HashSet<string>(), Now);

        // "10": 1 - 0.5 = 0.5, "20": 0.5 -- a tie broken by id; "30" is only negative.
        Assert.Equal(new[] { "10", "20" }, ranked.Select(e => e.Id));
        Assert.Equal(new[] { "10", "20", "30" }, ForYou.Rank(lists, new HashSet<string>(), Now, model: ForYouModel.Legacy).Select(e => e.Id));
    }

    // ---- one seed doesn't fill the row ----

    [Fact]
    public void A_seed_brings_at_most_three_titles_before_the_others_have_had_their_turn()
    {
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1, daysAgo: 0, finished: true), Enumerable.Range(1, 6).Select(i => Entry("a" + i)).ToList()),
            (Seed(2, daysAgo: 180), new[] { Entry("b1"), Entry("b2") }),
        };

        var current = ForYou.Rank(lists, new HashSet<string>(), Now).Select(e => e.Id);
        var legacy = ForYou.Rank(lists, new HashSet<string>(), Now, model: ForYouModel.Legacy).Select(e => e.Id);

        Assert.Equal(new[] { "a1", "a2", "a3", "b1", "b2", "a4", "a5", "a6" }, current);
        Assert.Equal(new[] { "a1", "a2", "a3", "a4", "b1", "a5", "a6", "b2" }, legacy);
    }

    [Fact]
    public void A_title_belongs_to_the_seed_that_gave_it_most_of_its_score()
    {
        // "x" is A's fourth but B's first: B brought it, so A's cap doesn't push it back.
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1, daysAgo: 0), new[] { Entry("a1"), Entry("a2"), Entry("a3"), Entry("x"), Entry("a4") }),
            (Seed(2, daysAgo: 0), new[] { Entry("x") }),
        };

        var ranked = ForYou.Rank(lists, new HashSet<string>(), Now).Select(e => e.Id).ToList();

        Assert.Equal("x", ranked[0]);
        Assert.Equal("a4", ranked[^1]);
    }

    // ---- shown titles fade ----

    [Fact]
    public void A_title_skipped_for_a_week_falls_behind_a_fresh_one()
    {
        var lists = new List<(ForYouSeed, IReadOnlyList<TmdbEntry>)>
        {
            (Seed(1, daysAgo: 0), new[] { Entry("10"), Entry("20") }),
        };
        var shown = new Dictionary<string, ForYouShown> { [ForYou.Key(false, "10")] = new(7, Now, Now) };

        Assert.Equal(new[] { "20", "10" }, ForYou.Rank(lists, new HashSet<string>(), Now, shown).Select(e => e.Id));
        Assert.Equal(new[] { "10", "20" }, ForYou.Rank(lists, new HashSet<string>(), Now, shown, ForYouModel.Legacy).Select(e => e.Id));
        Assert.Equal(Math.Pow(0.9, 7), ForYou.ShownPenalty(shown[ForYou.Key(false, "10")]), 6);
    }

    [Fact]
    public void Shown_days_count_once_a_day_and_only_when_the_user_was_around()
    {
        var day0 = new DateTime(2026, 12, 1, 4, 0, 0, DateTimeKind.Utc);
        var shown = ForYou.UpdateShown(new Dictionary<string, ForYouShown>(), new[] { "movie:1" }, null, day0);
        Assert.Equal(0, shown["movie:1"].Days);

        // Same day, later: no extra day.
        shown = ForYou.UpdateShown(shown, new[] { "movie:1" }, day0.AddHours(10), day0.AddHours(11));
        Assert.Equal(0, shown["movie:1"].Days);

        // Next night, after the user was on in the evening: a day.
        shown = ForYou.UpdateShown(shown, new[] { "movie:1" }, day0.AddHours(18), day0.AddDays(1));
        Assert.Equal(1, shown["movie:1"].Days);

        // A night after a day away: no day.
        shown = ForYou.UpdateShown(shown, new[] { "movie:1" }, day0.AddHours(18), day0.AddDays(2));
        Assert.Equal(1, shown["movie:1"].Days);
        Assert.Equal(day0.AddDays(2), shown["movie:1"].Last);
    }

    [Fact]
    public void A_title_back_after_a_gap_keeps_its_days_without_gaining_one_for_the_gap()
    {
        var day0 = new DateTime(2026, 12, 1, 4, 0, 0, DateTimeKind.Utc);
        var known = new Dictionary<string, ForYouShown> { ["movie:1"] = new(2, day0, day0) };

        // Out of the row for nine days, then back while the user is active: no day for the gap, counting restarts.
        var back = ForYou.UpdateShown(known, new[] { "movie:1" }, day0.AddDays(9).AddHours(-2), day0.AddDays(10));
        Assert.Equal(new ForYouShown(2, day0.AddDays(10), day0.AddDays(10)), back["movie:1"]);

        // A missed night is still "there since the run before".
        var missed = ForYou.UpdateShown(known, new[] { "movie:1" }, day0.AddHours(20), day0.AddDays(2));
        Assert.Equal(3, missed["movie:1"].Days);
    }

    [Fact]
    public void Trending_titles_skipped_for_a_week_give_way_too()
    {
        var shown = new Dictionary<string, ForYouShown> { [ForYou.Key(false, "1")] = new(7, Now, Now) };

        var result = ForYou.WithFallback(Array.Empty<TmdbEntry>(), new[] { Entry("1"), Entry("2"), Entry("3") }, new HashSet<string>(), shown);

        // "1": 0.9^7 = 0.48 < "2": 0.5, > "3": 0.33.
        Assert.Equal(new[] { "2", "1", "3" }, result.Select(e => e.Id));
    }

    [Fact]
    public void A_title_out_of_the_row_for_a_month_is_forgotten()
    {
        var known = new Dictionary<string, ForYouShown>
        {
            ["movie:1"] = new(9, Now.AddDays(-31), Now.AddDays(-31)),
            ["movie:2"] = new(9, Now.AddDays(-10), Now.AddDays(-10)),
        };

        var shown = ForYou.UpdateShown(known, Array.Empty<string>(), Now, Now);

        Assert.Equal(new[] { "movie:2" }, shown.Keys);
    }

    [Fact]
    public void Shown_records_round_trip_and_unreadable_ones_read_empty()
    {
        var shown = new Dictionary<string, ForYouShown> { ["tv:1396"] = new(3, Now, Now.AddHours(1)) };

        Assert.Equal(shown["tv:1396"], ForYou.ParseShown(ForYou.SerializeShown(shown))["tv:1396"]);
        Assert.Empty(ForYou.ParseShown("{not json"));
        Assert.Empty(ForYou.ParseShown(null));
    }

    // ---- offline check ----

    [Fact]
    public void The_check_hides_the_latest_watched_titles_never_dropped_or_unstarted_ones()
    {
        var seeds = Enumerable.Range(1, 8).Select(i => Seed(i, daysAgo: i, finished: true))
            .Append(Seed(20, daysAgo: 0) with { Abandoned = true, Finished = false })
            .Append(Seed(21, daysAgo: 0, favorite: true))
            .ToList();

        var (kept, hidden) = ForYou.HoldOut(seeds);

        Assert.Equal(new int?[] { 1, 2, 3, 4, 5 }, hidden.Select(s => s.TmdbId));
        Assert.Equal(seeds.Count - 5, kept.Count);
        Assert.Equal(2, ForYou.Hits(new[] { Entry("2"), Entry("9"), Entry("4") }, hidden));
        Assert.Equal(1, ForYou.Hits(new[] { Entry("2"), Entry("9"), Entry("4") }, hidden, top: 2));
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

    private static TmdbEntry E(string id, bool series = true) => new(id, series, "T" + id, null, null, 2020, null);

    [Fact]
    public void A_recommendation_in_the_library_since_less_than_a_day_is_looked_for_first()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var held = new[]
        {
            new ForYouHeld(E("9"), now.AddHours(-3)), new ForYouHeld(E("8"), now.AddHours(-30)), new ForYouHeld(E("7"), now.AddHours(-1)),
            new ForYouHeld(E("6"), now.AddHours(-2), Recommended: false),
        };

        var candidates = ForYou.WithHeld([E("1"), E("9"), E("2")], held, new HashSet<string> { ForYou.Key(true, "7") }, now);

        // 9 is held; 8 has had its day, 7 was watched since and 6 was only the trending fill: none is forced in.
        Assert.Equal(["9", "1", "2"], candidates.Select(e => e.Id));
    }

    [Fact]
    public void A_library_whose_titles_all_came_in_together_is_not_frozen()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var held = Enumerable.Range(100, ForYou.Cap).Select(i => new ForYouHeld(E(i.ToString()), now.AddMinutes(-i))).ToList();

        var candidates = ForYou.WithHeld([E("1"), E("2")], held, new HashSet<string>(), now);

        Assert.Equal(ForYou.HeldAtMost + 2, candidates.Count);
        Assert.Equal("100", candidates[0].Id);
    }

    [Fact]
    public void What_the_portal_had_goes_back_in_rank_order_and_keeps_when_it_came_in()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var ranked = new[] { E("1"), E("2"), E("3") };

        Assert.Equal(["1", "3", "9"], new[] { E("9"), E("3"), E("1") }.OrderBy(e => ForYou.Place(ranked, e)).Select(e => e.Id));

        var held = ForYou.UpdateHeld([new ForYouHeld(E("3"), now.AddHours(-5))], [E("1"), E("3"), E("5")], new HashSet<string> { ForYou.Key(true, "1") }, now);
        Assert.Equal(now, held.Single(h => h.Entry.Id == "1").Since);
        Assert.Equal(now.AddHours(-5), held.Single(h => h.Entry.Id == "3").Since);
        Assert.True(held.Single(h => h.Entry.Id == "3").Recommended);
        Assert.False(held.Single(h => h.Entry.Id == "5").Recommended);
        Assert.Equal(3, ForYou.ParseHeld(System.Text.Json.JsonSerializer.Serialize(held)).Count);
        Assert.Empty(ForYou.ParseHeld("{ not json"));
    }
}
