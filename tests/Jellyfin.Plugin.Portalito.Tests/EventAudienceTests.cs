using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.LiveTv;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class EventAudienceTests
{
    private static User Person(bool liveTv)
    {
        var user = new User("someone", "default", "default");
        user.SetPermission(PermissionKind.EnableLiveTvAccess, liveTv);
        return user;
    }

    [Fact]
    public void An_event_on_an_en_vivo_library_channel_is_for_people_without_live_tv()
    {
        Assert.True(EventClock.LiveTvAllows(Person(liveTv: false), new Video { Id = Guid.NewGuid(), Name = "ESPN" }));
    }

    [Fact]
    public void An_event_on_a_live_tv_channel_needs_live_tv()
    {
        var channel = new LiveTvChannel { Id = Guid.NewGuid(), Name = "ESPN" };
        Assert.False(EventClock.LiveTvAllows(Person(liveTv: false), channel));
        Assert.True(EventClock.LiveTvAllows(Person(liveTv: true), channel));
        Assert.False(EventClock.CanSee(Person(liveTv: false), channel));
    }

    [Fact]
    public void An_event_whose_channel_is_gone_is_for_nobody()
    {
        Assert.False(EventClock.CanSee(Person(liveTv: true), null));
    }
}
