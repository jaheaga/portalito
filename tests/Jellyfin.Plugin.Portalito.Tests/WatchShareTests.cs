using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class WatchShareTests
{
    private static readonly DateTime Aired = new(2019, 4, 24, 20, 0, 0, DateTimeKind.Utc);

    private static UserItemData Data(bool played = false, DateTime? when = null, int count = 0, long position = 0)
        => new() { Key = "k", Played = played, LastPlayedDate = when, PlayCount = count, PlaybackPositionTicks = position };

    [Theory]
    [InlineData(UserDataSaveReason.TogglePlayed, true, true)]
    [InlineData(UserDataSaveReason.UpdateUserData, true, false)]
    [InlineData(UserDataSaveReason.PlaybackFinished, true, false)]
    [InlineData(UserDataSaveReason.PlaybackProgress, false, false)]
    [InlineData(UserDataSaveReason.PlaybackStart, false, false)]
    [InlineData(UserDataSaveReason.Import, true, false)]
    [InlineData(UserDataSaveReason.UpdateUserRating, false, false)]
    public void A_mark_and_the_end_of_a_play_are_shared_and_only_a_mark_takes_it_off(UserDataSaveReason reason, bool shares, bool byHand)
    {
        Assert.Equal(shares, WatchShare.Shares(reason));
        Assert.Equal(byHand, WatchShare.ByHand(reason));
    }

    [Fact]
    public void A_watched_title_marks_its_copy_with_the_same_date_and_clears_its_resume_point()
    {
        var copy = Data(position: 500);

        Assert.True(WatchShare.Apply(Data(true, Aired, 1), copy, unmark: false));

        Assert.True(copy.Played);
        Assert.Equal(Aired, copy.LastPlayedDate);
        Assert.Equal(1, copy.PlayCount);
        Assert.Equal(0, copy.PlaybackPositionTicks);
    }

    [Fact]
    public void A_copy_follows_the_date_just_saved_even_an_older_one()
    {
        var copy = Data(true, Aired.AddYears(7), 3);

        Assert.True(WatchShare.Apply(Data(true, Aired, 1), copy, unmark: false));

        Assert.Equal(Aired, copy.LastPlayedDate);
        Assert.Equal(3, copy.PlayCount);
    }

    [Fact]
    public void A_save_is_shared_as_it_was_made_whatever_happens_to_the_object_later()
    {
        var saved = Data(true, Aired, 2, position: 700);
        var snapshot = WatchShare.Snapshot(saved);
        saved.Played = false;
        saved.LastPlayedDate = null;

        Assert.True(snapshot.Played);
        Assert.Equal(Aired, snapshot.LastPlayedDate);
        Assert.Equal(2, snapshot.PlayCount);
        Assert.Equal(0, snapshot.PlaybackPositionTicks);
    }

    [Fact]
    public void A_mark_saved_without_a_date_keeps_the_copys_date()
    {
        var copy = Data(true, Aired, 1, position: 10);

        Assert.True(WatchShare.Apply(Data(true), copy, unmark: false));

        Assert.Equal(Aired, copy.LastPlayedDate);
    }

    [Fact]
    public void The_pass_over_everything_only_marks_a_copy_nobody_touched_since()
    {
        var watched = Data(true, Aired, 1);

        Assert.True(WatchShare.Untouched(Data(), watched));
        Assert.True(WatchShare.Untouched(Data(when: Aired.AddDays(-1)), watched));  // unmarked by hand long ago: marked again
        Assert.False(WatchShare.Untouched(Data(true, Aired.AddYears(1)), watched)); // watched: keeps its own date
        Assert.False(WatchShare.Untouched(Data(position: 900), watched));           // a rewatch under way
        Assert.False(WatchShare.Untouched(Data(when: Aired.AddDays(1)), watched));  // played after the watched copy
        Assert.False(WatchShare.Untouched(Data(when: Aired), Data(true)));          // a date against none
    }

    [Theory]
    [InlineData(UserDataSaveReason.TogglePlayed, true)]
    [InlineData(UserDataSaveReason.PlaybackFinished, true)]
    [InlineData(UserDataSaveReason.UpdateUserData, false)]
    [InlineData(UserDataSaveReason.Import, false)]
    public void Marking_and_finishing_a_title_decide_for_every_copy(UserDataSaveReason reason, bool decided)
        => Assert.Equal(decided, WatchShare.Decided(reason));

    [Fact]
    public void A_copy_in_the_middle_of_a_rewatch_or_played_later_is_newer_than_a_save()
    {
        var saved = Data(true, Aired, 1);

        Assert.True(WatchShare.Newer(Data(position: 900, when: Aired.AddYears(1)), saved));
        Assert.True(WatchShare.Newer(Data(position: 900), saved));
        Assert.True(WatchShare.Newer(Data(true, Aired.AddDays(1), 1), saved));
        Assert.False(WatchShare.Newer(Data(true, Aired, 1), saved));
        Assert.False(WatchShare.Newer(Data(true, Aired.AddDays(-1), 1, position: 5), saved));
        Assert.False(WatchShare.Newer(Data(), saved));
        Assert.False(WatchShare.Newer(Data(true, Aired, 1), Data(true)));
    }

    [Fact]
    public void A_copy_that_already_matches_is_left_alone()
        => Assert.False(WatchShare.Apply(Data(true, Aired, 1), Data(true, Aired, 2), unmark: true));

    [Fact]
    public void A_watched_mark_without_a_count_counts_as_one_play()
    {
        var copy = Data();

        Assert.True(WatchShare.Apply(Data(true, Aired), copy, unmark: false));

        Assert.Equal(1, copy.PlayCount);
    }

    [Fact]
    public void Unmarking_by_hand_takes_the_mark_off_the_copy_and_keeps_its_date()
    {
        var copy = Data(true, Aired, 2);

        Assert.True(WatchShare.Apply(Data(), copy, unmark: true));

        Assert.False(copy.Played);
        Assert.Equal(Aired, copy.LastPlayedDate);
    }

    [Fact]
    public void A_play_stopped_early_changes_nothing_on_the_copies()
    {
        var watched = Data(true, Aired, 1);
        var untouched = Data();

        Assert.False(WatchShare.Apply(Data(position: 900), watched, unmark: false));
        Assert.False(WatchShare.Apply(Data(position: 900), untouched, unmark: false));
        Assert.False(WatchShare.Apply(Data(position: 900), untouched, unmark: true));
        Assert.True(watched.Played);
        Assert.Equal(0, untouched.PlaybackPositionTicks);
    }

    [Fact]
    public void The_items_the_last_pass_knew_are_read_one_a_line()
    {
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();

        var known = WatchShareTask.ParseKnown(one.ToString("N") + "\n\n  " + two.ToString("N") + "  \nbasura\n");

        Assert.Equal(new HashSet<Guid> { one, two }, known);
        Assert.Empty(WatchShareTask.ParseKnown(null));
    }

    [Fact]
    public void What_arrived_is_what_the_last_pass_didnt_know()
    {
        var old = Guid.NewGuid();
        var added = Guid.NewGuid();

        Assert.Equal(new[] { added }, WatchShareTask.Arrived(new[] { old, added }, new HashSet<Guid> { old, Guid.NewGuid() }));
    }

    [Fact]
    public void A_save_not_shared_yet_survives_a_restart_as_it_was()
    {
        var save = new WatchShare.Pending(Guid.NewGuid(), Guid.NewGuid(), UserDataSaveReason.TogglePlayed, true, Aired, 2, DateTime.UtcNow);

        var back = System.Text.Json.JsonSerializer.Deserialize<List<WatchShare.Pending>>(System.Text.Json.JsonSerializer.Serialize(new[] { save }))!.Single();

        Assert.Equal(save, back);
        Assert.True(back.Saved.Played);
        Assert.Equal(Aired, back.Saved.LastPlayedDate);
        Assert.Equal(2, back.Saved.PlayCount);
    }

    [Fact]
    public void A_channel_item_is_matched_to_its_library_copies_by_the_portal_id_in_its_channel_id()
    {
        Assert.Equal("AAA111", CopyIndex.ChannelPortalId(BaseItemKind.Movie, "mov:AAA111"));
        Assert.Equal("EEE222", CopyIndex.ChannelPortalId(BaseItemKind.Episode, "epi:SSS111:EEE222"));

        // Not a title's id, or the other kind's.
        Assert.Null(CopyIndex.ChannelPortalId(BaseItemKind.Movie, "epi:SSS111:EEE222"));
        Assert.Null(CopyIndex.ChannelPortalId(BaseItemKind.Episode, "mov:AAA111"));
        Assert.Null(CopyIndex.ChannelPortalId(BaseItemKind.Movie, null));
        Assert.Null(CopyIndex.ChannelPortalId(BaseItemKind.Movie, "cat:3"));
    }

    [Fact]
    public void A_pass_is_queued_on_a_start_only_when_the_daily_one_was_missed()
    {
        var now = new DateTime(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(WatchShare.Missed(now.AddHours(-30).ToString("o"), now));
        Assert.True(WatchShare.Missed(now.AddHours(-24).ToString("o"), now)); // down at its hour, back a minute later
        Assert.False(WatchShare.Missed(now.AddHours(-20).ToString("o"), now));
        Assert.False(WatchShare.Missed(null, now));        // no first pass yet: queued on its own
        Assert.False(WatchShare.Missed("not a date", now));
    }

    [Fact]
    public void The_pass_over_arrivals_waits_for_additions_to_stop_but_not_past_the_cap()
    {
        var since = new DateTime(2026, 5, 10, 4, 0, 0, DateTimeKind.Utc);

        Assert.Equal(WatchShare.ArrivalsWait, WatchShare.WaitFor(since, since));
        Assert.Equal(WatchShare.ArrivalsWait, WatchShare.WaitFor(since, since.AddMinutes(30)));
        Assert.Equal(TimeSpan.FromMinutes(4), WatchShare.WaitFor(since, since.AddMinutes(56)));
        Assert.Equal(TimeSpan.Zero, WatchShare.WaitFor(since, since.AddHours(2)));
    }
}
