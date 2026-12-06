using Jellyfin.Plugin.Portalito.Catalog;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class RuntimeLearnTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_much_shorter_probe_keeps_the_known_runtime_and_a_close_or_longer_one_replaces_it()
    {
        var store = new RuntimeStore(null);
        var twoHours = TimeSpan.FromHours(2).Ticks;

        Assert.Equal(twoHours, store.Learn("A", twoHours, Now));
        Assert.Equal(twoHours, store.Learn("A", TimeSpan.FromMinutes(40).Ticks, Now)); // a bad bitrate estimate
        Assert.True(store.TryGet("A", out var kept));
        Assert.Equal(twoHours, kept.Ticks);

        var closer = TimeSpan.FromMinutes(110).Ticks;
        Assert.Equal(closer, store.Learn("A", closer, Now));
        Assert.Equal(TimeSpan.FromMinutes(30).Ticks, store.Learn("B", TimeSpan.FromMinutes(30).Ticks, Now));
    }

    [Fact]
    public void An_indexed_container_probe_replaces_a_known_runtime_that_was_too_long()
    {
        var store = new RuntimeStore(null);
        store.Set("A", TimeSpan.FromMinutes(120).Ticks, Now); // the portal's duration, wrong

        var exact = TimeSpan.FromMinutes(90).Ticks;
        Assert.Equal(exact, store.Learn("A", exact, Now, estimated: false));
        Assert.True(store.TryGet("A", out var kept));
        Assert.Equal(exact, kept.Ticks);
    }
}
