using Jellyfin.Plugin.Portalito.Proxy;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class RestartNumbersTests
{
    private static string List(long sequence, params string[] segments)
        => "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-MEDIA-SEQUENCE:" + sequence + "\n" + string.Concat(segments.Select(s => "#EXTINF:10,\n" + s + "\n"));

    private static long Sequence(string playlist)
        => long.Parse(playlist.Split('\n').Single(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)).Split(':')[1]);

    [Fact]
    public void A_channel_that_keeps_going_keeps_the_panels_numbers()
    {
        var numbers = new RestartNumbers();

        var first = List(12, "/hls/a/9_12.ts", "/hls/b/9_13.ts");
        Assert.Same(first, numbers.Renumber(first));
        Assert.Equal(13, Sequence(numbers.Renumber(List(13, "/hls/b/9_13.ts", "/hls/c/9_14.ts"))));
        // A jump ahead (segments lost upstream) is the panel's to tell.
        Assert.Equal(40, Sequence(numbers.Renumber(List(40, "/hls/x/9_40.ts"))));
    }

    [Fact]
    public void A_restarted_channel_continues_after_the_last_number_given_out()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(12, "/hls/a/9_12.ts", "/hls/b/9_13.ts", "/hls/c/9_14.ts"));

        // Restarted: numbered from 0, under new addresses.
        Assert.Equal(15, Sequence(numbers.Renumber(List(0, "/hls/n/9_0.ts"))));
        Assert.Equal(15, Sequence(numbers.Renumber(List(0, "/hls/n/9_0.ts", "/hls/o/9_1.ts"))));
        Assert.Equal(16, Sequence(numbers.Renumber(List(1, "/hls/o/9_1.ts", "/hls/p/9_2.ts"))));

        // And again, from wherever the numbers got to.
        Assert.Equal(18, Sequence(numbers.Renumber(List(0, "/hls/q/9_0.ts"))));
    }

    [Fact]
    public void A_number_that_goes_back_for_segments_already_listed_is_not_a_restart()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(12, "/hls/a/9_12.ts", "/hls/b/9_13.ts"));

        Assert.Equal(11, Sequence(numbers.Renumber(List(11, "/hls/z/9_11.ts", "/hls/a/9_12.ts", "/hls/b/9_13.ts"))));
    }

    [Fact]
    public void A_playlist_without_a_number_or_without_segments_is_left_alone()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(12, "/hls/a/9_12.ts"));

        const string NoTag = "#EXTM3U\n#EXTINF:10,\n/hls/n/9_0.ts\n";
        Assert.Same(NoTag, numbers.Renumber(NoTag));
        var empty = List(0);
        Assert.Same(empty, numbers.Renumber(empty));
        // Neither counted as the channel going back.
        Assert.Equal(13, Sequence(numbers.Renumber(List(13, "/hls/b/9_13.ts"))));
    }

    [Fact]
    public void It_says_whether_the_channel_listed_something_new()
    {
        var numbers = new RestartNumbers();
        Assert.True(numbers.Advanced);

        numbers.Renumber(List(12, "/hls/a/9_12.ts", "/hls/b/9_13.ts"));
        Assert.True(numbers.Advanced);
        numbers.Renumber(List(12, "/hls/a/9_12.ts", "/hls/b/9_13.ts"));
        Assert.False(numbers.Advanced);
        numbers.Renumber(List(13, "/hls/b/9_13.ts"));
        Assert.False(numbers.Advanced); // only dropped the oldest
        numbers.Renumber(List(13, "/hls/b/9_13.ts", "/hls/c/9_14.ts"));
        Assert.True(numbers.Advanced);
        numbers.Renumber("#EXTM3U\n");
        Assert.True(numbers.Advanced); // can't be told
    }

    [Fact]
    public void A_restart_that_reuses_the_same_names_is_still_a_restart()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(1, "s_1.ts", "s_2.ts", "s_3.ts"));

        // Restarted from 0 with the names it had: s_1.ts sits at number 1 again, but it isn't as long as it was.
        Assert.Equal(4, Sequence(numbers.Renumber(List(0, "s_0.ts", "s_1.ts").Replace("#EXTINF:10,", "#EXTINF:9.6,"))));
        Assert.True(numbers.Restarted);
        Assert.True(numbers.Advanced);

        numbers = new RestartNumbers();
        numbers.Renumber(List(5, "s_5.ts", "s_6.ts", "s_7.ts"));
        Assert.Equal(8, Sequence(numbers.Renumber(List(0, "s_0.ts", "s_1.ts"))));
        Assert.True(numbers.Advanced);
        // The new run then reaches the names the old one had: new segments, numbered on from the restart.
        Assert.Equal(12, Sequence(numbers.Renumber(List(4, "s_4.ts", "s_5.ts", "s_6.ts"))));
        Assert.Equal(13, Sequence(numbers.Renumber(List(5, "s_5.ts", "s_6.ts", "s_7.ts"))));
        Assert.True(numbers.Advanced);
    }

    [Fact]
    public void It_reads_the_target_duration()
    {
        var numbers = new RestartNumbers();
        Assert.Null(numbers.TargetDuration);

        numbers.Renumber("#EXTM3U\n#EXT-X-TARGETDURATION:20\n#EXT-X-MEDIA-SEQUENCE:3\n#EXTINF:20,\na.ts\n");
        Assert.Equal(TimeSpan.FromSeconds(20), numbers.TargetDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), PortalitoProxyService.StallAfter(numbers.TargetDuration));
        Assert.Equal(PortalitoProxyService.XtreamStallAfter, PortalitoProxyService.StallAfter(TimeSpan.FromSeconds(10)));
        Assert.Equal(PortalitoProxyService.XtreamStallAfter, PortalitoProxyService.StallAfter(null));
    }

    [Fact]
    public void A_new_session_that_starts_a_segment_or_two_behind_is_the_same_run()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(100, "/hls/a/9_100.ts", "/hls/b/9_101.ts", "/hls/c/9_102.ts"));

        // Other addresses around the same files, one segment behind.
        var behind = List(99, "/hls/x/9_99.ts", "/hls/y/9_100.ts", "/hls/z/9_101.ts");
        Assert.Same(behind, numbers.Renumber(behind));
        Assert.False(numbers.Restarted);
        Assert.Equal(102, Sequence(numbers.Renumber(List(102, "/hls/q/9_102.ts", "/hls/r/9_103.ts"))));
    }

    [Fact]
    public void A_playlist_with_two_numbers_is_left_alone_and_not_taken_for_a_stall()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(5, "a.ts"));
        numbers.Renumber(List(5, "a.ts"));
        Assert.False(numbers.Advanced);

        var twice = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:5\n#EXT-X-MEDIA-SEQUENCE:6\n#EXTINF:10,\na.ts\n";
        Assert.Same(twice, numbers.Renumber(twice));
        Assert.True(numbers.Advanced);
    }

    [Fact]
    public void A_young_channel_that_restarts_from_the_same_first_number_is_a_restart()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(0, "s_0.ts", "s_1.ts", "s_2.ts"));

        Assert.Equal(3, Sequence(numbers.Renumber(List(0, "s_0.ts").Replace("#EXTINF:10,", "#EXTINF:8.4,"))));
        Assert.True(numbers.Restarted);
    }

    [Fact]
    public void Carriage_returns_are_kept()
    {
        var numbers = new RestartNumbers();
        numbers.Renumber(List(5, "/hls/a/9_5.ts").Replace("\n", "\r\n"));

        var restarted = numbers.Renumber(List(0, "/hls/n/9_0.ts").Replace("\n", "\r\n"));
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:6\r\n", restarted);
    }
}
