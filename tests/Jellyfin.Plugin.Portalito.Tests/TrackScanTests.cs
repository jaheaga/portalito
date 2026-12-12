using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TrackScanTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "track-scan-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static readonly Guid ShowA = Guid.NewGuid(), ShowACopy = Guid.NewGuid(), ShowB = Guid.NewGuid(), ShowC = Guid.NewGuid();

    private static TrackScanTitle T(string id, string series = "", int season = 0, int number = 0, params Guid[] shows)
        => new(id, series, season, number, shows.Length == 0 ? [Guid.NewGuid()] : shows.Select(_ => Guid.NewGuid()).ToList(), shows.Length == 0 ? [(Guid.NewGuid(), 0)] : shows.Select(show => (show, season)).ToList());

    [Fact]
    public void Movies_and_one_episode_of_each_season_not_read_yet_are_chosen()
    {
        var chosen = TrackScanTask.Chosen(
            [
                T("a3", "showA", 1, 3, ShowA), T("a2", "showA", 1, 2, ShowA), T("b1", "showB", 2, 1, ShowB), T("m1"),
                T("a21", "showA", 2, 1, ShowA), T("b2", "showB", 2, 2, ShowB), T("a22", "showA", 2, 2, ShowA), T("c5", "showC", 1, 5, ShowC),
            ],
            new HashSet<(Guid, int)> { (ShowC, 1) });

        // One per season, the lowest unread; showC's season has an episode read already, so nothing of it.
        Assert.Equal(["m1", "a2", "a21", "b1"], chosen.Select(t => t.ContentId));
    }

    [Fact]
    public void A_season_read_last_night_is_not_read_again_through_its_next_episode()
    {
        var chosen = TrackScanTask.Chosen([T("a2", "showA", 1, 2, ShowA), T("a3", "showA", 1, 3, ShowA)], new HashSet<(Guid, int)> { (ShowA, 1) });

        Assert.Empty(chosen);
    }

    [Fact]
    public void A_season_read_in_one_library_is_still_read_for_its_copy_in_another()
    {
        // The season is read in the library of ShowA; ShowACopy is the same show in another library, unread.
        var chosen = TrackScanTask.Chosen(
            [T("a1", "showA", 1, 1, ShowACopy), T("a2", "showA", 1, 2, ShowA, ShowACopy), T("a3", "showA", 1, 3, ShowACopy)],
            new HashSet<(Guid, int)> { (ShowA, 1) });

        Assert.Equal(["a1"], chosen.Select(t => t.ContentId));
    }

    [Fact]
    public void A_season_numbered_differently_in_another_library_is_told_by_its_own_number()
    {
        // The same episode is S10E1 in one library and S1E1 in the other, where that season is read already.
        var aliased = new TrackScanTitle("x1", "showA", 10, 1, [Guid.NewGuid(), Guid.NewGuid()], [(ShowA, 10), (ShowACopy, 1)]);

        Assert.Equal(["x1"], TrackScanTask.Chosen([aliased], new HashSet<(Guid, int)> { (ShowACopy, 1) }).Select(t => t.ContentId));
        Assert.Empty(TrackScanTask.Chosen([aliased], new HashSet<(Guid, int)> { (ShowACopy, 1), (ShowA, 10) }));
    }

    [Fact]
    public void One_episode_in_two_libraries_stands_for_its_season_in_both()
    {
        var chosen = TrackScanTask.Chosen(
            [T("a1", "showA", 1, 1, ShowA, ShowACopy), T("a2", "showA", 1, 2, ShowA), T("a3", "showA", 1, 3, ShowACopy)],
            new HashSet<(Guid, int)>());

        Assert.Equal(["a1"], chosen.Select(t => t.ContentId));
    }

    [Fact]
    public void Titles_that_failed_are_remembered_for_a_month()
    {
        var path = Path.Combine(_dir, "failed.json");
        var now = DateTimeOffset.FromUnixTimeSeconds(1_786_000_000);

        Assert.Empty(TrackScanTask.ReadFailed(path));
        TrackScanTask.WriteFailed(path, new() { ["recent"] = now.AddDays(-2), ["old"] = now.AddDays(-31) }, now);

        Assert.Equal(["recent"], TrackScanTask.ReadFailed(path).Keys);
    }

    private static ProbedTracks Tracks() => new(
        [
            new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc", Width = 1280, Height = 720, Profile = "Main", PixelFormat = "yuv420p", BitDepth = 8 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "spa", Channels = 2, SampleRate = 48000 },
            new MediaStream { Type = MediaStreamType.Audio, Index = 2, Codec = "aac", Language = "eng", Channels = 6 },
        ],
        14_309_063_890,
        1_002_000);

    [Fact]
    public void Tracks_survive_a_restart()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_786_000_000));
        new TrackStore(_dir, clock).Set("ABC123", Tracks());

        Assert.True(new TrackStore(_dir, clock).TryGet("ABC123", out var tracks));
        Assert.Equal(14_309_063_890, tracks.RunTimeTicks);
        Assert.Equal(1_002_000, tracks.Bitrate);
        Assert.Equal(["hevc", "aac", "aac"], tracks.Streams.Select(s => s.Codec));
        Assert.Equal([null, "spa", "eng"], tracks.Streams.Select(s => s.Language));
        Assert.Equal(MediaStreamType.Audio, tracks.Streams[1].Type);
        Assert.Equal(1280, tracks.Streams[0].Width);
        Assert.Equal(6, tracks.Streams[2].Channels);
        Assert.False(new TrackStore(_dir, clock).TryGet("other", out _));
    }

    [Fact]
    public void Kept_tracks_are_probed_again_after_thirty_days()
    {
        var clock = new ManualClock(DateTimeOffset.FromUnixTimeSeconds(1_786_000_000));
        var store = new TrackStore(_dir, clock);
        store.Set("ABC123", Tracks());

        clock.Now += TrackStore.KeepFor - TimeSpan.FromMinutes(1);
        Assert.True(store.TryGet("ABC123", out _));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.False(store.TryGet("ABC123", out _));
        Assert.False(new TrackStore(_dir, clock).TryGet("ABC123", out _));
    }

    [Fact]
    public void What_a_caller_changes_on_its_copy_does_not_reach_the_store()
    {
        var store = new TrackStore(null);
        store.Set("ABC123", Tracks());
        store.TryGet("ABC123", out var first);
        first.Streams[1].IsDefault = true;
        first.Streams[1].Index = 9;

        store.TryGet("ABC123", out var second);
        Assert.False(second.Streams[1].IsDefault);
        Assert.Equal(1, second.Streams[1].Index);
    }

    [Theory]
    [InlineData("x:movie:123")]
    [InlineData("../../etc")]
    public void Keys_that_are_not_a_portal_id_stay_in_memory(string key)
    {
        var store = new TrackStore(_dir);
        store.Set(key, Tracks());

        Assert.True(store.TryGet(key, out _));
        Assert.False(Directory.Exists(_dir) && Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Length > 0);
        Assert.False(new TrackStore(_dir).TryGet(key, out _));
    }
}
