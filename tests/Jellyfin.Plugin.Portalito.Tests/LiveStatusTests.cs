using Jellyfin.Plugin.Portalito.Live;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class LiveStatusTests
{
    [Theory]
    [InlineData("/usr/lib/jellyfin-ffmpeg/ffmpeg -analyzeduration 3000000 -i http://127.0.0.1:8096/Portalito/tv/cyx_123.m3u8?s=abc -map 0", "cyx_123")]
    [InlineData("ffmpeg -i http://127.0.0.1:8096/Portalito/xtv/281116.m3u8?s=abc -c:v copy", "x281116")]
    [InlineData("ffmpeg -i \"http://127.0.0.1:8096/Portalito/live/cyx_9.m3u8?e=1&s=2\"", "cyx_9")]
    [InlineData("ffmpeg -i http://127.0.0.1:8096/Portalito/xlive/77.m3u8?e=1&s=2", "x77")]
    [InlineData("ffmpeg -i file:/media/movie.mkv", null)]
    public void The_channel_an_ffmpeg_reads_comes_from_its_input(string command, string? code)
    {
        Assert.Equal(code, ProcCpu.ChannelOf(command));
    }

    [Fact]
    public void The_activity_keeps_the_newest_entries_first_up_to_its_capacity()
    {
        LiveActivity.Clear();
        for (var i = 0; i < LiveActivity.Capacity + 5; i++)
        {
            LiveActivity.Add(LiveActivityKind.Identity, "c" + i, "toma la identidad 1");
        }

        var recent = LiveActivity.Recent();
        Assert.Equal(LiveActivity.Capacity, recent.Count);
        Assert.Equal("c" + (LiveActivity.Capacity + 4), recent[0].Channel);
        LiveActivity.Clear();
    }
}
