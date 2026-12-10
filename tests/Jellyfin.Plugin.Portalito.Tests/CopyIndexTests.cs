using Jellyfin.Plugin.Portalito.Following;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class CopyIndexTests
{
    private static Dictionary<int, int> Seasons(params int[] lastEpisodes)
        => lastEpisodes.Select((last, n) => (Season: n + 1, last)).Where(s => s.last > 0).ToDictionary(s => s.Season, s => s.last);

    [Fact]
    public void A_shows_first_season_is_always_matched_by_number()
        => Assert.True(CopyIndex.NumberedAlike(Seasons(12, 13), Seasons(25), 1));

    [Fact]
    public void A_season_is_matched_by_number_when_the_ones_before_it_end_alike()
    {
        Assert.True(CopyIndex.NumberedAlike(Seasons(9, 10), Seasons(9, 10), 2));
        Assert.True(CopyIndex.NumberedAlike(Seasons(9, 8), Seasons(9, 10), 2)); // the season itself may still be airing on one side
    }

    [Fact]
    public void A_season_after_one_that_is_split_differently_has_no_twin()
    {
        // 12 + 13 on the portal, one season of 25 and a second one locally: the portal's S2E1 is episode 13, not 26.
        Assert.False(CopyIndex.NumberedAlike(Seasons(12, 13), Seasons(25, 12), 2));
        Assert.False(CopyIndex.NumberedAlike(Seasons(25, 12), Seasons(12, 13), 2));
        Assert.False(CopyIndex.NumberedAlike(Seasons(12, 13, 10), Seasons(25, 12, 10), 3));
    }

    [Fact]
    public void An_earlier_season_one_side_lacks_doesnt_stop_the_match()
        => Assert.True(CopyIndex.NumberedAlike(Seasons(9, 10, 8), Seasons(0, 10, 8), 3));
}
