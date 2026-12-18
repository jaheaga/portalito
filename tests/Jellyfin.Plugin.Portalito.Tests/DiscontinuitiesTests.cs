using Jellyfin.Plugin.Portalito.Proxy;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class DiscontinuitiesTests
{
    private const string List = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:10\n#EXTINF:10,\na.ts\n#EXTINF:10,\nb.ts\n#EXTINF:10,\nc.ts\n";

    [Fact]
    public void The_first_segment_from_another_source_is_marked_while_it_is_in_the_list()
    {
        var marked = Discontinuities.Apply(List, new long[] { 11 });

        Assert.Equal("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:10\n#EXTINF:10,\na.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:10,\nb.ts\n#EXTINF:10,\nc.ts\n", marked);
    }

    [Fact]
    public void A_mark_that_left_the_list_is_counted()
    {
        var marked = Discontinuities.Apply(List, new long[] { 4, 9, 12 });

        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:10\n#EXT-X-DISCONTINUITY-SEQUENCE:2\n", marked);
        Assert.Contains("b.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:10,\nc.ts", marked);
    }

    [Fact]
    public void The_panels_own_marks_stay_and_its_count_is_added_to()
    {
        var panel = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:10\n#EXT-X-DISCONTINUITY-SEQUENCE:3\n#EXTINF:10,\na.ts\n#EXT-X-DISCONTINUITY\n#EXTINF:10,\nb.ts\n";

        var marked = Discontinuities.Apply(panel, new long[] { 2, 11 });

        Assert.Contains("#EXT-X-DISCONTINUITY-SEQUENCE:4\n", marked);
        Assert.Single(marked.Split('\n'), l => l == "#EXT-X-DISCONTINUITY"); // the mark at b is the panel's and ours: once
    }

    [Fact]
    public void Without_marks_the_list_is_as_it_was()
    {
        Assert.Same(List, Discontinuities.Apply(List, Array.Empty<long>()));
        Assert.Equal(10, Discontinuities.FirstSequence(List));
    }
}
