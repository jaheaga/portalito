using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LocalFillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ptl-fill-" + Guid.NewGuid().ToString("N"));

    public LocalFillTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static LocalEpisode Ep(int season, int episode, string? path = null) => new(season, episode, path ?? $"/media/Show/Season {season:00}/Show - S{season:00}E{episode:00}.mkv", "T" + episode);

    private static IEnumerable<(int, int)> Portal(int season, int last) => Enumerable.Range(1, last).Select(e => (season, e));

    [Fact]
    public void Fills_the_unbroken_run_right_after_the_portals_last_episode()
    {
        var local = Enumerable.Range(1, 12).Where(e => e != 11).Select(e => Ep(1, e));
        var fills = LocalFill.Plan(Portal(1, 8), local);
        Assert.Equal(new[] { 9, 10 }, fills.Select(f => f.Episode)); // 11 is missing locally: 12 isn't next in line
    }

    [Fact]
    public void Never_a_season_the_portal_does_not_have_nor_one_numbered_differently()
    {
        // Season 2 isn't on the portal; season 3's local files don't have the portal's last episode (numbered otherwise).
        var local = new[] { Ep(2, 1), Ep(2, 2), Ep(3, 21), Ep(3, 22) };
        Assert.Empty(LocalFill.Plan(Portal(1, 5).Concat(Portal(3, 10)), local));
    }

    [Fact]
    public void Never_an_earlier_season_a_local_library_numbers_as_one_with_the_next()
    {
        // The portal splits it 26 + 24; the local files number it 1-50 as season 1: 27-50 are the portal's season 2.
        var local = Enumerable.Range(1, 50).Select(e => Ep(1, e));
        Assert.Empty(LocalFill.Plan(Portal(1, 26).Concat(Portal(2, 24)), local));
        Assert.Equal(new[] { 25 }, LocalFill.Plan(Portal(1, 26).Concat(Portal(2, 24)), new[] { Ep(2, 24), Ep(2, 25) }).Select(f => f.Episode));
    }

    [Fact]
    public void Nothing_when_the_portal_already_has_every_local_episode()
        => Assert.Empty(LocalFill.Plan(Portal(1, 10), Enumerable.Range(1, 10).Select(e => Ep(1, e))));

    [Fact]
    public void A_number_held_twice_locally_fills_once()
    {
        var fills = LocalFill.Plan(Portal(1, 2), new[] { Ep(1, 2), Ep(1, 3, "/b/S01E03.mkv"), Ep(1, 3, "/a/S01E03.mkv") });
        Assert.Equal("/a/S01E03.mkv", Assert.Single(fills).Path);
    }

    [Theory]
    [InlineData("fill-S01E09.mkv", true)]
    [InlineData("fill-S01E09.nfo", true)]
    [InlineData("fill-S01E09.es.srt", true)]
    [InlineData("S01E09.strm", false)]
    [InlineData("S01E09.nfo", false)]
    [InlineData("S01E09-thumb.jpg", false)]
    [InlineData("Show.fill.mkv", false)]
    [InlineData("S01E09.fill.mkv", false)]
    [InlineData("fill-S01E09-thumb.jpg", true)]
    [InlineData(null, false)]
    public void Fill_files_are_known_by_name(string? name, bool expected) => Assert.Equal(expected, LocalFill.IsFillName(name));

    [Fact]
    public void A_fill_file_plays_as_the_local_file_it_is_not_as_the_portals()
    {
        var config = new PluginConfiguration();
        var season = Path.Combine(RecentLibraries.SeriesRoot(config, "/d"), "Show [portalito-1]", "Season 01");
        Assert.True(FollowPlaybackFilter.IsMirrored(config, "/d", Path.Combine(season, "S01E08.strm")));
        Assert.False(FollowPlaybackFilter.IsMirrored(config, "/d", Path.Combine(season, "fill-S01E09.mkv")));
    }

    [Fact]
    public void Writes_links_and_nfos_and_removes_fills_no_longer_wanted()
    {
        var media = Path.Combine(_root, "media");
        Directory.CreateDirectory(media);
        var nine = Path.Combine(media, "Show - 09.mkv");
        var ten = Path.Combine(media, "Show - 10.mkv");
        File.WriteAllText(nine, "v");
        File.WriteAllText(ten, "v");
        File.WriteAllText(Path.Combine(media, "Show - 09.es.srt"), "s");
        File.WriteAllText(Path.Combine(media, "Show - 09.nfo"), "not a subtitle");
        var show = Path.Combine(_root, "Show [portalito-1]");
        Directory.CreateDirectory(Path.Combine(show, "Season 01"));
        File.WriteAllText(Path.Combine(show, "tvshow.nfo"), "<tvshow />");
        File.WriteAllText(Path.Combine(show, "Season 01", "S01E08.strm"), "http://x/Portalito/play/8");

        var fills = new[] { new LocalEpisode(1, 9, nine, "Nine", "Plot"), new LocalEpisode(1, 10, ten) };
        Assert.True(LocalFill.Apply(show, "Show", fills, dateAdded: "2026-12-01 08:00:00"));
        var season = Path.Combine(show, "Season 01");
        Assert.Equal(nine, new FileInfo(Path.Combine(season, "fill-S01E09.mkv")).LinkTarget);
        Assert.Equal(Path.Combine(media, "Show - 09.es.srt"), new FileInfo(Path.Combine(season, "fill-S01E09.es.srt")).LinkTarget);
        Assert.False(File.Exists(Path.Combine(season, "fill-S01E09.nfo.nfo")));
        Assert.Contains("<title>Nine</title>", File.ReadAllText(Path.Combine(season, "fill-S01E09.nfo")), StringComparison.Ordinal);
        Assert.Contains("<title>Episodio 10</title>", File.ReadAllText(Path.Combine(season, "fill-S01E10.nfo")), StringComparison.Ordinal);
        Assert.Contains("<dateadded>2026-12-01 08:00:00</dateadded>", File.ReadAllText(Path.Combine(season, "fill-S01E10.nfo")), StringComparison.Ordinal);
        Assert.Equal(new[] { (1, 9), (1, 10) }, LocalFill.ExistingFills(show).OrderBy(e => e.Item2));
        Assert.DoesNotContain("portalito", File.ReadAllText(Path.Combine(season, "fill-S01E09.nfo")), StringComparison.Ordinal);

        Assert.False(LocalFill.Apply(show, "Show", fills, dateAdded: "2026-12-01 08:00:00")); // nothing to change the second time

        // The portal publishes 09: only 10 is still a fill.
        Assert.True(LocalFill.Apply(show, "Show", new[] { fills[1] }, dateAdded: "2026-12-01 08:00:00"));
        Assert.False(File.Exists(Path.Combine(season, "fill-S01E09.nfo")));
        Assert.False(new FileInfo(Path.Combine(season, "fill-S01E09.mkv")).LinkTarget is not null);
        Assert.False(File.Exists(Path.Combine(season, "fill-S01E09.es.srt")));
        Assert.True(File.Exists(Path.Combine(season, "S01E08.strm")));
        Assert.True(File.Exists(nine)); // the local file itself is never touched
    }

    [Fact]
    public void A_folder_the_mirror_removed_is_not_brought_back()
    {
        var gone = Path.Combine(_root, "Gone [portalito-2]");
        Assert.False(LocalFill.Apply(gone, "Gone", new[] { new LocalEpisode(1, 9, "/media/x.mkv") }));
        Assert.False(Directory.Exists(gone));

        // A leftover folder without its tvshow.nfo only loses its fill files.
        var left = Path.Combine(_root, "Left [portalito-3]", "Season 01");
        Directory.CreateDirectory(left);
        File.WriteAllText(Path.Combine(left, "fill-S01E09.nfo"), "x");
        File.WriteAllText(Path.Combine(left, "S01E08.strm"), "x");
        Assert.True(LocalFill.Apply(Path.GetDirectoryName(left)!, "Left", new[] { new LocalEpisode(1, 9, "/media/x.mkv") }));
        Assert.False(File.Exists(Path.Combine(left, "fill-S01E09.nfo")));
        Assert.True(File.Exists(Path.Combine(left, "S01E08.strm")));
    }

    [Fact]
    public void A_fill_in_place_stays_when_the_portal_starts_a_new_season_until_the_portal_has_it()
    {
        var local = Enumerable.Range(1, 12).Select(e => Ep(1, e));
        var existing = new[] { (1, 9), (1, 10), (1, 11), (1, 12) };
        var portal = Portal(1, 8).Concat(Portal(2, 1)).ToList();
        Assert.Equal(new[] { 9, 10, 11, 12 }, LocalFill.Plan(portal, local, existing).Select(f => f.Episode));
        Assert.Equal(new[] { 10, 11, 12 }, LocalFill.Plan(portal.Append((1, 9)), local, existing).Select(f => f.Episode));
        Assert.Equal(new[] { 9, 10 }, LocalFill.Plan(portal, local.Where(l => l.Episode <= 10), existing).Select(f => f.Episode)); // 11, 12 deleted locally
    }

    [Fact]
    public void A_file_holding_two_episodes_does_not_cut_the_run_short()
    {
        var local = new[] { Ep(1, 8), new LocalEpisode(1, 9, "/m/S01E09-E10.mkv", EpisodeEnd: 10), Ep(1, 11) };
        Assert.Equal(new[] { 9, 11 }, LocalFill.Plan(Portal(1, 8), local).Select(f => f.Episode));

        // The portal has E09, the start of the double file: nothing (never a second copy of E09).
        Assert.Empty(LocalFill.Plan(Portal(1, 9), new[] { new LocalEpisode(1, 9, "/m/S01E09-E10.mkv", EpisodeEnd: 10) }));
        Assert.Empty(LocalFill.Plan(Portal(1, 9), new[] { new LocalEpisode(1, 9, "/m/S01E09-E10.mkv", EpisodeEnd: 10) }, new[] { (1, 9) }));
    }

    [Fact]
    public void Only_a_videos_own_subtitles_are_linked_not_another_videos()
    {
        var media = Path.Combine(_root, "m");
        Directory.CreateDirectory(media);
        foreach (var f in new[] { "Show - 09.mkv", "Show - 09.es.srt", "Show - 09.spa.forced.ass", "Show - 09.srt", "Show - 09.5.mkv", "Show - 09.5.es.srt", "Show - 09.nfo" })
        {
            File.WriteAllText(Path.Combine(media, f), "x");
        }

        Assert.Equal(new[] { ".es.srt", ".spa.forced.ass", ".srt" }, LocalFill.Sidecars(Path.Combine(media, "Show - 09.mkv")).Select(s => s.Suffix).OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_mirrors_cleanup_leaves_the_fill_files_alone()
    {
        var show = new MirrorShow("1", "Show", new[] { new MirrorEpisode("s1", "e8", 1, 8, "Eight") });
        var writer = new FollowWriter(_root, (_, _) => Task.FromResult<byte[]?>(null));
        await writer.WriteAsync(show, (id, _) => "http://x/Portalito/play/" + id, null, CancellationToken.None);
        var dir = Path.Combine(_root, FollowFiles.ShowFolder("Show", "1"));
        var target = Path.Combine(_root, "local.mkv");
        File.WriteAllText(target, "v");
        Assert.True(LocalFill.Apply(dir, "Show", new[] { new LocalEpisode(1, 9, target) }));

        await writer.WriteAsync(show, (id, _) => "http://x/Portalito/play/" + id, null, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(dir, "Season 01", "fill-S01E09.nfo")));
        Assert.NotNull(new FileInfo(Path.Combine(dir, "Season 01", "fill-S01E09.mkv")).LinkTarget);
        Assert.Equal(new[] { (1, 8) }, LocalFill.PortalEpisodes(dir));
    }

    [Fact]
    public void Reads_the_shows_tmdb_id_and_title_from_its_nfo()
    {
        var show = new MirrorShow("1", "Show", Array.Empty<MirrorEpisode>(), TmdbId: 1234, ShownName: "El Show", Added: new DateTime(2026, 12, 1, 8, 0, 0));
        var dir = Path.Combine(_root, "s");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tvshow.nfo"), FollowFiles.ShowNfo(show));
        Assert.Equal(((int?)1234, (string?)"El Show", (string?)"2026-12-01 08:00:00"), LocalFill.ShowInfo(dir));
        Assert.Equal(((int?)null, (string?)null, (string?)null), LocalFill.ShowInfo(Path.Combine(_root, "missing")));
    }

    [Theory]
    [InlineData("Local · Anime; Local · Series", 2)]
    [InlineData(" , ", 0)]
    [InlineData(null, 0)]
    public void Library_names_are_split_on_commas_and_semicolons(string? setting, int count)
        => Assert.Equal(count, LocalFillTask.Names(setting).Count);
}
