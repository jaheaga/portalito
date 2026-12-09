using System.Globalization;
using Jellyfin.Plugin.Portalito.Proxy;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class LiveSequencerTests
{
    private static readonly Uri Base = new("http://cdn.test/live/chan1.m3u8");

    private static string Playlist(long sequence, params string[] segments)
        => "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:" + sequence.ToString(CultureInfo.InvariantCulture) + "\n"
           + string.Concat(segments.Select(s => "#EXTINF:5.0,\n" + s + "?token=" + Guid.NewGuid().ToString("N") + "\n"));

    private static long Sequence(string playlist)
        => long.Parse(playlist.Split('\n').Single(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))["#EXT-X-MEDIA-SEQUENCE:".Length..], CultureInfo.InvariantCulture);

    [Fact]
    public void The_first_playlist_keeps_the_cdns_number_and_new_segments_follow_on()
    {
        var sequencer = new LiveSequencer();

        Assert.Equal(100, Sequence(sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base)));
        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(101, "b.ts", "c.ts", "d.ts"), Base)));
        Assert.Equal(102, Sequence(sequencer.Renumber(Playlist(102, "c.ts", "d.ts", "e.ts"), Base)));
    }

    [Fact]
    public void A_cdn_number_one_too_high_for_the_same_files_no_longer_repeats_a_segment()
    {
        // Measured 2026-12-08: the same files listed one number higher, so ffmpeg took a segment it had read in full as
        // the next one and fed its audio again.
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base);

        Assert.Equal(100, Sequence(sequencer.Renumber(Playlist(101, "a.ts", "b.ts", "c.ts"), Base)));
        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(103, "b.ts", "c.ts", "d.ts"), Base)));
    }

    [Fact]
    public void A_cdn_number_one_too_low_no_longer_skips_a_segment()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base);

        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(100, "b.ts", "c.ts", "d.ts"), Base)));
    }

    [Fact]
    public void A_list_that_moved_on_entirely_continues_after_the_last_number()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base);

        // A stall, or a renewed session whose CDN numbers from scratch: nothing listed was seen before.
        Assert.Equal(103, Sequence(sequencer.Renumber(Playlist(7, "x.ts", "y.ts"), Base)));
        Assert.Equal(104, Sequence(sequencer.Renumber(Playlist(8, "y.ts", "z.ts"), Base)));
    }

    [Fact]
    public void Segments_are_told_apart_by_their_uri_without_the_query_and_everything_else_passes_through()
    {
        var sequencer = new LiveSequencer();
        var first = sequencer.Renumber(Playlist(5, "http://cdn.test/live/a.ts", "b.ts"), Base);
        var again = sequencer.Renumber(Playlist(9, "a.ts", "http://cdn.test/live/b.ts"), Base); // same files, other spelling

        Assert.Equal(5, Sequence(again));
        Assert.Contains("#EXT-X-TARGETDURATION:6", again, StringComparison.Ordinal);
        Assert.Equal(first.Split('\n').Length, again.Split('\n').Length);
    }

    [Fact]
    public void A_playlist_without_a_sequence_tag_or_segments_is_left_alone()
    {
        var sequencer = new LiveSequencer();
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nvariant.m3u8\n";
        const string empty = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:4\n";

        Assert.Equal(master, sequencer.Renumber(master, Base));
        Assert.Equal(empty, sequencer.Renumber(empty, Base));
    }

    [Fact]
    public void Only_the_latest_segments_are_remembered()
    {
        var sequencer = new LiveSequencer();
        for (var i = 0; i < LiveSequencer.Remembered + 50; i++)
        {
            sequencer.Renumber(Playlist(i, $"s{i}.ts"), Base);
        }

        // The oldest is forgotten; listed again it is taken as new and numbered after the last one.
        Assert.Equal(LiveSequencer.Remembered + 50, Sequence(sequencer.Renumber(Playlist(0, "s0.ts"), Base)));
    }
}
