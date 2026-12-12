using Jellyfin.Plugin.Portalito.Cache;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class VodCachePlanTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_786_000_000);

    private static CachedVod Kept(string id, double wantedHoursAgo)
        => new(id, string.Empty, "/x/" + id + ".ts", 100, Now.AddDays(-9), Now.AddDays(-9), "next") { WantedAt = Now.AddHours(-wantedHoursAgo) };

    private static WantedVod W(string id, string reason) => new(id, string.Empty, reason);

    [Fact]
    public void In_progress_comes_first_then_the_episode_after_then_next_up_each_title_once()
    {
        var order = VodCachePlan.Order(
            [W("a", VodCachePlan.InProgress), W("b", VodCachePlan.InProgress)],
            [W("c", VodCachePlan.After), W("b", VodCachePlan.After)],
            [W("a", VodCachePlan.Next), W("d", VodCachePlan.Next), W("c", VodCachePlan.Next)]);

        Assert.Equal(["a:progress", "b:progress", "c:after", "d:next"], order.Select(w => w.ContentId + ":" + w.Reason));
    }

    [Fact]
    public void A_kept_title_expires_two_days_after_it_was_last_wanted()
    {
        var kept = new[] { Kept("old", 49), Kept("recent", 47), Kept("wanted", 500) };

        Assert.Equal(["old"], VodCachePlan.Expired(kept, new HashSet<string> { "wanted" }, Now).Select(e => e.ContentId));
    }

    [Fact]
    public void Room_is_made_with_the_title_unwanted_longest_and_never_with_a_wanted_one()
    {
        var kept = new[] { Kept("a", 3), Kept("b", 30), Kept("c", 400) };

        Assert.Equal("b", VodCachePlan.Victim(kept, new HashSet<string> { "c" })!.ContentId);
        Assert.Null(VodCachePlan.Victim(kept, new HashSet<string> { "a", "b", "c" }));
    }

    [Fact]
    public void Somebody_never_seen_or_not_seen_lately_does_not_count()
    {
        var since = Now.UtcDateTime.AddDays(-30);

        Assert.False(VodCacheTask.IsActive(null, since));
        Assert.False(VodCacheTask.IsActive(since.AddMinutes(-1), since));
        Assert.True(VodCacheTask.IsActive(since.AddMinutes(1), since));
    }
}
