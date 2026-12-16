using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Mvc.Controllers;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class SeriesEpisodesFilterTests
{
    private static readonly Guid Channel = Guid.NewGuid();

    [Fact]
    public void Only_the_episodes_and_next_up_calls_are_looked_at()
    {
        Assert.Equal("seriesId", SeriesEpisodesFilter.SeriesArgument(new ControllerActionDescriptor { ControllerName = "TvShows", ActionName = "GetEpisodes" }));
        Assert.Equal("seriesId", SeriesEpisodesFilter.SeriesArgument(new ControllerActionDescriptor { ControllerName = "TvShows", ActionName = "GetNextUp" }));
        Assert.Null(SeriesEpisodesFilter.SeriesArgument(new ControllerActionDescriptor { ControllerName = "TvShows", ActionName = "GetSeasons" }));
        Assert.Null(SeriesEpisodesFilter.SeriesArgument(new ControllerActionDescriptor { ControllerName = "Items", ActionName = "GetItems" }));
        Assert.Null(SeriesEpisodesFilter.SeriesArgument(null));
    }

    [Fact]
    public void Portal_and_iptv_series_of_this_channel_are_filled_and_nothing_else()
    {
        Assert.True(SeriesEpisodesFilter.IsChannelSeries(new Series { ChannelId = Channel, ExternalId = VodItemId.Show("123").ToString() }, Channel));
        Assert.True(SeriesEpisodesFilter.IsChannelSeries(new Series { ChannelId = Channel, ExternalId = VodItemId.XtreamShow("77").ToString() }, Channel));

        Assert.False(SeriesEpisodesFilter.IsChannelSeries(new Series { ChannelId = Guid.NewGuid(), ExternalId = VodItemId.Show("123").ToString() }, Channel));
        Assert.False(SeriesEpisodesFilter.IsChannelSeries(new Series { ChannelId = Channel, ExternalId = VodItemId.ShowSeason("123").ToString() }, Channel));
        Assert.False(SeriesEpisodesFilter.IsChannelSeries(new Series(), Channel)); // a library series
        Assert.False(SeriesEpisodesFilter.IsChannelSeries(null, Channel));
    }

    [Fact]
    public void A_series_is_looked_at_once_per_recheck_window()
    {
        var series = Guid.NewGuid();
        var now = new DateTime(2026, 12, 15, 21, 16, 30, DateTimeKind.Utc);

        Assert.False(SeriesEpisodesFilter.RecentlyChecked(series, now));
        Assert.True(SeriesEpisodesFilter.RecentlyChecked(series, now.AddSeconds(1)));
        Assert.True(SeriesEpisodesFilter.RecentlyChecked(series, now + SeriesEpisodesFilter.Recheck - TimeSpan.FromSeconds(1)));
        Assert.False(SeriesEpisodesFilter.RecentlyChecked(series, now + SeriesEpisodesFilter.Recheck));
    }

    [Fact]
    public void A_new_episode_or_season_needs_linking_until_it_carries_the_series_and_season()
    {
        var series = Guid.NewGuid();
        var season = Guid.NewGuid();
        const string Key = "series-key";

        Assert.True(SeriesEpisodesFilter.NeedsLink(new Episode(), series, Key, season)); // just saved by the channel
        Assert.True(SeriesEpisodesFilter.NeedsLink(new Episode { SeriesId = series, SeriesPresentationUniqueKey = Key }, series, Key, season));
        Assert.False(SeriesEpisodesFilter.NeedsLink(new Episode { SeriesId = series, SeriesPresentationUniqueKey = Key, SeasonId = season }, series, Key, season));
        Assert.False(SeriesEpisodesFilter.NeedsLink(new Episode { SeriesId = series, SeriesPresentationUniqueKey = Key }, series, Key, null));
        Assert.True(SeriesEpisodesFilter.NeedsLink(new Episode { SeriesId = series, SeriesPresentationUniqueKey = Key, SeasonId = season }, series, Key, season, 3)); // no season number
        Assert.False(SeriesEpisodesFilter.NeedsLink(new Episode { SeriesId = series, SeriesPresentationUniqueKey = Key, SeasonId = season, ParentIndexNumber = 3 }, series, Key, season, 3));

        Assert.True(SeriesEpisodesFilter.NeedsLink(new Season(), series, Key, null));
        Assert.False(SeriesEpisodesFilter.NeedsLink(new Season { SeriesId = series, SeriesPresentationUniqueKey = Key }, series, Key, null));

        Assert.False(SeriesEpisodesFilter.NeedsLink(new Folder(), series, Key, null));
    }
}
