using System.Globalization;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Following;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TsKeyframesTests
{
    private const int Video = 256;
    private const int Pmt = 32;

    // A synthetic transport stream: a filler packet, PAT, PMT (HEVC on PID 256, AAC on 257), then video packets every
    // `step` seconds, a keyframe (random_access_indicator + PES with PTS) at each of `keyAt`, others plain.
    private static byte[] Stream(double[] times, ISet<int> keyAt)
    {
        var packets = new List<byte[]> { Packet(0x1fff, false, null, null), Pat(), PmtPacket() };
        for (var i = 0; i < times.Length; i++)
        {
            var pts = (long)Math.Round((times[i] + 1.5) * 90000);
            packets.Add(keyAt.Contains(i) ? Packet(Video, true, true, pts) : Packet(Video, true, null, pts));
            packets.Add(Packet(257, true, null, pts));
        }

        return packets.SelectMany(p => p).ToArray();
    }

    private static byte[] Packet(int pid, bool start, bool? randomAccess, long? pts)
    {
        var p = Enumerable.Repeat((byte)0xff, 188).ToArray();
        p[0] = 0x47;
        p[1] = (byte)((start ? 0x40 : 0) | (pid >> 8));
        p[2] = (byte)pid;
        var at = 4;
        if (randomAccess is not null)
        {
            p[3] = 0x30;
            p[4] = 1;
            p[5] = 0x40;
            at = 6;
        }
        else
        {
            p[3] = 0x10;
        }

        if (pts is { } t)
        {
            byte[] pes = [0, 0, 1, 0xe0, 0, 0, 0x80, 0x80, 5, (byte)(0x21 | ((t >> 29) & 0x0e)), (byte)(t >> 22), (byte)(((t >> 14) & 0xfe) | 1), (byte)(t >> 7), (byte)(((t << 1) & 0xfe) | 1)];
            pes.CopyTo(p, at);
        }

        return p;
    }

    private static byte[] Pat()
    {
        var p = Packet(0, true, null, null);
        byte[] section = [0, 0x00, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, (byte)(0xe0 | (Pmt >> 8)), (byte)Pmt, 0, 0, 0, 0];
        section.CopyTo(p, 4);
        return p;
    }

    private static byte[] PmtPacket()
    {
        var p = Packet(Pmt, true, null, null);
        byte[] section = [0, 0x02, 0xb0, 23, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0, 0x0f, 0xe1, 0x01, 0xf0, 0, 0x24, 0xe1, 0x00, 0xf0, 0, 0, 0, 0, 0];
        section.CopyTo(p, 4);
        return p;
    }

    [Fact]
    public void Keyframes_are_found_by_their_random_access_flag_with_their_times()
    {
        var times = Enumerable.Range(0, 40).Select(i => i * 0.5).ToArray();
        var data = Stream(times, new HashSet<int> { 0, 7, 20, 31 });

        var scanner = new TsKeyframeScanner();
        scanner.Feed(data, 0);
        var index = scanner.Build(data.Length)!;

        Assert.True(index.Usable);
        Assert.Equal(188, index.TableOffset);
        Assert.Equal(376, index.TableLength);
        Assert.Equal(new[] { 0.0, 3.5, 10.0, 15.5 }, index.Times.Select(t => Math.Round(t, 3)));
        Assert.Equal(new long[] { 3 * 188, (3 + 14) * 188, (3 + 40) * 188, (3 + 62) * 188 }, index.Offsets);
    }

    [Fact]
    public void Ranges_read_apart_give_the_same_index()
    {
        var times = Enumerable.Range(0, 60).Select(i => i * 0.5).ToArray();
        var data = Stream(times, new HashSet<int> { 0, 9, 21, 40, 52 });
        var whole = new TsKeyframeScanner();
        whole.Feed(data, 0);

        var first = new TsKeyframeScanner();
        var cut = 188 * 30;
        first.Feed(data.AsSpan(0, cut), 0);
        var rest = first.ForRange();
        rest.Feed(data.AsSpan(cut), cut);

        Assert.Equal(whole.Build(data.Length)!.Offsets, first.Build(data.Length, new[] { rest })!.Offsets);
        Assert.Equal(whole.Build(data.Length)!.Times, first.Build(data.Length, new[] { rest })!.Times);
    }

    [Fact]
    public void A_stream_without_tables_has_no_index()
    {
        var scanner = new TsKeyframeScanner();
        scanner.Feed(Packet(Video, true, true, 90000), 0);
        Assert.False(scanner.HasTables);
        Assert.Null(scanner.Build(188));
    }

    [Fact]
    public void The_playlist_cuts_parts_of_about_six_seconds_on_keyframes_as_byte_ranges()
    {
        var index = new TsKeyframeIndex(10_000, 188, 376, new long[] { 564, 1000, 2000, 3000, 4000 }, new[] { 0.0, 2.0, 6.5, 9.0, 13.0 });

        var playlist = index.Playlist("http://srv/p.ts?s=x");
        var lines = playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains("#EXT-X-MAP:URI=\"http://srv/p.ts?s=x\",BYTERANGE=\"376@188\"", lines);
        Assert.Equal(new[] { "#EXT-X-BYTERANGE:2000@0", "#EXT-X-BYTERANGE:2000@2000", "#EXT-X-BYTERANGE:6000@4000" }, lines.Where(l => l.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal)));
        Assert.Equal(new[] { 6.5, 6.5, 4.0 }, lines.Where(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal)).Select(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture)));
        Assert.Equal("#EXT-X-ENDLIST", lines[^1]);
        Assert.Contains("#EXT-X-TARGETDURATION:7", lines);
    }

    [Theory]
    [InlineData("Wholphin", true)]
    [InlineData("wholphin", true)]
    [InlineData("Jellyfin for Android TV", false)]
    [InlineData("Jellyfin Web", false)]
    [InlineData(null, false)]
    public void Only_wholphin_plays_the_direct_playlist(string? client, bool expected)
        => Assert.Equal(expected, DirectHlsFilter.IsWholphin(client));

    [Theory]
    [InlineData("h264", false, true)]
    [InlineData("HEVC", false, true)]
    [InlineData("h264", true, false)] // interlaced: the server's copy is deinterlaced
    [InlineData("mpeg2video", false, false)]
    [InlineData(null, false, false)]
    public void A_live_channel_is_handed_over_only_with_a_picture_the_app_decodes(string? codec, bool interlaced, bool expected)
    {
        var source = new MediaBrowser.Model.Dto.MediaSourceInfo
        {
            MediaStreams = new List<MediaBrowser.Model.Entities.MediaStream>
            {
                new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Codec = "aac" },
                new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Codec = codec, IsInterlaced = interlaced },
            },
        };
        Assert.Equal(expected, DirectHlsFilter.PlaysDirectly(source));

        // A channel the server hasn't read (no streams, or sound alone) plays as before.
        Assert.False(DirectHlsFilter.PlaysDirectly(new MediaBrowser.Model.Dto.MediaSourceInfo()));
        source.MediaStreams = source.MediaStreams.Take(1).ToList();
        Assert.False(DirectHlsFilter.PlaysDirectly(source));
    }

    [Theory]
    [InlineData("/videos/1/master.m3u8?DeviceId=d&VideoBitrate=104729600&AudioBitrate=128000&SegmentContainer=ts", "/videos/1/master.m3u8?DeviceId=d&VideoBitrate=20000000&AudioBitrate=128000&SegmentContainer=ts")]
    [InlineData("/videos/1/master.m3u8?videobitrate=104729600&MaxStreamingBitrate=104857600", "/videos/1/master.m3u8?videobitrate=20000000&MaxStreamingBitrate=20000000")]
    [InlineData("/videos/1/master.m3u8?VideoBitrate=8000000&AudioBitrate=128000", "/videos/1/master.m3u8?VideoBitrate=8000000&AudioBitrate=128000")] // already under
    [InlineData("/videos/1/master.m3u8?AudioBitrate=128000000", "/videos/1/master.m3u8?AudioBitrate=128000000")] // only the video's
    [InlineData("/videos/1/master.m3u8?VideoBitrate=abc", "/videos/1/master.m3u8?VideoBitrate=abc")]
    [InlineData("/videos/1/master.m3u8", "/videos/1/master.m3u8")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void A_live_channels_encoding_address_is_capped_at_its_bitrate(string? url, string? expected)
        => Assert.Equal(expected, LiveBitrateFilter.Capped(url, 20_000_000));

    [Theory]
    [InlineData(10_000_000d, 20_000_000L, 15_000_000L)] // the 1080p channel: one and a half times its own
    [InlineData(3_000_000d, 20_000_000L, 4_500_000L)]
    [InlineData(2_000_000d, 20_000_000L, 4_000_000L)]
    [InlineData(500_000d, 20_000_000L, 4_000_000L)] // never under the floor
    [InlineData(30_000_000d, 20_000_000L, 20_000_000L)] // never over the ceiling
    [InlineData(null, 20_000_000L, 20_000_000L)] // not measured: the ceiling
    [InlineData(0d, 20_000_000L, 20_000_000L)]
    [InlineData(500_000d, 1_000_000L, 1_000_000L)] // a ceiling under the floor wins
    public void A_live_channel_is_encoded_near_its_own_bitrate(double? measured, long ceiling, long expected)
        => Assert.Equal(expected, LiveBitrateFilter.Target(measured, ceiling));

    [Fact]
    public void A_playlists_segments_come_with_their_lengths()
    {
        var timed = Jellyfin.Plugin.Portalito.Proxy.HlsRewriter.TimedSegments(
            "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXTINF:2.999,\na.ts\n#EXTINF:3 tvg-id=\"x\",title\nb.ts\n#EXTINF:-1,\nc.ts\nd.ts\n#EXTINF:nan,\ne.ts\n",
            new Uri("http://panel.test/hls/list.m3u8"));
        Assert.Equal(
            new (string, double?)[] { ("http://panel.test/hls/a.ts", 2.999), ("http://panel.test/hls/b.ts", 3), ("http://panel.test/hls/c.ts", null), ("http://panel.test/hls/d.ts", null), ("http://panel.test/hls/e.ts", null) },
            timed);
    }

    private sealed class FakePlaybackInfoDto
    {
        public bool? EnableDirectPlay { get; set; }
    }

    [Fact]
    public void An_app_falling_back_from_direct_play_is_not_sent_the_playlist_again()
    {
        Assert.False(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?>()));
        Assert.False(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["playbackInfoDto"] = new FakePlaybackInfoDto() }));
        Assert.False(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["playbackInfoDto"] = new FakePlaybackInfoDto { EnableDirectPlay = true } }));
        Assert.True(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["playbackInfoDto"] = new FakePlaybackInfoDto { EnableDirectPlay = false } }));
        Assert.True(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["enableDirectPlay"] = false, ["playbackInfoDto"] = new FakePlaybackInfoDto { EnableDirectPlay = true } }));
        Assert.False(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["enableDirectPlay"] = true, ["playbackInfoDto"] = new FakePlaybackInfoDto { EnableDirectPlay = false } }));
        Assert.False(DirectHlsFilter.RefusesDirectPlay(new Dictionary<string, object?> { ["enableDirectPlay"] = null, ["playbackInfoDto"] = null }));
    }

    [Fact]
    public void The_public_address_is_the_requests_and_raw_forwarded_headers_are_not_read()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString("media.example.org");
        context.Request.Headers["X-Forwarded-Host"] = "evil.example.org";
        Assert.Equal("https://media.example.org", DirectHlsFilter.PublicBase(context.Request));
    }

    [Fact]
    public void A_clock_that_wraps_is_unwrapped_and_a_step_back_leaves_no_index()
    {
        // Built by hand: keyframes at PTS near the 33-bit wrap.
        var wrap = 1L << 33;
        var data = new List<byte>();
        data.AddRange(Packet(0x1fff, false, null, null));
        data.AddRange(Pat());
        data.AddRange(PmtPacket());
        foreach (var pts in new[] { wrap - 90000, wrap - 45000, 45000 })
        {
            data.AddRange(Packet(Video, true, true, pts));
        }

        var scanner = new TsKeyframeScanner();
        scanner.Feed(data.ToArray(), 0);
        Assert.Equal(new[] { 0.0, 0.5, 1.5 }, scanner.Build(data.Count)!.Times.Select(t => Math.Round(t, 3)));

        var back = new List<byte>(data.Take(3 * 188));
        foreach (var pts in new[] { 900000L, 990000L, 450000L })
        {
            back.AddRange(Packet(Video, true, true, pts));
        }

        var spliced = new TsKeyframeScanner();
        spliced.Feed(back.ToArray(), 0);
        Assert.Null(spliced.Build(back.Count));
    }

    [Fact]
    public void Subtitle_files_get_their_own_address_for_a_direct_play()
    {
        var source = new MediaBrowser.Model.Dto.MediaSourceInfo
        {
            Id = "abc",
            MediaStreams =
            [
                new MediaBrowser.Model.Entities.MediaStream { Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, Index = 2, Codec = "subrip", IsExternal = true, DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Hls },
                new MediaBrowser.Model.Entities.MediaStream { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Index = 0, Codec = "hevc" },
            ],
        };
        var item = Guid.NewGuid();

        DirectHlsFilter.SubtitlesAsFiles(source, item);

        Assert.Equal(MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External, source.MediaStreams[0].DeliveryMethod);
        Assert.Equal($"/Videos/{item}/abc/Subtitles/2/0/Stream.srt", source.MediaStreams[0].DeliveryUrl);
        Assert.Null(source.MediaStreams[1].DeliveryUrl);
    }

    [Fact]
    public void The_direct_playlist_urls_verify_and_are_not_interchangeable()
    {
        var signer = new Proxy.ProxyUrlSigner("secret", "http://127.0.0.1:8096", TimeProvider.System);
        var list = signer.VodHlsUrl("https://media.example.org", "C1", "S1");
        var parts = signer.VodPartsUrl("https://media.example.org", "C1", "S1");
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(list).Query);
        var pq = System.Web.HttpUtility.ParseQueryString(new Uri(parts).Query);

        Assert.StartsWith("https://media.example.org/Portalito/vodhls/C1.m3u8?", list);
        Assert.StartsWith("https://media.example.org/Portalito/vodts/C1.ts?", parts);
        Assert.True(signer.VerifyVodHls("C1", "S1", "https://media.example.org", q["s"]));
        Assert.False(signer.VerifyVodHls("C1", "S1", "https://evil.example.org", q["s"]));
        Assert.True(signer.VerifyVodParts("C1", "S1", pq["s"]));
        Assert.False(signer.VerifyVodParts("C1", "S1", q["s"]));
        Assert.False(signer.VerifyPlay("C1", "S1", pq["s"]));
    }
}
