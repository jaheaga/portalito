using Jellyfin.Plugin.Portalito.Portal;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class PortalMeterTests
{
    [Fact]
    public void A_feature_names_itself_for_the_calls_in_its_flow_only()
    {
        Assert.Null(PortalMeter.Feature);
        using (PortalMeter.As("cache"))
        {
            Assert.Equal("cache", PortalMeter.Feature);
            using (PortalMeter.As("warm-up"))
            {
                Assert.Equal("warm-up", PortalMeter.Feature);
            }

            Assert.Equal("cache", PortalMeter.Feature);
        }

        Assert.Null(PortalMeter.Feature);
    }

    [Fact]
    public async Task The_name_follows_the_awaits_of_its_flow_and_not_other_flows()
    {
        async Task<string?> Inner()
        {
            await Task.Yield();
            return PortalMeter.Feature;
        }

        Task<string?> tagged;
        using (PortalMeter.As("track-scan"))
        {
            tagged = Inner();
        }

        Assert.Equal("track-scan", await tagged);
        Assert.Null(await Task.Run(() => PortalMeter.Feature));
    }

    [Theory]
    [InlineData(null, "other")]
    [InlineData("", "other")]
    [InlineData("Portalito-Index/1", "index")]
    [InlineData("Lavf/61.7.100", "ffmpeg")]
    [InlineData("Dalvik/2.1.0 (Linux; U; Android 14)", "app")]
    public void A_reader_is_told_by_what_asks(string? userAgent, string reader)
    {
        Assert.Equal(reader, PortalMeter.Reader(userAgent));
        using (PortalMeter.As("cache"))
        {
            Assert.Equal("cache", PortalMeter.Reader(userAgent));
        }
    }

    [Fact]
    public void Counts_add_up_by_kind_and_key_and_start_over_when_taken()
    {
        // Kinds of this test's own: other tests count too, at the same time.
        PortalMeter.Add("t-kind", "a");
        PortalMeter.Add("t-kind", "a", 2);
        PortalMeter.Add("t-kind", null);
        PortalMeter.Add("t-kind", "b", 5);

        var taken = PortalMeter.Take();

        Assert.Equal(3, taken["t-kind"]["a"]);
        Assert.Equal(5, taken["t-kind"]["b"]);
        Assert.Equal(1, taken["t-kind"]["other"]);
        Assert.False(PortalMeter.Take().ContainsKey("t-kind"));
    }

    [Fact]
    public void What_is_read_from_the_cdn_is_written_in_kilobytes()
    {
        PortalMeter.AddCdnBytes("t-reader", 400 * 1024);
        PortalMeter.AddCdnBytes("t-reader", 300);
        PortalMeter.AddCdnBytes("t-reader", 0);

        Assert.Equal(400, PortalMeter.Take()[PortalMeter.CdnKb]["t-reader"]);
    }
}
