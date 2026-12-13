using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class PersonalRowsTests
{
    private const string Data = "/data";

    private const string TimeTravel =
        "ana: Viajes en el tiempo | discover-movies | keyword=4379,10854 nogenre=10751 minvotes=50; discover-tv | keyword=4379,10854 nogenre=10762 minvotes=20";

    private static readonly ForYouUser Ana = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "Ana");
    private static readonly ForYouUser Beto = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Beto");

    private static PluginConfiguration Config(string personal, string disabled = "")
        => new() { TmdbApiKey = "k", PersonalLibraries = personal, DisabledLibraries = disabled };

    // ---- the setting ----

    [Fact]
    public void A_personal_library_reads_its_user_name_and_every_row()
    {
        var library = Assert.Single(RecentLibraries.ParsePersonal(TimeTravel));

        Assert.Equal("ana", library.User);
        Assert.Equal("Viajes en el tiempo", library.Name);
        Assert.Collection(
            library.Rows,
            r =>
            {
                Assert.Equal("discover-movies", r.Source);
                Assert.Equal("4379,10854", r.Params["keyword"]);
                Assert.Equal("10751", r.Params["nogenre"]);
            },
            r =>
            {
                Assert.Equal("discover-tv", r.Source);
                Assert.Equal("10762", r.Params["nogenre"]);
                Assert.Equal("Viajes en el tiempo", r.Label);
            });
    }

    [Theory]
    [InlineData("Viajes | discover-movies | keyword=4379")] // no user
    [InlineData(": Viajes | discover-movies | keyword=4379")] // blank user
    [InlineData("ana: Viajes")] // no row
    [InlineData("ana: Viajes | no-such-source")] // unknown source
    public void Lines_that_dont_read_are_skipped(string line)
        => Assert.Empty(RecentLibraries.ParsePersonal(line));

    [Fact]
    public void The_same_library_twice_for_one_user_is_read_once()
    {
        var parsed = RecentLibraries.ParsePersonal(
            "ana: Viajes | discover-movies | keyword=1\nANA: viajes | discover-tv | keyword=2\nbeto: Viajes | discover-tv | keyword=3");

        Assert.Equal(new[] { "ana", "beto" }, parsed.Select(p => p.User));
        Assert.Equal("1", parsed[0].Rows[0].Params["keyword"]);
    }

    // ---- the plan ----

    [Fact]
    public void A_personal_library_comes_right_after_top_10_mixed_and_only_for_its_owner()
    {
        var plan = RecentLibraries.Plan(Config(TimeTravel), Data, new[] { Ana, Beto });

        var index = plan.ToList().FindIndex(p => p.Group == LibraryGroup.Personal);
        Assert.Equal(LibraryGroup.Top, plan[index - 1].Group);
        var library = plan[index];
        Assert.True(library.Active);
        Assert.Equal(Ana.Id, library.Owner);
        Assert.Null(library.ForUser);
        Assert.Equal(2, library.Rows!.Count);
        Assert.Equal(RecentLibraries.PersonalKey(Ana.Id, "Viajes en el tiempo"), library.Key);
        Assert.Null(library.Spec!.Type);
        Assert.Equal(Ana.Id, library.Spec.OnlyFor);
        Assert.True(RecentLibraries.IsMarker(library.Spec.MarkerFile));
        Assert.StartsWith(Path.Combine(RecentLibraries.Root(Config(TimeTravel), Data), "personal"), library.Root, StringComparison.Ordinal);
    }

    [Fact]
    public void A_personal_library_for_someone_unknown_is_not_built_and_none_are_planned_without_the_users()
    {
        var unknown = Assert.Single(RecentLibraries.Plan(Config(TimeTravel), Data, new[] { Beto }), p => p.Group == LibraryGroup.Personal);
        Assert.False(unknown.Active);
        Assert.False(unknown.Wanted);

        Assert.DoesNotContain(RecentLibraries.Plan(Config(TimeTravel), Data), p => p.Group == LibraryGroup.Personal);
    }

    [Fact]
    public void A_personal_library_can_be_switched_off_by_its_key()
    {
        var key = RecentLibraries.PersonalKey(Ana.Id, "Viajes en el tiempo");

        Assert.False(Assert.Single(RecentLibraries.Plan(Config(TimeTravel, key), Data, new[] { Ana }), p => p.Group == LibraryGroup.Personal).Enabled);
    }

    [Theory]
    [InlineData("ana: Terror | discover-movies | genre=27\nbeto: Otra | discover-tv | keyword=1")] // a built-in's name
    [InlineData("ana: Western | discover-movies | genre=37\nbeto: Otra | discover-tv | keyword=1")] // a custom one's
    [InlineData("beto: Western2 | discover-tv | keyword=1\nana: western2 | discover-movies | genre=37")] // another person's
    public void A_personal_library_named_like_another_library_is_left_out_and_the_other_one_kept(string personal)
    {
        var config = Config(personal);
        config.CategoryLibraries = "Western | discover-movies | genre=37";
        var plan = RecentLibraries.Plan(config, Data, new[] { Ana, Beto });

        var clash = Assert.Single(plan, p => p.Group == LibraryGroup.Personal && p.Name.Contains(personal.Contains("Terror") ? "Terror" : personal.Contains("Western2") ? "western2" : "Western", StringComparison.Ordinal) && !p.Active);
        Assert.False(clash.Wanted);
        Assert.True(plan.Single(p => p.Group == LibraryGroup.Custom).Active);
        Assert.True(plan.Single(p => p.Key == "genre-horror").Active);
        Assert.Equal(1, plan.Count(p => p.Group == LibraryGroup.Personal && p.Active));
    }

    [Fact]
    public void A_mixed_trending_row_cant_be_a_personal_row()
    {
        var library = Assert.Single(RecentLibraries.Plan(Config("ana: Mezcla | trending"), Data, new[] { Ana }), p => p.Group == LibraryGroup.Personal);

        Assert.False(library.Active);
        Assert.NotNull(library.Problem);
    }

    [Theory]
    [InlineData(200, 200, 120, 60, 60)]
    [InlineData(200, 10, 120, 110, 10)]
    [InlineData(5, 200, 120, 5, 115)]
    [InlineData(3, 4, 120, 3, 4)]
    public void A_personal_library_keeps_half_of_each_kind_and_gives_what_one_lacks_to_the_other(int movies, int shows, int cap, int keptMovies, int keptShows)
        => Assert.Equal((keptMovies, keptShows), RecentLibraries.Share(movies, shows, cap));

    // ---- the row order ----

    [Fact]
    public void Usage_counts_a_rows_titles_among_what_was_watched_recent_ones_more()
    {
        var row = new HashSet<string> { "m:1", "s:2" };

        Assert.Equal(1.0, RowOrder.Usage(row, new[] { "m:1", "m:9" }));
        Assert.Equal(0.5, RowOrder.Usage(row, Enumerable.Repeat("m:9", (int)RowOrder.UsageHalfLife).Append("s:2").ToList()), 6);
        Assert.Equal(0, RowOrder.Usage(row, new[] { "s:1", "m:2" })); // same ids, other kinds
    }

    [Fact]
    public void Someone_who_watched_nothing_gets_no_scores()
        => Assert.Null(RowOrder.Scores(new Dictionary<Guid, (double, double)> { [Guid.NewGuid()] = (0, 0), [Guid.NewGuid()] = (0, 0) }, Array.Empty<Guid>()));

    [Fact]
    public void Scores_weigh_genres_and_use_alike_and_give_new_rows_a_head_start()
    {
        Guid netflix = Guid.NewGuid(), terror = Guid.NewGuid(), nuevas = Guid.NewGuid();
        var scores = RowOrder.Scores(
            new Dictionary<Guid, (double, double)> { [netflix] = (2, 10), [terror] = (8, 0), [nuevas] = (0, 0) },
            new[] { nuevas })!;

        Assert.Equal(0.5 * 0.25 + 0.5, scores[netflix], 6);
        Assert.Equal(0.5, scores[terror], 6);
        Assert.Equal(RowOrder.NewBonus, scores[nuevas], 6);
    }

    [Fact]
    public void A_platform_row_watched_a_lot_climbs_above_the_genre_rows()
    {
        Guid nuevas = Guid.NewGuid(), netflix = Guid.NewGuid(), hbo = Guid.NewGuid(), accion = Guid.NewGuid(), terror = Guid.NewGuid();
        var ours = new[] { nuevas, netflix, hbo, accion, terror };
        var scores = new Dictionary<Guid, double> { [nuevas] = 0.2, [netflix] = 0.1, [hbo] = 0.9, [accion] = 0.3, [terror] = 0.6 };

        Assert.Equal(new[] { hbo, terror, accion, nuevas, netflix }, RecentLibraries.Personal(ours, scores));
    }

    [Fact]
    public void Rows_with_close_scores_keep_yesterdays_places()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var scores = new Dictionary<Guid, double> { [a] = 0.50, [b] = 0.52, [c] = 0.80 };

        // b beats a by 4 %: not enough to pass it. c beats both clearly.
        Assert.Equal(new[] { c, a, b }, RowOrder.Steady(new[] { a, b, c }, scores));
        Assert.Equal(new[] { c, b, a }, RowOrder.Steady(new[] { b, a, c }, scores));

        // A clearly better row climbs past a close one to the row it clearly beats.
        Guid low = Guid.NewGuid(), mid = Guid.NewGuid(), high = Guid.NewGuid();
        Assert.Equal(new[] { high, low, mid }, RowOrder.Steady(new[] { low, mid, high }, new Dictionary<Guid, double> { [low] = 0.80, [mid] = 0.85, [high] = 0.92 }));

        // The person's current order is where it starts from.
        Assert.Equal(new[] { c, b, a }, RecentLibraries.Personal(new[] { a, b, c }, scores, previous: new[] { b, a, c }));
    }

    [Fact]
    public void Each_day_keeps_most_of_yesterdays_score_and_runs_on_one_day_share_one_base()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var yesterday = new Dictionary<Guid, double> { [a] = 1.0 };
        var smoothed = RowOrder.Smooth(yesterday, new Dictionary<Guid, double> { [a] = 0.0, [b] = 0.4 });

        Assert.Equal(RowOrder.Keep, smoothed[a], 6);
        Assert.Equal(0.4, smoothed[b], 6); // new since yesterday: taken as it is

        var today = new DateTime(2026, 12, 14, 4, 0, 0);
        var saved = new RowOrder.Saved(today.Date, yesterday, new Dictionary<Guid, double> { [a] = 0.7 });
        Assert.Same(yesterday, RowOrder.Base(saved, today.AddHours(10)));
        Assert.Same(saved.Scores, RowOrder.Base(saved, today.AddDays(1)));
        Assert.Null(RowOrder.Base(null, today));
    }

    [Fact]
    public void Saved_scores_survive_their_file_and_a_bad_file_reads_as_none()
    {
        var id = Guid.NewGuid();
        var saved = new RowOrder.Saved(new DateTime(2026, 12, 14), null, new Dictionary<Guid, double> { [id] = 0.25 });

        var back = RowOrder.Read(RowOrder.Write(saved))!;
        Assert.Equal(saved.Day, back.Day);
        Assert.Equal(0.25, back.Scores[id]);
        Assert.Null(RowOrder.Read("{not json"));
        Assert.Null(RowOrder.Read(string.Empty));
    }
}
