using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Following;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class ShowSignalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ptl-signal-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_season_fingerprint_comes_from_the_listing_counts_and_update_time()
    {
        var item = new JsonObject { ["contentId"] = "S1", ["updateCount"] = 8, ["volumnCount"] = 60, ["updateTime"] = "2026-11-29T17:33:18Z" };
        Assert.Equal("S1|8|60|2026-11-29T17:33:18Z", ShowMirror.Signal(item));
        Assert.Null(ShowMirror.Signal(new JsonObject { ["contentId"] = "S1" }));
    }

    [Fact]
    public void A_show_is_fetched_again_only_when_new_changed_or_past_its_trust()
    {
        var mirror = new ShowMirror(new RuntimeStore(null), NullLogger.Instance, "test", TimeSpan.FromHours(20));
        var store = new FollowStore(null);
        Directory.CreateDirectory(Path.Combine(_root, "Show [portalito-A]"));
        Assert.True(mirror.IsDue(store, _root, "A", "st", "sig1")); // never written

        void Written(TimeSpan ago, string? signal)
            => store.Set(new FollowedShow("A", "Show", "Show [portalito-A]", new[] { "A" }, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow - ago, "st", signal));

        Written(TimeSpan.FromHours(2), "sig1");
        Assert.False(mirror.IsDue(store, _root, "A", "st", "sig1")); // fresh
        Assert.True(mirror.IsDue(store, _root, "A", "other-stamp", "sig1")); // files format changed

        Written(TimeSpan.FromDays(3), "sig1");
        Assert.False(mirror.IsDue(store, _root, "A", "st", "sig1")); // nothing new in the listing
        Assert.True(mirror.IsDue(store, _root, "A", "st", "sig2")); // new episodes uploaded
        Assert.True(mirror.IsDue(store, _root, "A", "st", null)); // no fingerprint: the 20 h refresh as before

        Written(TimeSpan.FromDays(8), "sig1");
        Assert.True(mirror.IsDue(store, _root, "A", "st", "sig1")); // weekly safety refetch
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
