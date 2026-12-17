using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Recent;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TodayRowTests
{
    private static readonly TimeSpan Bogota = TimeSpan.FromHours(-5);

    private static FeaturedEvent Event(string id, DateTimeOffset start, int hours = 2, params string[] users) => new()
    {
        Id = id,
        Title = id,
        Subtitle = "Liga · Canal",
        Start = start,
        End = start.AddHours(hours),
        LeadMinutes = 12 * 60,
        Users = users,
    };

    [Fact]
    public void The_row_holds_todays_events_for_everyone_soonest_first()
    {
        var now = new DateTimeOffset(2026, 12, 16, 6, 0, 0, Bogota);
        var events = new[]
        {
            Event("night", now.AddHours(13.5)),                     // 19:30 today, outside its 12-hour lead still
            Event("noon", now.AddHours(6)),                         // 12:00 today
            Event("over", now.AddHours(-4)),                        // ended 04:00
            Event("on-now", now.AddHours(-1)),                      // started 05:00, still on
            Event("tomorrow-early", now.AddHours(25)),              // 07:00 tomorrow
            Event("only-for-some", now.AddHours(7), 2, "Alejo"),
        };

        var picked = TodayRow.Pick(events, now).Select(e => e.Id).ToList();

        Assert.Equal(new[] { "on-now", "noon", "night" }, picked);
    }

    [Fact]
    public void A_match_past_midnight_that_started_yesterday_stays_while_it_lasts()
    {
        var start = new DateTimeOffset(2026, 12, 16, 23, 0, 0, Bogota);
        var now = new DateTimeOffset(2026, 12, 17, 0, 30, 0, Bogota);

        Assert.Single(TodayRow.Pick(new[] { Event("late", start) }, now));
    }

    [Theory]
    [InlineData(15, 0, "3:00 p. m.")]
    [InlineData(0, 5, "12:05 a. m.")]
    [InlineData(12, 30, "12:30 p. m.")]
    [InlineData(9, 0, "9:00 a. m.")]
    public void Times_read_as_the_family_reads_them(int hour, int minute, string expected)
    {
        Assert.Equal(expected, TodayRow.Time(new DateTimeOffset(2026, 12, 16, hour, minute, 0, Bogota)));
    }

    [Fact]
    public void The_line_says_when_and_switches_to_live_at_the_start()
    {
        var start = new DateTimeOffset(2026, 12, 16, 19, 30, 0, Bogota);
        var featured = Event("final", start);

        Assert.Equal("Hoy 7:30 p. m. · Liga · Canal", TodayRow.Line(featured, start.AddHours(-1)));
        Assert.Equal("En vivo ahora · Liga · Canal", TodayRow.Line(featured, start.AddMinutes(1)));
    }

    [Fact]
    public void The_nfo_names_the_event_and_keeps_it_hidden_from_people_without_the_channel()
    {
        var start = new DateTimeOffset(2026, 12, 16, 19, 30, 0, Bogota);
        var nfo = TodayRow.Nfo(Event("Final: Santa Fe vs. Bucaramanga", start), start.AddHours(-2), new DateTime(2026, 12, 16, 12, 0, 0));

        Assert.Contains("<title>Final: Santa Fe vs. Bucaramanga</title>", nfo);
        Assert.Contains("Hoy 7:30 p. m.", nfo);
        Assert.Contains("event-Final: Santa Fe vs. Bucaramanga", nfo);
        Assert.Contains(Following.FollowFiles.HiddenTag, nfo);
    }

    [Theory]
    [InlineData(800, 800)]
    [InlineData(1280, 720)]
    public void A_card_is_cut_from_the_events_picture(int width, int height)
    {
        var banner = CollageRenderer.RenderEvent(null, null, null, null, null, null, "Hoy 3:00 p. m.", live: false);

        var card = CollageRenderer.RenderEventCard(banner, width, height);

        using var bitmap = SKBitmap.Decode(card);
        Assert.Equal(width, bitmap.Width);
        Assert.Equal(height, bitmap.Height);
    }

    [Fact]
    public void A_picture_that_does_not_decode_makes_no_card()
    {
        Assert.Null(CollageRenderer.RenderEventCard(new byte[] { 1, 2, 3 }, 800, 800));
    }

    [Fact]
    public void Hoy_en_vivo_comes_right_after_para_ti_when_there_are_live_rows()
    {
        var config = new PluginConfiguration { LiveLibraryFolders = "Deportes" };
        var users = new[] { new ForYouUser(Guid.NewGuid(), "ana") };

        var plan = RecentLibraries.Plan(config, "/data", users).ToList();

        var today = plan.FindIndex(p => p.Key == RecentLibraries.TodayKey);
        Assert.Equal(1, today);
        Assert.True(plan[today].Active);
        Assert.Equal(RecentLibraries.TodayLiveFolder, plan[today].LiveFolder);
        Assert.EndsWith(RecentLibraries.TodayFolder, plan[today].Root);
        Assert.StartsWith(Live.IptvLive.FolderPrefix, RecentLibraries.TodayFolder, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_live_rows_there_is_no_hoy_en_vivo_and_it_can_be_switched_off()
    {
        Assert.DoesNotContain(RecentLibraries.Plan(new PluginConfiguration { LiveLibraryFolders = string.Empty, IptvLiveLibraryFolders = string.Empty }, "/data"), p => p.Key == RecentLibraries.TodayKey);

        var off = RecentLibraries.Plan(new PluginConfiguration { LiveLibraryFolders = "Deportes", DisabledLibraries = RecentLibraries.TodayKey }, "/data");
        Assert.False(off.Single(p => p.Key == RecentLibraries.TodayKey).Active);
    }

    [Fact]
    public void The_events_folder_is_never_taken_for_a_channels_copy()
    {
        var root = Path.Combine(Path.GetTempPath(), "today-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "deportes"));
            Directory.CreateDirectory(Path.Combine(root, RecentLibraries.TodayFolder));
            File.WriteAllText(Path.Combine(root, "deportes", "WIN [portalito-cyx_1].strm"), "x");
            File.WriteAllText(Path.Combine(root, RecentLibraries.TodayFolder, "Final [portalito-cyx_1].strm"), "x");

            var paths = LiveCopies.Paths(root, "cyx_1");

            Assert.Equal(new[] { Path.Combine(root, "deportes", "WIN [portalito-cyx_1].strm") }, paths);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void An_iptv_channels_event_card_still_reads_as_that_channel()
    {
        Assert.Equal("123", Live.IptvLive.StreamIdOfFile(Path.Combine("/data", "envivo", RecentLibraries.TodayFolder, "Final [portalito-x123].strm")));
    }
}
