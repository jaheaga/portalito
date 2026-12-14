using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Live;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TsAvSkewTests
{
    private const int Video = 256;
    private const int Audio = 257;
    private const int Pmt = 32;
    private const long Wrap = 1L << 33;

    // A synthetic live segment: filler, PAT, PMT (AAC on 257 listed first, HEVC on 256), then a video and an audio PES.
    internal static byte[] Segment(long? videoPts, long? audioPts, bool withAudio = true)
    {
        var packets = new List<byte[]> { Packet(0x1fff, false, null), Pat(), PmtPacket(withAudio) };
        packets.Add(Packet(Video, true, videoPts));
        packets.Add(Packet(Video, false, null));
        packets.Add(Packet(Audio, true, audioPts));
        return packets.SelectMany(p => p).ToArray();
    }

    private static byte[] Packet(int pid, bool start, long? pts)
    {
        var p = Enumerable.Repeat((byte)0xff, 188).ToArray();
        p[0] = 0x47;
        p[1] = (byte)((start ? 0x40 : 0) | (pid >> 8));
        p[2] = (byte)pid;
        p[3] = 0x10;
        if (pts is { } t)
        {
            byte[] pes = [0, 0, 1, 0xe0, 0, 0, 0x80, 0x80, 5, (byte)(0x21 | ((t >> 29) & 0x0e)), (byte)(t >> 22), (byte)(((t >> 14) & 0xfe) | 1), (byte)(t >> 7), (byte)(((t << 1) & 0xfe) | 1)];
            pes.CopyTo(p, 4);
        }

        return p;
    }

    private static byte[] Pat()
    {
        var p = Packet(0, true, null);
        p[4] = 0; // pointer field
        byte[] section = [0x00, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, (byte)(0xe0 | (Pmt >> 8)), (byte)Pmt, 0, 0, 0, 0];
        section.CopyTo(p, 5);
        return p;
    }

    private static byte[] PmtPacket(bool withAudio)
    {
        var p = Packet(Pmt, true, null);
        p[4] = 0;
        byte[] section = withAudio
            ? [0x02, 0xb0, 23, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0, 0x0f, 0xe1, 0x01, 0xf0, 0, 0x24, 0xe1, 0x00, 0xf0, 0, 0, 0, 0, 0]
            : [0x02, 0xb0, 18, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0, 0x24, 0xe1, 0x00, 0xf0, 0, 0, 0, 0, 0];
        section.CopyTo(p, 5);
        return p;
    }

    [Fact]
    public void Sound_and_picture_stamped_together_measure_near_zero()
    {
        var skew = TsAvSkew.Measure(Segment(5_000 * 90000L, (5_000 * 90000L) - 2700));
        Assert.NotNull(skew);
        Assert.Equal(-0.03, skew!.Value, 3);
        Assert.True(DirectHlsFilter.InStep(skew));
    }

    [Fact]
    public void Sound_stamped_hours_behind_the_picture_is_measured_and_kept_from_direct_play()
    {
        // As measured on an IPTV channel: video at 59,636 s, audio at 49,422 s.
        var skew = TsAvSkew.Measure(Segment((long)(59_636.066 * 90000), (long)(49_422.781 * 90000)));
        Assert.Equal(-10_213.285, skew!.Value, 2);
        Assert.False(DirectHlsFilter.InStep(skew));
    }

    [Fact]
    public void The_clock_wrapping_between_the_two_is_not_a_skew()
    {
        // Video just before the 33-bit clock wraps, audio just after it: half a second apart, not 26 hours.
        var skew = TsAvSkew.Measure(Segment(Wrap - 45000, 0));
        Assert.Equal(0.5, skew!.Value, 3);

        var back = TsAvSkew.Measure(Segment(0, Wrap - 45000));
        Assert.Equal(-0.5, back!.Value, 3);
    }

    [Fact]
    public void A_segment_without_sound_or_without_times_measures_nothing()
    {
        Assert.Null(TsAvSkew.Measure(Segment(90000, 90000, withAudio: false)));
        Assert.Null(TsAvSkew.Measure(Segment(90000, null)));
        Assert.Null(TsAvSkew.Measure(Segment(null, 90000)));
        Assert.Null(TsAvSkew.Measure(new byte[100]));
        Assert.Null(TsAvSkew.Measure(Enumerable.Repeat((byte)0x47, 188 * 4).ToArray()));
    }

    [Fact]
    public void A_channel_not_measured_yet_is_not_played_directly()
    {
        Assert.False(DirectHlsFilter.InStep(null));
        Assert.True(DirectHlsFilter.InStep(DirectHlsFilter.MaxDirectSkew));
        Assert.False(DirectHlsFilter.InStep(-1.5));
    }
}
