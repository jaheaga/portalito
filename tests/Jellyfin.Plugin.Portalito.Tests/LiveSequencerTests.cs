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
    public void A_steady_cdn_is_followed_as_is()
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
        // the next one and fed its audio again. The shift sticks: later lists carry the same offset.
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base);

        Assert.Equal(100, Sequence(sequencer.Renumber(Playlist(101, "a.ts", "b.ts", "c.ts"), Base)));
        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(102, "b.ts", "c.ts", "d.ts"), Base)));
        Assert.Equal(102, Sequence(sequencer.Renumber(Playlist(103, "c.ts", "d.ts", "e.ts"), Base)));
    }

    [Fact]
    public void A_cdn_number_one_too_low_no_longer_skips_a_segment()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts", "c.ts"), Base);

        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(100, "b.ts", "c.ts", "d.ts"), Base)));
    }

    [Fact]
    public void A_file_is_recognized_by_name_on_another_edge()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(5, "http://edge-a.test/live/ch/a.ts", "http://edge-a.test/live/ch/b.ts"), Base);

        Assert.Equal(5, Sequence(sequencer.Renumber(Playlist(6, "http://edge-b.test/hls/ch/a.ts", "http://edge-b.test/hls/ch/b.ts"), Base)));
    }

    [Fact]
    public void A_recycled_name_far_from_its_old_number_is_ignored()
    {
        // A panel that reuses s0..s9: the names come back ten segments later and mean new files.
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "s0.ts", "s1.ts", "s2.ts"), Base);

        Assert.Equal(110, Sequence(sequencer.Renumber(Playlist(110, "s0.ts", "s1.ts", "s2.ts"), Base)));
    }

    [Fact]
    public void Names_that_change_every_reload_follow_the_cdn()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a-T1.ts", "b-T1.ts"), Base);

        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(101, "b-T2.ts", "c-T2.ts"), Base)));
    }

    [Fact]
    public void A_list_whose_names_cant_be_told_apart_keeps_the_offset()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, "a.ts", "b.ts"), Base);
        sequencer.Renumber(Playlist(101, "a.ts", "b.ts"), Base); // offset -1
        const string byQuery = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:105\n#EXTINF:5,\nseg.ts?n=1\n#EXTINF:5,\nseg.ts?n=2\n";

        Assert.Equal(104, Sequence(sequencer.Renumber(byQuery, Base)));
    }

    [Fact]
    public void Everything_but_the_sequence_passes_through_and_a_list_without_one_is_left_alone()
    {
        var sequencer = new LiveSequencer();
        var first = sequencer.Renumber(Playlist(5, "a.ts", "b.ts"), Base);
        var again = sequencer.Renumber(Playlist(6, "a.ts", "b.ts"), Base);
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nvariant.m3u8\n";

        Assert.Equal(5, Sequence(again));
        Assert.Contains("#EXT-X-TARGETDURATION:6", again, StringComparison.Ordinal);
        Assert.Equal(first.Split('\n').Length, again.Split('\n').Length);
        Assert.Equal(master, sequencer.Renumber(master, Base));
    }

    [Fact]
    public void The_sequence_never_goes_below_zero()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(0, "a.ts"), Base);

        // A lagging edge listing older, unseen files before a: pinning a at index 2 would mean -2, so the CDN's own
        // number is kept instead.
        Assert.Equal(1, Sequence(sequencer.Renumber(Playlist(1, "x.ts", "y.ts", "a.ts"), Base)));
    }

    [Fact]
    public void A_panel_recycling_a_ring_of_names_keeps_moving_on()
    {
        // Names s0..s9 come round every ten segments, three listed at a time: the numbers must go up by one per reload
        // all the way through, the old numbers of recycled names notwithstanding.
        var sequencer = new LiveSequencer();
        var served = new List<long>();
        for (var n = 100; n < 130; n++)
        {
            served.Add(Sequence(sequencer.Renumber(Playlist(n, $"s{n % 10}.ts", $"s{(n + 1) % 10}.ts", $"s{(n + 2) % 10}.ts"), Base)));
        }

        Assert.Equal(Enumerable.Range(100, 30).Select(i => (long)i), served);
    }

    [Fact]
    public void A_number_kept_at_zero_carries_on_in_step_with_the_cdn()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(1, "a.ts"), Base);
        sequencer.Renumber(Playlist(2, "a.ts"), Base); // the same file one higher: offset -1
        const string unnamed0 = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:5,\nx.ts?n=1\n#EXTINF:5,\nx.ts?n=2\n";
        const string unnamed1 = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:5,\nx.ts?n=2\n#EXTINF:5,\nx.ts?n=3\n";

        // The CDN restarted at 0: clamped to 0, and the next list must move on, not repeat 0.
        Assert.Equal(0, Sequence(sequencer.Renumber(unnamed0, Base)));
        Assert.Equal(1, Sequence(sequencer.Renumber(unnamed1, Base)));
    }

    [Fact]
    public void A_lagging_shifted_edge_cannot_renumber_files_already_served()
    {
        // Edge X serves F100..F105 as 100..105; edge Y, a segment behind AND shifted by one, lists F99..F104 at 100.
        string[] F(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"F{i}.ts").ToArray();
        var sequencer = new LiveSequencer();

        Assert.Equal(100, Sequence(sequencer.Renumber(Playlist(100, F(100, 105)), Base)));

        // The known files agree: F99..F104 really are 99..104, whatever number the lagging edge put on them.
        Assert.Equal(99, Sequence(sequencer.Renumber(Playlist(100, F(99, 104)), Base)));
        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(101, F(101, 106)), Base)));
    }

    [Fact]
    public void After_the_cdn_restarts_its_numbering_corrections_work_again()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(50000, "a.ts", "b.ts"), Base);

        // The stream restarted from 0 with new names: served as the CDN numbered it (as without the sequencer), and then
        // the usual one-number shift for the same files is corrected again.
        Assert.Equal(0, Sequence(sequencer.Renumber(Playlist(0, "x.ts", "y.ts"), Base)));
        Assert.Equal(0, Sequence(sequencer.Renumber(Playlist(1, "x.ts", "y.ts"), Base)));
        Assert.Equal(1, Sequence(sequencer.Renumber(Playlist(1, "y.ts", "z.ts"), Base)));
    }

    [Fact]
    public void A_stale_list_that_still_names_known_files_doesnt_wipe_what_was_learned()
    {
        string[] F(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"f{i}.ts").ToArray();
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, F(100, 105)), Base);

        sequencer.Renumber(Playlist(90, F(90, 100)), Base); // an edge cache ten segments behind, still listing f100
        Assert.Equal(101, Sequence(sequencer.Renumber(Playlist(100, F(101, 106)), Base))); // one number low: pinned
    }

    [Fact]
    public void A_shift_on_a_longer_window_is_still_corrected()
    {
        string[] F(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"f{i}.ts").ToArray();
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, F(100, 105)), Base);

        // An edge with a longer window that also numbers one low: f106 must get 106, not the 105 f105 had.
        Assert.Equal(99, Sequence(sequencer.Renumber(Playlist(98, F(99, 106)), Base)));
    }

    [Fact]
    public void An_empty_list_changes_nothing()
    {
        string[] F(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"f{i}.ts").ToArray();
        var sequencer = new LiveSequencer();
        sequencer.Renumber(Playlist(100, F(100, 105)), Base);
        const string empty = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:100\n";

        Assert.Equal(empty, sequencer.Renumber(empty, Base));
        Assert.Equal(100, Sequence(sequencer.Renumber(Playlist(100, F(100, 105)), Base)));
    }

    [Fact]
    public void A_lagging_edge_with_unnamed_segments_is_served_as_numbered()
    {
        var sequencer = new LiveSequencer();
        sequencer.Renumber("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:100\n#EXTINF:5,\nseg.ts?n=1\n#EXTINF:5,\nseg.ts?n=2\n", Base);

        Assert.Equal(96, Sequence(sequencer.Renumber("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:96\n#EXTINF:5,\nseg.ts?n=1\n#EXTINF:5,\nseg.ts?n=2\n", Base)));
    }

    [Fact]
    public void A_channel_keeps_its_numbers_while_watched_and_is_forgotten_once_idle()
    {
        var registry = new LiveSequencers();
        var start = DateTimeOffset.UnixEpoch;
        var sequencer = registry.For("portal:ch", start);

        Assert.Same(sequencer, registry.For("portal:ch", start + TimeSpan.FromMinutes(20)));
        registry.For("portal:other", start + TimeSpan.FromMinutes(20) + LiveSequencers.IdleAfter + TimeSpan.FromSeconds(1));

        Assert.Equal(1, registry.Count);
        Assert.NotSame(sequencer, registry.For("portal:ch", start + TimeSpan.FromHours(2)));
    }
}
