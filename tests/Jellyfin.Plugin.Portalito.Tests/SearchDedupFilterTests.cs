using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class SearchDedupFilterTests
{
    private static SearchDedupFilter.Entry Entry(string name, bool inLibrary, params string[] keys)
        => new(new BaseItemDto { Id = Guid.NewGuid(), Name = name }, keys) { InLibrary = inLibrary };

    private static SearchDedupFilter.Entry WithProgress(SearchDedupFilter.Entry entry)
    {
        entry.Item.UserData = new UserItemDataDto { Key = "k", PlaybackPositionTicks = 10 };
        return entry;
    }

    [Theory]
    [InlineData("El aro", 2003, "nm:Movie|el aro|2003")]
    [InlineData("Vikingos (2013)", null, "nm:Movie|vikingos|2013")]
    [InlineData("Vikingos (2013)", 2013, "nm:Movie|vikingos|2013")]
    [InlineData("Vikingos: Valhalla", 2022, "nm:Movie|vikingos valhalla|2022")]
    [InlineData("Canción", 2020, "nm:Movie|cancion|2020")]
    [InlineData("El aro", null, null)]
    [InlineData(" ", 2003, null)]
    public void A_title_is_named_by_its_plain_name_and_year(string name, int? year, string? expected)
        => Assert.Equal(expected, SearchDedupFilter.NameKey("Movie", name, year));

    [Fact]
    public void Copies_of_a_title_are_shown_once_where_the_first_one_was()
    {
        var channel = Entry("El aro", false, "id:A", "nm:Movie|el aro|2003");
        var library = Entry("El aro", true, "id:A", "nm:Movie|el aro|2003");
        var other = Entry("El aro 2", false, "id:B", "nm:Movie|el aro 2|2005");
        var notOurs = Entry("El aro", false);

        var kept = SearchDedupFilter.Keep(new[] { channel, other, library, notOurs });

        Assert.Equal(new[] { library.Item, other.Item, notOurs.Item }, kept);
    }

    [Fact]
    public void The_copy_with_the_persons_progress_wins_and_keys_join_through_another_copy()
    {
        // A channel show has its own id; it meets the library copies by name and year, and they meet each other by id.
        var channelShow = Entry("Vikingos (2013)", false, "id:S1", "nm:Series|vikingos|2013");
        var following = WithProgress(Entry("Vikingos", true, "id:V", "nm:Series|vikingos|2013"));
        var prime = Entry("Vikingos", true, "id:V");

        Assert.Equal(new[] { following.Item }, SearchDedupFilter.Keep(new[] { channelShow, prime, following }));
    }

    [Fact]
    public void A_watched_copy_is_kept_instead_of_a_second_copy_of_the_same_movie()
    {
        var newest = new[]
        {
            new RecentMovie("NEW", "La Odisea", new DateTime(2026, 7, 16), Year: 2026, TmdbId: 1368337),
            new RecentMovie("OTHER", "Clayface", new DateTime(2026, 9, 1), Year: 2026, TmdbId: 1),
            new RecentMovie("SAME", "Klara", new DateTime(2026, 9, 1), Year: 2026, TmdbId: 2),
        };
        var watched = new Dictionary<string, (int, string)>
        {
            ["OLD"] = (1368337, "La Odisea (2026) [portalito-OLD]"),
            ["SAME"] = (2, "Klara (2026) [portalito-SAME]"),
            ["GONE"] = (99, "Gone (2026) [portalito-GONE]"),
        };

        var result = RecentFiles.PreferWatchedCopies(newest, watched);

        Assert.Equal(new[] { "OLD", "OTHER", "SAME" }, result.Select(m => m.ContentId));
        Assert.Equal("La Odisea", result[0].Title);
    }

    [Fact]
    public void A_watched_copy_is_not_taken_when_it_would_change_folder_or_the_new_copy_is_watched_too()
    {
        var newest = new[] { new RecentMovie("NEW", "La Odisea 4K", new DateTime(2026, 7, 16), Year: 2026, TmdbId: 7) };

        // Another title: its folder would be renamed (a new item in Jellyfin).
        var renamed = RecentFiles.PreferWatchedCopies(newest, new Dictionary<string, (int, string)> { ["OLD"] = (7, "La Odisea (2026) [portalito-OLD]") });
        Assert.Equal("NEW", renamed[0].ContentId);

        // Both copies watched: each stays as it is.
        var both = RecentFiles.PreferWatchedCopies(newest, new Dictionary<string, (int, string)>
        {
            ["OLD"] = (7, "La Odisea 4K (2026) [portalito-OLD]"),
            ["NEW"] = (7, "La Odisea 4K (2026) [portalito-NEW]"),
        });
        Assert.Equal("NEW", both[0].ContentId);
    }

    [Fact]
    public void The_tmdb_id_is_read_from_a_movie_folder()
    {
        var folder = Directory.CreateTempSubdirectory("ptl-nfo").FullName;
        try
        {
            Assert.Null(RecentFiles.TmdbOfMovieFolder(folder));
            File.WriteAllText(Path.Combine(folder, "movie.nfo"), "<movie><uniqueid type=\"portalito\">X</uniqueid><uniqueid type=\"tmdb\">565</uniqueid></movie>");
            Assert.Equal(565, RecentFiles.TmdbOfMovieFolder(folder));
            File.WriteAllText(Path.Combine(folder, "movie.nfo"), "<movie><unclosed>");
            Assert.Null(RecentFiles.TmdbOfMovieFolder(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
