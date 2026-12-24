using Jellyfin.Plugin.Portalito.Api;
using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Tv;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TvHomeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static FeaturedEvent Event(string id, int startsInHours, int lasts = 2, params string[] users)
        => new() { Id = id, Title = id, Start = Now.AddHours(startsInHours), End = Now.AddHours(startsInHours + lasts), LeadMinutes = 0, Users = users };

    [Fact]
    public void Events_on_now_and_to_come_are_listed_soonest_first_whatever_their_lead()
    {
        var picked = TvHome.Upcoming(new[] { Event("tomorrow", 24), Event("on", -1), Event("over", -3), Event("ends-now", -2) }, Now, "ana");

        Assert.Equal(new[] { "on", "tomorrow" }, picked.Select(e => e.Id));
    }

    [Fact]
    public void An_event_for_some_people_is_only_theirs()
    {
        var all = new[] { Event("everyone", 1), Event("hers", 2, 2, "Ana") };

        Assert.Equal(new[] { "everyone", "hers" }, TvHome.Upcoming(all, Now, "ana").Select(e => e.Id));
        Assert.Equal(new[] { "everyone" }, TvHome.Upcoming(all, Now, "beto").Select(e => e.Id));
    }

    [Fact]
    public void A_failing_or_hidden_channel_is_left_out_and_an_unchecked_one_kept()
    {
        var mains = new[] { "ok", "failing", "hidden", "new" }.Select(c => new LiveChannelFile(c, c, "f", string.Empty)).ToList();
        var checks = new Dictionary<string, LiveCheckEntry>
        {
            ["ok"] = new LiveCheckEntry(),
            ["failing"] = new LiveCheckEntry { Failures = 1 },
            ["hidden"] = new LiveCheckEntry { Hidden = true },
        };

        Assert.Equal(new[] { "ok", "new" }, TvHome.Working(mains, checks).Select(m => m.Code));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  \n ", null)]
    [InlineData(" Mantenimiento\r\n hoy ", "Mantenimiento hoy")]
    public void The_notice_is_one_line_or_nothing(string? configured, string? expected)
        => Assert.Equal(expected, TvHome.Notice(configured));

    [Fact]
    public void A_long_notice_is_cut()
    {
        var notice = TvHome.Notice(new string('a', 500))!;

        Assert.Equal(TvHome.MaxNotice, notice.Length);
        Assert.EndsWith("\u2026", notice);
    }

    [Fact]
    public void Any_signed_in_person_may_ask_and_nobody_else()
    {
        var authorize = Assert.Single(typeof(PortalitoTvController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>());

        Assert.NotEqual(Policies.RequiresElevation, authorize.Policy);
        Assert.Empty(typeof(PortalitoTvController).GetMethods().SelectMany(m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), true)));
    }
}
