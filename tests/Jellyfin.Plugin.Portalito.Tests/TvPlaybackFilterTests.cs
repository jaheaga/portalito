using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Model.Dlna;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TvPlaybackFilterTests
{
    [Theory]
    [InlineData("Jellyfin for WebOS", "LG Smart TV", "", true)]
    [InlineData("Jellyfin Web", "LG Smart TV", "", true)] // the webOS app's embedded web client
    [InlineData("Jellyfin Web", "Chrome", "Mozilla/5.0 (Web0S; Linux/SmartTV) AppleWebKit/537.36", true)]
    [InlineData("Jellyfin Web", "Samsung Smart TV", "", true)]
    [InlineData("Jellyfin Web", "Chrome", "Mozilla/5.0 (SMART-TV; Linux; Tizen 6.0)", true)]
    [InlineData("Wholphin", "Living Room TV", "okhttp/4.12", false)]
    [InlineData("Jellyfin for Android TV", "TV de Sala familiar", "", false)]
    [InlineData("Jellyfin Web", "Firefox", "Mozilla/5.0 (X11; Linux x86_64) Firefox/140.0", false)]
    public void Only_browser_engine_TV_apps_are_treated_as_TVs(string client, string device, string userAgent, bool expected)
        => Assert.Equal(expected, TvPlaybackFilter.IsBrowserTv(client, device, userAgent));

    [Fact]
    public void Video_transcoding_profiles_keep_only_h264_and_audio_ones_are_left_alone()
    {
        var profile = new DeviceProfile
        {
            TranscodingProfiles =
            [
                new TranscodingProfile { Type = DlnaProfileType.Video, VideoCodec = "hevc,h264", Container = "ts" },
                new TranscodingProfile { Type = DlnaProfileType.Audio, AudioCodec = "aac", Container = "mp3" },
            ],
        };

        TvPlaybackFilter.OnlyH264(profile);

        Assert.Equal("h264", profile.TranscodingProfiles[0].VideoCodec);
        Assert.Equal("aac", profile.TranscodingProfiles[1].AudioCodec);
    }
}
