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
    public void An_app_without_subtitle_profiles_gets_the_one()
        => Assert.Equal(SubtitleDeliveryMethod.Hls, Assert.Single(StreamSubtitlesFilter.InStream(null)).Method);
}
