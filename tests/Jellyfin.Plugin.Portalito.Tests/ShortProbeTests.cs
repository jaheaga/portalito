using Jellyfin.Plugin.Portalito.Channels;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class ShortProbeTests
{
    private static MediaInfoRequest Request(string? path, int? window = null)
        => new() { MediaSource = new MediaSourceInfo { Path = path, AnalyzeDurationMs = window } };

    [Theory]
    [InlineData("http://127.0.0.1:8096/Portalito/play/ABC123?s=aa", true)]
    [InlineData("http://127.0.0.1:8096/Portalito/vod/ABC123?e=1&s=aa", true)]
    [InlineData("https://server.test/Portalito/vodts/ABC123.ts?s=aa", true)]
    [InlineData("/mnt/media/Movies/A film (2020)/A film.mkv", false)]
    [InlineData("http://127.0.0.1:8096/Portalito/xvod/9.mkv?k=movie", false)]
    [InlineData("http://127.0.0.1:8096/Portalito/live/chan1.m3u8", false)]
    [InlineData(null, false)]
    public void Only_a_portal_titles_file_gets_the_short_window(string? path, bool shortened)
    {
        var request = Request(path);

        ShortProbe.Shorten(request);

        Assert.Equal(shortened ? JellyfinVodTrackProbe.ProbeAnalyzeDurationMs : null, request.MediaSource.AnalyzeDurationMs);
    }

    [Fact]
    public void A_reading_that_names_its_own_window_keeps_it()
    {
        var request = Request("http://127.0.0.1:8096/Portalito/play/ABC123?s=aa", 3000);

        ShortProbe.Shorten(request);

        Assert.Equal(3000, request.MediaSource.AnalyzeDurationMs);
        ShortProbe.Shorten(null);
        ShortProbe.Shorten(new MediaInfoRequest());
    }
}
