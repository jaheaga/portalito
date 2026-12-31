using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Model.Dlna;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class StreamSubtitlesFilterTests
{
    [Theory]
    [InlineData("ana, Luis", "luis", true)]
    [InlineData("ana; Luis", "ANA", true)]
    [InlineData("ana", "luis", false)]
    [InlineData("*", "anyone", true)]
    [InlineData("ana, *", "luis", true)]
    [InlineData("", "ana", false)]
    [InlineData(null, "ana", false)]
    public void The_list_names_people_or_everyone(string? list, string user, bool expected)
        => Assert.Equal(expected, StreamSubtitlesFilter.Includes(list, user));

    [Fact]
    public void Text_subtitles_are_only_taken_inside_the_stream()
    {
        var profiles = new[]
        {
            new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.External },
            new SubtitleProfile { Format = "vtt", Method = SubtitleDeliveryMethod.External },
            new SubtitleProfile { Format = "ass,ssa", Method = SubtitleDeliveryMethod.External },
            new SubtitleProfile { Format = "vtt", Method = SubtitleDeliveryMethod.Hls },
            new SubtitleProfile { Format = "pgssub", Method = SubtitleDeliveryMethod.External },
            new SubtitleProfile { Format = "sub", Method = SubtitleDeliveryMethod.External },
            new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.Embed },
            new SubtitleProfile { Format = "pgssub", Method = SubtitleDeliveryMethod.Encode },
        };

        var result = StreamSubtitlesFilter.InStream(profiles);

        Assert.Equal(
            new[] { ("vtt", SubtitleDeliveryMethod.Hls), ("pgssub", SubtitleDeliveryMethod.External), ("sub", SubtitleDeliveryMethod.External), ("srt", SubtitleDeliveryMethod.Embed), ("pgssub", SubtitleDeliveryMethod.Encode) },
            result.Select(p => (p.Format!, p.Method)));
    }

    [Fact]
    public void Only_an_app_that_plays_as_hls_is_changed()
    {
        static DeviceProfile With(params (DlnaProfileType Type, Jellyfin.Data.Enums.MediaStreamProtocol Protocol)[] t)
            => new() { TranscodingProfiles = t.Select(x => new TranscodingProfile { Type = x.Type, Protocol = x.Protocol }).ToArray() };

        Assert.True(StreamSubtitlesFilter.PlaysAsHls(With((DlnaProfileType.Video, Jellyfin.Data.Enums.MediaStreamProtocol.hls), (DlnaProfileType.Audio, Jellyfin.Data.Enums.MediaStreamProtocol.http))));
        Assert.False(StreamSubtitlesFilter.PlaysAsHls(With((DlnaProfileType.Video, Jellyfin.Data.Enums.MediaStreamProtocol.http))));
        Assert.False(StreamSubtitlesFilter.PlaysAsHls(With((DlnaProfileType.Video, Jellyfin.Data.Enums.MediaStreamProtocol.hls), (DlnaProfileType.Video, Jellyfin.Data.Enums.MediaStreamProtocol.http))));
        Assert.False(StreamSubtitlesFilter.PlaysAsHls(new DeviceProfile()));
    }

    [Fact]
    public void Only_a_title_with_a_length_and_text_subtitle_files_fits()
    {
        static MediaBrowser.Model.Entities.MediaStream Sub(string codec, bool external) => new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, Codec = codec, IsExternal = external };
        var video = new MediaBrowser.Model.Entities.MediaStream { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Codec = "hevc" };

        Assert.True(StreamSubtitlesFilter.Fits(10, new[] { video, Sub("subrip", true), Sub("webvtt", true) }));
        Assert.False(StreamSubtitlesFilter.Fits(null, new[] { video, Sub("subrip", true) }));
        Assert.False(StreamSubtitlesFilter.Fits(0, new[] { video, Sub("subrip", true) }));
        Assert.False(StreamSubtitlesFilter.Fits(10, new[] { video }));
        Assert.False(StreamSubtitlesFilter.Fits(10, new[] { video, Sub("subrip", true), Sub("subrip", false) }));
        Assert.False(StreamSubtitlesFilter.Fits(10, new[] { video, Sub("pgssub", true) }));
    }

    [Fact]
    public void Text_is_rewritten_only_where_it_holds_what_is_replaced()
    {
        var vtt = System.Text.Encoding.UTF8.GetBytes("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n00:20:29.833 --> 00:20:30.750\n¿Y papá?\n");

        var fixedVtt = StreamSubtitlesFilter.Replace(vtt, "X-TIMESTAMP-MAP=MPEGTS:900000,", "X-TIMESTAMP-MAP=MPEGTS:0,");

        Assert.Equal("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000\n\n00:20:29.833 --> 00:20:30.750\n¿Y papá?\n", System.Text.Encoding.UTF8.GetString(fixedVtt!));
        Assert.Null(StreamSubtitlesFilter.Replace(fixedVtt!, "X-TIMESTAMP-MAP=MPEGTS:900000,", "X-TIMESTAMP-MAP=MPEGTS:0,"));
    }

    [Theory]
    [InlineData("mp4", "1", true, true, true)]
    [InlineData("MP4", "0", true, true, true)]
    [InlineData("ts", "1", true, true, false)]
    [InlineData(null, "1", true, true, false)]
    [InlineData("mp4", "-1", true, true, false)]
    [InlineData("mp4", null, true, true, false)]
    [InlineData("mp4", "1", false, true, false)]
    [InlineData("mp4", "1", true, false, false)]
    public void Only_a_listed_persons_fmp4_stream_of_a_plugin_title_with_a_subtitle_is_retimed(string? container, string? subtitle, bool listed, bool ours, bool expected)
        => Assert.Equal(expected, StreamSubtitlesFilter.MarksMaster(container, subtitle, listed, ours));

    [Theory]
    [InlineData("mov:ABC", "ABC")]
    [InlineData("epi:SHOW:EP1", "EP1")]
    [InlineData("shw:SHOW", null)]
    [InlineData("lch:CODE", null)]
    [InlineData("xmov:12:mkv", null)]
    [InlineData(null, null)]
    public void A_channel_item_plays_the_portal_content_it_names(string? externalId, string? expected)
        => Assert.Equal(expected, StreamSubtitlesFilter.ContentId(externalId));

    [Theory]
    [InlineData("DynamicHls", "GetMasterHlsVideoPlaylist", StreamSubtitlesFilter.TimeMapStep.Master)]
    [InlineData("Subtitle", "GetSubtitlePlaylist", StreamSubtitlesFilter.TimeMapStep.SubtitlePlaylist)]
    [InlineData("Subtitle", "GetSubtitleWithTicks", StreamSubtitlesFilter.TimeMapStep.Piece)]
    [InlineData("Subtitle", "GetSubtitle", StreamSubtitlesFilter.TimeMapStep.Piece)]
    [InlineData("DynamicHls", "GetVariantHlsVideoPlaylist", null)]
    public void The_steps_of_the_subtitles_way_are_known(string controller, string action, StreamSubtitlesFilter.TimeMapStep? expected)
        => Assert.Equal(expected, StreamSubtitlesFilter.TimeMapFix(new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor { ControllerName = controller, ActionName = action }));

    [Theory]
    [InlineData("Jellyfin Web", "LG Smart TV", "Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36", false)]
    [InlineData("Jellyfin for WebOS", "TV", null, false)]
    [InlineData("Jellyfin Web", "Samsung TV", "Mozilla/5.0 (SMART-TV; Linux; Tizen 6.0)", false)]
    [InlineData("Jellyfin Web", "Firefox", "Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0", true)]
    [InlineData("Wholphin", "Living room", "okhttp/4.12.0", true)]
    [InlineData("Jellyfin Roku", "Roku Streaming Stick  (3810X)", "Roku/DVP-16.0 (16.0.4.853-50)", false)]
    [InlineData("Jellyfin Roku", "Living room", null, false)]
    public void A_tv_app_on_a_browser_engine_keeps_its_subtitles_as_files(string client, string device, string? userAgent, bool expected)
        => Assert.Equal(expected, StreamSubtitlesFilter.TakesStreamSubtitles(client, device, userAgent));

    [Fact]
    public void An_app_without_subtitle_profiles_gets_the_one()
        => Assert.Equal(SubtitleDeliveryMethod.Hls, Assert.Single(StreamSubtitlesFilter.InStream(null)).Method);

    [Fact]
    public void Web_cues_are_raised_to_the_third_line_counting_their_extra_lines()
    {
        const string piece = "WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000\n\n00:01:10.237 --> 00:01:11.906\n¿Duke?\n\n00:01:14.449 --> 00:01:16.535\nBueno, lamento molestarte,\npero Sam Verdreaux llamó.\n";

        var lifted = StreamSubtitlesFilter.Lift(piece);

        Assert.Equal(
            "WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000\n\n00:01:10.237 --> 00:01:11.906 line:-3\n¿Duke?\n\n00:01:14.449 --> 00:01:16.535 line:-4\nBueno, lamento molestarte,\npero Sam Verdreaux llamó.\n",
            lifted);
    }

    [Fact]
    public void A_cue_that_already_has_a_line_or_a_piece_without_cues_is_left_alone()
    {
        Assert.Null(StreamSubtitlesFilter.Lift("WEBVTT\n\n00:00:01.000 --> 00:00:02.000 line:0\nArriba\n"));
        Assert.Null(StreamSubtitlesFilter.Lift("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:0,LOCAL:00:00:00.000\n\n"));
    }

    [Fact]
    public void Windows_line_ends_and_other_cue_settings_are_kept()
        => Assert.Equal(
            "WEBVTT\n\n00:00:01.000 --> 00:00:02.000 align:center line:-3\nHola\n",
            StreamSubtitlesFilter.Lift("WEBVTT\r\n\r\n00:00:01.000 --> 00:00:02.000 align:center\r\nHola\r\n"));

    [Fact]
    public void Cue_ids_positions_and_empty_cues_are_handled()
        => Assert.Equal(
            "WEBVTT\n\n7\n00:00:01.000 --> 00:00:02.000 position:20% line:-3\nHola\n\n00:00:03.000 --> 00:00:04.000 line:-3\n\n00:00:05.000 --> 00:00:06.000 line:-3\nAdiós\n",
            StreamSubtitlesFilter.Lift("WEBVTT\n\n7\n00:00:01.000 --> 00:00:02.000 position:20%\nHola\n\n00:00:03.000 --> 00:00:04.000\n\n00:00:05.000 --> 00:00:06.000\nAdiós\n"));
}
