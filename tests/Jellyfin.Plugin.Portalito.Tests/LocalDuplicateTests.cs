using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Metadata;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Controllers;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LocalDuplicateTests
{
    private static SearchDedupFilter.Entry Entry(string name, bool inLibrary, bool local, params string[] keys)
        => new(new BaseItemDto { Id = Guid.NewGuid(), Name = name }, keys) { InLibrary = inLibrary, Local = local };

    private static SearchDedupFilter.Entry WithProgress(SearchDedupFilter.Entry entry)
    {
        entry.Item.UserData = new UserItemDataDto { Key = "k", PlaybackPositionTicks = 10 };
        return entry;
    }

    [Fact]
    public void A_local_title_is_told_by_its_tmdb_id_and_by_each_name_with_each_year()
    {
        var keys = LocalTitles.KeysFor(true, "69478", new[] { "The Handmaid's Tale", null, "El cuento de la criada", "The Handmaid's Tale" }, new int?[] { 2017, null, 2017 });

        Assert.Equal(new[] { "tmdb:s:69478", "nm:Series|the handmaid s tale|2017", "nm:Series|el cuento de la criada|2017" }, keys);
    }

    [Fact]
    public void A_local_title_whose_years_differ_is_named_with_both()
    {
        var keys = LocalTitles.KeysFor(false, null, new[] { "Oldboy" }, new int?[] { 2003, 2005 });

        Assert.Equal(new[] { "nm:Movie|oldboy|2003", "nm:Movie|oldboy|2005" }, keys);
    }

    [Fact]
    public void A_local_title_without_a_year_is_named_only_by_a_name_that_carries_one()
    {
        Assert.Empty(LocalTitles.KeysFor(false, null, new[] { "Here" }, Array.Empty<int?>()));
        Assert.Equal(new[] { "nm:Series|rurouni kenshin|2023" }, LocalTitles.KeysFor(true, null, new[] { "Rurouni Kenshin (2023)" }, Array.Empty<int?>()));
    }

    [Fact]
    public void In_search_the_portals_copy_is_kept_over_the_local_one()
    {
        var local = Entry("Guardians of the Galaxy", false, true, "tmdb:m:118340", "nm:Movie|guardianes de la galaxia|2014");
        var channel = Entry("Guardianes de la Galaxia", false, false, "id:A", "nm:Movie|guardianes de la galaxia|2014");

        Assert.Equal(new[] { channel.Item }, SearchDedupFilter.Keep(new[] { local, channel }));
    }

    [Fact]
    public void In_search_a_library_copy_is_kept_over_the_channels_and_the_local_one()
    {
        var local = Entry("Archer", false, true, "tmdb:s:10283", "nm:Series|archer|2009");
        var channel = Entry("Archer (2009)", false, false, "id:A", "nm:Series|archer|2009");
        var library = Entry("Archer", true, false, "id:A", "tmdb:s:10283");

        Assert.Equal(new[] { library.Item }, SearchDedupFilter.Keep(new[] { local, channel, library }));
    }

    [Fact]
    public void In_search_the_local_copy_stays_when_it_is_the_one_being_watched()
    {
        var local = WithProgress(Entry("Archer", false, true, "tmdb:s:10283"));
        var library = Entry("Archer", true, false, "id:A", "tmdb:s:10283");

        Assert.Equal(new[] { local.Item }, SearchDedupFilter.Keep(new[] { library, local }));
    }

    [Fact]
    public void In_search_a_local_title_the_portal_lacks_stays()
    {
        var local = Entry("All-Star Superman", false, true, "tmdb:m:56590", "nm:Movie|all star superman|2011");
        var other = Entry("Superman", false, false, "id:B", "nm:Movie|superman|1978");

        Assert.Equal(new[] { local.Item, other.Item }, SearchDedupFilter.Keep(new[] { local, other }));
    }

    private static (BaseItemDto Item, TitleKeys.Title Title) Listed(string name, bool local, params string[] keys)
        => (new BaseItemDto { Id = Guid.NewGuid(), Name = name }, new TitleKeys.Title(keys, InLibrary: !local, Local: local));

    [Fact]
    public void In_search_two_local_copies_of_a_title_the_portal_lacks_both_stay()
    {
        var hd = Entry("The Matrix", false, true, "tmdb:m:603", "nm:Movie|the matrix|1999");
        var uhd = Entry("The Matrix", false, true, "tmdb:m:603", "nm:Movie|the matrix|1999");

        Assert.Equal(new[] { hd.Item, uhd.Item }, SearchDedupFilter.Keep(new[] { hd, uhd }));
    }

    [Fact]
    public void In_search_a_local_copys_names_never_join_two_portal_titles()
    {
        var first = Entry("Oldboy", false, false, "id:A", "nm:Movie|oldboy|2003");
        var second = Entry("Old Boy", false, false, "id:B", "nm:Movie|old boy|2003");
        var local = Entry("Oldboy", false, true, "nm:Movie|oldboy|2003", "nm:Movie|old boy|2003");

        Assert.Equal(new[] { first.Item, second.Item }, SearchDedupFilter.Keep(new[] { first, local, second }));
    }

    private static BaseItemDto Episode(Guid series, int number, bool played = false)
        => new()
        {
            Id = Guid.NewGuid(), Type = BaseItemKind.Episode, SeriesId = series, ParentIndexNumber = 1, IndexNumber = number,
            UserData = new UserItemDataDto { Key = "k", Played = played },
        };

    [Fact]
    public void In_search_a_local_episode_is_hidden_only_when_the_portals_same_episode_is_there()
    {
        var localShow = new TitleKeys.Title(new[] { "tmdb:s:30984", "nm:Series|bleach|2004" }, Local: true);
        var portalShow = new TitleKeys.Title(new[] { "id:A", "tmdb:s:30984" }, InLibrary: true);
        var local366 = Episode(Guid.NewGuid(), 366);
        var portal366 = Episode(Guid.NewGuid(), 366);
        var local12 = Episode(local366.SeriesId!.Value, 12); // the portal's copy of it isn't in the answer
        var local367 = Episode(local366.SeriesId!.Value, 367, played: true);
        var portal367 = Episode(portal366.SeriesId!.Value, 367);
        var unnumbered = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Episode, SeriesId = local366.SeriesId };
        var season = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Season, SeriesId = local366.SeriesId };

        var kept = SearchDedupFilter.WithoutHiddenEpisodes(
            new[] { local366, portal366, local12, local367, portal367, unnumbered, season },
            new[] { (local366, localShow), (portal366, portalShow), (local12, localShow), (local367, localShow), (portal367, portalShow), (unnumbered, localShow) });

        Assert.Equal(new[] { portal366, local12, local367, portal367, unnumbered, season }, kept);
    }

    [Fact]
    public void In_search_the_same_numbers_of_another_show_hide_nothing()
    {
        var local = Episode(Guid.NewGuid(), 1);
        var portal = Episode(Guid.NewGuid(), 1);
        var unknown = Episode(Guid.NewGuid(), 1);

        var kept = SearchDedupFilter.WithoutHiddenEpisodes(
            new[] { local, portal, unknown },
            new[]
            {
                (local, new TitleKeys.Title(new[] { "tmdb:s:1" }, Local: true)),
                (portal, new TitleKeys.Title(new[] { "id:A", "tmdb:s:2" }, InLibrary: true)),
                (unknown, TitleKeys.Title.None),
            });

        Assert.Equal(new[] { local, portal, unknown }, kept);
    }

    [Fact]
    public void In_search_two_portal_entries_with_one_tmdb_id_stay_two_titles()
    {
        var show = Entry("Naruto", true, false, "id:A", "tmdb:s:46260", "nm:Series|naruto|2002");
        var dubbed = Entry("Naruto Latino", true, false, "id:B", "tmdb:s:46260", "nm:Series|naruto latino|2002");
        var local = Entry("Naruto", false, true, "tmdb:s:46260");

        Assert.Equal(new[] { show.Item, dubbed.Item }, SearchDedupFilter.Keep(new[] { show, dubbed, local }));
    }

    [Fact]
    public void A_local_copy_is_not_the_portals_title_when_tmdb_knows_them_as_two()
    {
        var local = new TitleKeys.Title(new[] { "tmdb:m:555604", "nm:Movie|pinocchio|2022" }, Local: true);
        var otherFilm = new TitleKeys.Title(new[] { "id:A", "tmdb:m:532639", "nm:Movie|pinocchio|2022" }, InLibrary: true);
        var sameFilm = new TitleKeys.Title(new[] { "id:B", "tmdb:m:555604", "nm:Movie|pinocho de guillermo del toro|2022" }, InLibrary: true);
        var channel = new TitleKeys.Title(new[] { "id:C", "nm:Movie|pinocchio|2022" });
        var unrelated = new TitleKeys.Title(new[] { "id:D", "nm:Movie|bambi|1942" });

        Assert.False(TitleKeys.Same(local, otherFilm));
        Assert.True(TitleKeys.Same(local, sameFilm));
        Assert.True(TitleKeys.Same(local, channel)); // no TMDB id on the channel's item: told by name and year
        Assert.False(TitleKeys.Same(local, unrelated));
        Assert.False(TitleKeys.Same(local, TitleKeys.Title.None));
    }

    [Fact]
    public void Continue_watching_keeps_two_different_episodes_and_one_of_the_same()
    {
        (BaseItemDto Item, TitleKeys.Title Title) At(bool local, int episode)
        {
            var listed = Listed("Bleach", local, "tmdb:s:30984");
            listed.Item.ParentIndexNumber = 1;
            listed.Item.IndexNumber = episode;
            return listed;
        }

        var portal1 = At(false, 1);
        var local5 = At(true, 5);
        var local1 = At(true, 1);

        Assert.Equal(
            new[] { portal1.Item, local5.Item },
            LocalDuplicateFilter.Keep(new[] { portal1, local5, local1 }, latestFirst: true, sameEpisodeOnly: true));
    }

    [Theory]
    [InlineData("603", "603")]
    [InlineData("0603", "603")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("tt0133093", null)]
    [InlineData("0", null)]
    public void A_tmdb_id_is_told_as_its_plain_number(string? id, string? expected)
        => Assert.Equal(expected, LocalTitles.Canonical(id));

    [Fact]
    public void More_like_this_drops_the_local_copy_when_the_portals_is_there_too()
    {
        var local = Listed("Bleach", true, "tmdb:s:30984");
        var portal = Listed("Bleach", false, "id:A", "tmdb:s:30984");
        var alone = Listed("Kenichi", true, "tmdb:s:35935");
        var other = Listed("Vikingos", false, "id:B", "tmdb:s:44217");

        Assert.Equal(new[] { portal.Item, alone.Item, other.Item }, LocalDuplicateFilter.Keep(new[] { local, portal, alone, other }, latestFirst: false));
    }

    private static (BaseItemDto Item, TitleKeys.Title Title) Next(string show, bool local, int episode, params string[] keys)
    {
        var listed = Listed(show + " " + episode, local, keys);
        listed.Item.Type = BaseItemKind.Episode;
        listed.Item.ParentIndexNumber = 1;
        listed.Item.IndexNumber = episode;
        return listed;
    }

    [Fact]
    public void Next_up_keeps_the_copy_watched_last_when_they_are_at_different_episodes()
    {
        var localLast = Next("Bleach", true, 12, "tmdb:s:30984");
        var portalBefore = Next("Bleach", false, 2, "id:A", "tmdb:s:30984");
        var portalLast = Next("Kenichi", false, 30, "id:B", "tmdb:s:35935");
        var localBefore = Next("Kenichi", true, 3, "tmdb:s:35935");

        Assert.Equal(
            new[] { localLast.Item, portalLast.Item },
            LocalDuplicateFilter.Keep(new[] { localLast, portalBefore, portalLast, localBefore }, latestFirst: true));
    }

    [Fact]
    public void Next_up_keeps_the_portals_copy_when_both_are_at_the_same_episode()
    {
        var local = Next("Scrubs", true, 10, "tmdb:s:295778");
        var other = Next("Vikingos", false, 2, "id:B", "tmdb:s:44217");
        var portal = Next("Scrubs", false, 10, "id:A", "tmdb:s:295778");
        var portalFirst = Next("Archer", false, 4, "id:C", "tmdb:s:10283");
        var localSecond = Next("Archer", true, 4, "tmdb:s:10283");

        // The portal's copy takes the local one's place in the list.
        Assert.Equal(
            new[] { portal.Item, other.Item, portalFirst.Item },
            LocalDuplicateFilter.Keep(new[] { local, other, portal, portalFirst, localSecond }, latestFirst: true));
    }

    [Fact]
    public void Next_up_keeps_every_item_of_the_copy_watched_last()
    {
        var local3 = Next("Bleach", true, 3, "tmdb:s:30984");
        var portal2 = Next("Bleach", false, 2, "id:A", "tmdb:s:30984");
        var local4 = Next("Bleach", true, 4, "tmdb:s:30984");

        Assert.Equal(new[] { local3.Item, local4.Item }, LocalDuplicateFilter.Keep(new[] { local3, portal2, local4 }, latestFirst: true));
    }

    [Fact]
    public void Continue_watching_keeps_the_first_of_the_same_episode_even_when_it_is_the_local_one()
    {
        var local = Next("Bleach", true, 5, "tmdb:s:30984");
        var portal = Next("Bleach", false, 5, "id:A", "tmdb:s:30984");

        Assert.Equal(new[] { local.Item }, LocalDuplicateFilter.Keep(new[] { local, portal }, latestFirst: true, sameEpisodeOnly: true));
    }

    [Fact]
    public void Next_up_shows_one_of_the_portals_copies_of_a_show()
    {
        var local = Next("Scrubs", true, 10, "tmdb:s:295778");
        var first = Next("Scrubs", false, 10, "id:A", "tmdb:s:295778");
        var second = Next("Scrubs", false, 10, "id:A", "tmdb:s:295778");
        var elsewhere = Next("Scrubs", false, 3, "id:A", "tmdb:s:295778");
        var dubbed = Next("Scrubs", false, 2, "id:B", "tmdb:s:295778", "nm:Series|scrubs|2001");

        // One per portal title; another portal entry with the same TMDB id (and, in a library, the same name) is
        // another title.
        var all = new[] { local, first, second, elsewhere, dubbed };
        Assert.Equal(new[] { first.Item, dubbed.Item }, LocalDuplicateFilter.Keep(all, latestFirst: true, portalOnce: true));

        // Without watched marks shared, each of the portal's copies has its own place and stays.
        Assert.Equal(new[] { first.Item, second.Item, elsewhere.Item, dubbed.Item }, LocalDuplicateFilter.Keep(all, latestFirst: true));
    }

    [Fact]
    public void Two_portal_copies_are_one_title_by_their_id_or_without_one_by_name()
    {
        var a = new TitleKeys.Title(new[] { "id:A", "tmdb:s:1", "nm:Series|scrubs|2001" }, InLibrary: true);
        var sameId = new TitleKeys.Title(new[] { "id:A", "nm:Series|scrubs medicos|2001" }, InLibrary: true);
        var twin = new TitleKeys.Title(new[] { "id:B", "tmdb:s:1", "nm:Series|scrubs|2001" }, InLibrary: true);
        var channel = new TitleKeys.Title(new[] { "nm:Series|scrubs|2001" });
        var onlyTmdb = new TitleKeys.Title(new[] { "tmdb:s:1" });

        Assert.True(LocalDuplicateFilter.SamePortalTitle(a, sameId));
        Assert.False(LocalDuplicateFilter.SamePortalTitle(a, twin));
        Assert.True(LocalDuplicateFilter.SamePortalTitle(a, channel));
        Assert.False(LocalDuplicateFilter.SamePortalTitle(a, onlyTmdb));
    }

    [Fact]
    public void Continue_watching_keeps_two_of_the_portals_copies()
    {
        var one = Next("Scrubs", false, 10, "id:A");
        var two = Next("Scrubs", false, 10, "id:A");

        Assert.Equal(new[] { one.Item, two.Item }, LocalDuplicateFilter.Keep(new[] { one, two }, latestFirst: true, sameEpisodeOnly: true, portalOnce: true));
    }

    [Fact]
    public void Next_up_doesnt_take_two_unnumbered_episodes_for_the_same_one()
    {
        var local = Listed("Bleach special", true, "tmdb:s:30984");
        var portal = Listed("Bleach otro especial", false, "id:A", "tmdb:s:30984");
        local.Item.Type = BaseItemKind.Episode;
        portal.Item.Type = BaseItemKind.Episode;

        Assert.Equal(new[] { local.Item }, LocalDuplicateFilter.Keep(new[] { local, portal }, latestFirst: true));
    }

    [Theory]
    [InlineData(24, null, 0, 24)]
    [InlineData(24, 0, 0, 24)]
    [InlineData(24, 48, 48, 24)]
    public void A_page_is_its_start_and_its_limit(int limit, int? start, int expectedStart, int expectedLimit)
        => Assert.Equal((expectedStart, expectedLimit), LocalDuplicateFilter.Page(new Dictionary<string, object?> { ["limit"] = limit, ["startIndex"] = start }));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void A_request_without_a_limit_is_the_whole_list(int? limit)
        => Assert.Null(LocalDuplicateFilter.Page(new Dictionary<string, object?> { ["limit"] = limit, ["startIndex"] = 5 }));

    [Theory]
    [InlineData(70, 3, 0, 24, false, 67)]  // a counted list: its total less the copies
    [InlineData(0, 3, 0, 24, false, 0)]    // not counted: still not counted
    [InlineData(16, 0, 0, 6, true, 6)]     // "total" was only what came back: what comes back now
    [InlineData(30, 3, 0, 24, false, 27)]  // the list ended inside the stretch asked for: three more to page to
    [InlineData(60, 4, 24, 24, false, 56)]
    [InlineData(51, 2, 0, 49, false, 49)]  // the whole list, no page
    public void The_total_follows_what_was_taken_out(int reported, int dropped, int start, int returned, bool uncounted, int expected)
        => Assert.Equal(expected, LocalDuplicateFilter.Total(reported, dropped, start, returned, uncounted));

    [Fact]
    public void Continue_watching_shows_a_movie_that_is_in_both_once()
    {
        var local = Listed("Ant-Man", true, "tmdb:m:102899");
        var portal = Listed("Ant-Man: El hombre Hormiga", false, "id:A", "tmdb:m:102899");
        local.Item.Type = BaseItemKind.Movie;
        portal.Item.Type = BaseItemKind.Movie;

        Assert.Equal(new[] { local.Item }, LocalDuplicateFilter.Keep(new[] { local, portal }, latestFirst: true, sameEpisodeOnly: true));
    }

    [Fact]
    public void A_request_about_one_series_is_left_alone()
    {
        Assert.True(LocalDuplicateFilter.OneSeries(new Dictionary<string, object?> { ["seriesId"] = (Guid?)Guid.NewGuid() }));
        Assert.False(LocalDuplicateFilter.OneSeries(new Dictionary<string, object?> { ["seriesId"] = null }));
        Assert.False(LocalDuplicateFilter.OneSeries(new Dictionary<string, object?>()));
    }

    [Theory]
    [InlineData(6, 10)]
    [InlineData(24, 24)]
    [InlineData(100, 100)]
    public void The_room_to_spare_is_the_stretch_again_and_at_least_ten(int limit, int expected)
        => Assert.Equal(expected, LocalDuplicateFilter.Spare(limit));

    [Fact]
    public void Two_copies_of_the_same_kind_are_left_alone_outside_next_up()
    {
        var one = Listed("El aro", false, "id:A");
        var two = Listed("El aro", false, "id:A");
        var localOne = Listed("The Matrix", true, "tmdb:m:603");
        var localTwo = Listed("The Matrix", true, "tmdb:m:603");
        var unknown = (new BaseItemDto { Id = Guid.NewGuid() }, TitleKeys.Title.None);
        var all = new[] { one, two, localOne, localTwo, unknown };

        Assert.Equal(all.Select(a => a.Item1), LocalDuplicateFilter.Keep(all, latestFirst: false));
        Assert.Equal(all.Select(a => a.Item1), LocalDuplicateFilter.Keep(all, latestFirst: true, sameEpisodeOnly: true));
        Assert.Equal(all.Select(a => a.Item1), LocalDuplicateFilter.Keep(all, latestFirst: true));
        // "Next Up" with watched marks shared: one of the portal's two; the two local ones both stay.
        Assert.Equal(new[] { one.Item, localOne.Item, localTwo.Item, unknown.Item1 }, LocalDuplicateFilter.Keep(all, latestFirst: true, portalOnce: true));
    }

    [Fact]
    public void An_episode_and_a_season_belong_to_their_series()
    {
        var series = Guid.NewGuid();
        var episode = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Episode, SeriesId = series };
        var season = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Season, SeriesId = series };
        var movie = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Movie, SeriesId = series };
        var orphan = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Episode };

        Assert.Equal(series, LocalDuplicateFilter.TitleOf(episode));
        Assert.Equal(series, LocalDuplicateFilter.TitleOf(season));
        Assert.Equal(movie.Id, LocalDuplicateFilter.TitleOf(movie));
        Assert.Equal(orphan.Id, LocalDuplicateFilter.TitleOf(orphan));
    }

    [Theory]
    [InlineData("TvShows", "GetNextUp", true)]
    [InlineData("Items", "GetResumeItems", true)]
    [InlineData("Items", "GetResumeItemsLegacy", true)]
    [InlineData("Library", "GetSimilarItems", true)]
    [InlineData("Suggestions", "GetSuggestions", true)]
    [InlineData("Items", "GetItems", false)]
    [InlineData("TvShows", "GetEpisodes", false)]
    public void Only_the_lists_of_titles_are_touched(string controller, string action, bool expected)
        => Assert.Equal(expected, LocalDuplicateFilter.IsListed(new ControllerActionDescriptor { ControllerName = controller, ActionName = action }));

    [Theory]
    [InlineData("TvShows", "GetNextUp", true)]
    [InlineData("Items", "GetResumeItems", true)]
    [InlineData("Library", "GetSimilarItems", false)]
    [InlineData("Suggestions", "GetSuggestions", false)]
    public void Next_up_and_resume_are_listed_latest_first(string controller, string action, bool expected)
        => Assert.Equal(expected, LocalDuplicateFilter.IsLatestFirst(new ControllerActionDescriptor { ControllerName = controller, ActionName = action }));

    [Theory]
    [InlineData("Items", "GetResumeItems", true)]
    [InlineData("Items", "GetResumeItemsLegacy", true)]
    [InlineData("TvShows", "GetNextUp", false)]
    public void Only_continue_watching_tells_episodes_apart(string controller, string action, bool expected)
        => Assert.Equal(expected, LocalDuplicateFilter.IsResume(new ControllerActionDescriptor { ControllerName = controller, ActionName = action }));

    [Fact]
    public void A_json_answer_that_is_not_an_object_is_refused_and_the_caller_asks_again()
        => Assert.Throws<InvalidOperationException>(() => TmdbClient.ParseTitles(JsonNode.Parse("[1]"), true));

    [Fact]
    public void Tmdbs_names_are_its_own_its_translations_and_its_alternatives()
    {
        var series = JsonNode.Parse("""
            {"name":"The Handmaid's Tale","original_name":"The Handmaid's Tale","first_air_date":"2017-04-26",
             "translations":{"translations":[
               {"iso_639_1":"es","iso_3166_1":"MX","data":{"name":"El cuento de la criada"}},
               {"iso_639_1":"es","iso_3166_1":"ES","data":{"name":"El cuento de la criada"}},
               {"iso_639_1":"pt","iso_3166_1":"BR","data":{"name":"O Conto da Aia"}},
               {"iso_639_1":"de","iso_3166_1":"DE","data":{"name":"Der Report der Magd"}},
               {"iso_639_1":"fr","iso_3166_1":"FR","data":{"name":""}}]},
             "alternative_titles":{"results":[{"iso_3166_1":"AR","title":"El cuento de la doncella"},{"iso_3166_1":"JP","title":"侍女の物語"}]}}
            """);

        var (names, year) = TmdbClient.ParseTitles(series, true);

        Assert.Equal(new[] { "The Handmaid's Tale", "El cuento de la criada", "O Conto da Aia", "El cuento de la doncella" }, names);
        Assert.Equal(2017, year);
    }

    [Fact]
    public void A_movies_names_are_read_from_its_own_fields()
    {
        var movie = JsonNode.Parse("""
            {"title":"Quantum of Solace","original_title":"Quantum of Solace","release_date":"2008-10-30",
             "alternative_titles":{"titles":[{"iso_3166_1":"MX","title":"007 Quantum"}]}}
            """);

        var (names, year) = TmdbClient.ParseTitles(movie, false);

        Assert.Equal(new[] { "Quantum of Solace", "007 Quantum" }, names);
        Assert.Equal(2008, year);
    }

    [Fact]
    public void An_empty_answer_has_no_names()
    {
        var (names, year) = TmdbClient.ParseTitles(null, true);

        Assert.Empty(names);
        Assert.Null(year);
    }

    [Fact]
    public void Next_up_asked_without_resumable_drops_an_episode_in_progress_on_another_copy()
    {
        var started = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Episode, Name = "Episode 1094" };
        var fresh = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Episode, Name = "Episode 5" };
        var movie = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Movie, Name = "A movie" };

        var kept = LocalDuplicateFilter.WithoutInProgress(new[] { started, fresh, movie }, dto => dto.Id == started.Id || dto.Id == movie.Id);

        Assert.Equal(new[] { fresh, movie }, kept);
    }

    [Fact]
    public void Only_next_up_asked_without_resumable_is_touched()
    {
        Assert.True(LocalDuplicateFilter.WithoutResumable(new Dictionary<string, object?> { ["enableResumable"] = false }));
        Assert.False(LocalDuplicateFilter.WithoutResumable(new Dictionary<string, object?> { ["enableResumable"] = true }));
        Assert.False(LocalDuplicateFilter.WithoutResumable(new Dictionary<string, object?>()));
    }

    [Fact]
    public void Only_the_numbers_of_the_episodes_listed_are_worth_looking_up()
    {
        var numbers = LocalDuplicateFilter.Numbers(
        [
            new BaseItemDto { Type = BaseItemKind.Episode, ParentIndexNumber = 1, IndexNumber = 1094 },
            new BaseItemDto { Type = BaseItemKind.Episode, ParentIndexNumber = 2, IndexNumber = 3 },
            new BaseItemDto { Type = BaseItemKind.Episode, ParentIndexNumber = null, IndexNumber = 3 },
            new BaseItemDto { Type = BaseItemKind.Movie, ParentIndexNumber = 9, IndexNumber = 9 },
        ]);

        Assert.Equal([(1, 1094), (2, 3)], numbers.OrderBy(n => n.Season));
    }

    [Fact]
    public void An_episode_in_progress_is_looked_up_when_numbered_like_one_listed_or_when_it_has_no_plain_number()
    {
        var numbers = new HashSet<(int, int)> { (1, 1094) };

        Assert.True(LocalDuplicateFilter.MayBeListed(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 1094 }, numbers));
        Assert.False(LocalDuplicateFilter.MayBeListed(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 7 }, numbers));

        Assert.True(LocalDuplicateFilter.IsNumbered(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 7 }));
        Assert.False(LocalDuplicateFilter.IsNumbered(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 7, ChannelId = Guid.NewGuid() }));

        // Found some other way than by number: looked up (the latest few).
        Assert.True(LocalDuplicateFilter.MayBeListed(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = null, IndexNumber = 7 }, numbers));
        Assert.True(LocalDuplicateFilter.MayBeListed(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 7, IndexNumberEnd = 8 }, numbers));
        Assert.True(LocalDuplicateFilter.MayBeListed(new MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber = 1, IndexNumber = 7, ChannelId = Guid.NewGuid() }, numbers));
    }

    [Fact]
    public void A_show_may_be_the_one_listed_when_they_share_a_key_or_one_cannot_be_told()
    {
        var listed = new[] { new TitleKeys.Title(["tmdb:s:37854", "one piece|1999"]), new TitleKeys.Title(["id:ABC"]) };

        Assert.True(LocalDuplicateFilter.MayBeSameShow(new TitleKeys.Title(["tmdb:s:37854", "wan pisu|1999"], Local: true), listed));
        Assert.True(LocalDuplicateFilter.MayBeSameShow(new TitleKeys.Title(["id:ABC"]), listed));
        Assert.False(LocalDuplicateFilter.MayBeSameShow(new TitleKeys.Title(["tmdb:s:1", "digimon|1999"]), listed));

        // A library the title keys don't cover: finding the copies decides.
        Assert.True(LocalDuplicateFilter.MayBeSameShow(TitleKeys.Title.None, listed));
        Assert.True(LocalDuplicateFilter.MayBeSameShow(new TitleKeys.Title(["tmdb:s:1"]), [TitleKeys.Title.None]));
    }
}
