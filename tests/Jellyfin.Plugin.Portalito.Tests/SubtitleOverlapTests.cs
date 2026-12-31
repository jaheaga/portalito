using Jellyfin.Plugin.Portalito.Following;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class SubtitleOverlapTests
{
    [Fact]
    public void A_sign_shown_over_a_spoken_line_becomes_one_cue_with_both()
    {
        const string srt = "1\r\n00:00:01,000 --> 00:00:05,000\r\nWe started on the baths.\r\n\r\n"
            + "2\r\n00:00:02,000 --> 00:00:04,000\r\nPlanned site\r\n\r\n"
            + "3\r\n00:00:06,000 --> 00:00:07,000\r\nAlone.\r\n";

        Assert.Equal(
            "1\r\n00:00:01,000 --> 00:00:02,000\r\nWe started on the baths.\r\n\r\n"
            + "2\r\n00:00:02,000 --> 00:00:04,000\r\nWe started on the baths.\r\nPlanned site\r\n\r\n"
            + "3\r\n00:00:04,000 --> 00:00:05,000\r\nWe started on the baths.\r\n\r\n"
            + "4\r\n00:00:06,000 --> 00:00:07,000\r\nAlone.\r\n\r\n",
            SubtitleOverlap.Join(srt, "srt"));
    }

    [Fact]
    public void Two_people_talking_over_each_other_stack_in_the_order_they_started()
    {
        const string vtt = "WEBVTT\n\n00:02:54.000 --> 00:02:56.500\nCheer up.\n\n00:02:55.000 --> 00:02:58.000\nStaying the night?\n";

        Assert.Equal(
            "WEBVTT\n\n00:02:54.000 --> 00:02:55.000\nCheer up.\n\n00:02:55.000 --> 00:02:56.500\nCheer up.\nStaying the night?\n\n"
            + "00:02:56.500 --> 00:02:58.000\nStaying the night?\n\n",
            SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void A_line_that_runs_into_the_next_by_a_moment_ends_where_it_starts()
    {
        const string srt = "1\n00:00:01,000 --> 00:00:03,100\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n";

        Assert.Equal("1\n00:00:01,000 --> 00:00:03,000\nOne\n\n2\n00:00:03,000 --> 00:00:04,000\nTwo\n\n", SubtitleOverlap.Join(srt, "srt"));
    }

    [Fact]
    public void Same_start_and_end_lines_show_together_for_their_whole_time()
    {
        const string vtt = "WEBVTT\n\n00:01:53.050 --> 00:01:59.600\nEpisode 5\n\n00:01:53.050 --> 00:01:59.600\nThe title\n";

        Assert.Equal("WEBVTT\n\n00:01:53.050 --> 00:01:59.600\nEpisode 5\nThe title\n\n", SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void A_stream_piece_keeps_its_time_map_header()
    {
        const string vtt = "WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n00:00:01.000 --> 00:00:03.000\nA\n\n00:00:02.000 --> 00:00:04.000\nB\n";

        Assert.StartsWith("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n00:00:01.000 --> 00:00:02.000\nA\n\n", SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Theory]
    [InlineData("1\n00:00:01,000 --> 00:00:02,000\nA\n\n2\n00:00:03,000 --> 00:00:04,000\nB\n", "srt")]
    [InlineData("WEBVTT\n\n00:00:01.000 --> 00:00:03.000 line:10%\nA\n\n00:00:02.000 --> 00:00:04.000\nB\n", "vtt")]
    [InlineData("WEBVTT\n\nSTYLE\n::cue { color: red }\n\n00:00:01.000 --> 00:00:03.000\nA\n\n00:00:02.000 --> 00:00:04.000\nB\n", "vtt")]
    [InlineData("1\n00:00:01,000 --> 00:00:03,000\nA\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n", "ass")]
    [InlineData("WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n\n", "vtt")]
    [InlineData("1\n00:00:01,000 --> 00:00:03,000\n<i>A</i>\n\n2\n00:00:02,000 --> 00:00:04,000\n{\\an8}Sign\n", "srt")]
    [InlineData("1\n00:00:01,000 --> 00:00:03,000\nA\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n\n3\n", "srt")]
    [InlineData("1\n00:00:01,000 --> 00:00:03,000\nA\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n\n3\n00:00:05,000 -> 00:00:06,000\nC\n", "srt")]
    [InlineData("1\n00:00:01,000 --> 00:00:03,000\nMenu\n\n{\\an8}Top\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n", "srt")]
    [InlineData("1\n99999999999:00:00,000 --> 99999999999:00:03,000\nA\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n", "srt")]
    public void Files_without_overlaps_or_with_anything_else_are_left_as_they_are(string body, string format)
        => Assert.Null(SubtitleOverlap.Join(body, format));

    [Fact]
    public void Times_without_hours_and_over_an_hour_are_read()
    {
        const string vtt = "WEBVTT\n\n59:59.000 --> 01:00:02.000\nA\n\n01:00:01.000 --> 01:00:03.000\nB\n";

        Assert.Equal(
            "WEBVTT\n\n00:59:59.000 --> 01:00:01.000\nA\n\n01:00:01.000 --> 01:00:02.000\nA\nB\n\n01:00:02.000 --> 01:00:03.000\nB\n\n",
            SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void A_sliver_where_two_lines_end_a_moment_apart_is_folded_in()
    {
        const string vtt = "WEBVTT\n\n00:02:26.000 --> 00:02:30.130\nMasks!\n\n00:02:27.500 --> 00:02:30.119\nMask maker\n";

        Assert.Equal(
            "WEBVTT\n\n00:02:26.000 --> 00:02:27.500\nMasks!\n\n00:02:27.500 --> 00:02:30.130\nMasks!\nMask maker\n\n",
            SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void A_line_starting_a_moment_before_another_shows_with_it_from_the_start()
    {
        const string vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:04.000\nA\n\n00:00:01.050 --> 00:00:04.000\nB\n";

        Assert.Equal("WEBVTT\n\n00:00:01.000 --> 00:00:04.000\nA\nB\n\n", SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void A_short_line_of_its_own_is_never_folded_away()
    {
        const string srt = "1\n00:00:01,000 --> 00:00:01,200\nHi\n\n2\n00:00:01,200 --> 00:00:03,000\nthere\n\n"
            + "3\n00:00:10,000 --> 00:00:13,000\nA\n\n4\n00:00:11,000 --> 00:00:14,000\nB\n";

        var joined = SubtitleOverlap.Join(srt, "srt")!;

        Assert.Contains("00:00:01,000 --> 00:00:01,200\nHi\n", joined, System.StringComparison.Ordinal);
        Assert.Contains("00:00:01,200 --> 00:00:03,000\nthere\n", joined, System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_line_twice_at_once_shows_once()
    {
        const string vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nHotel\n\n00:00:01.000 --> 00:00:03.000\nHotel\n";

        Assert.Equal("WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nHotel\n\n", SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void An_empty_line_over_another_is_no_overlap()
    {
        const string vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n \n\n00:00:02.000 --> 00:00:04.000\nA\n\n00:00:10.000 --> 00:00:12.000\nB\n\n00:00:11.000 --> 00:00:13.000\nC\n";

        var joined = SubtitleOverlap.Join(vtt, "vtt")!;

        Assert.StartsWith("WEBVTT\n\n00:00:02.000 --> 00:00:04.000\nA\n\n00:00:10.000", joined, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CopyTimestamps=true&StartPositionTicks=60000000&EndPositionTicks=120000000", 6, 12)]
    [InlineData("CopyTimestamps=false&StartPositionTicks=60000000&EndPositionTicks=120000000", null, null)]
    [InlineData("", null, null)]
    public void Only_a_stream_piece_with_the_titles_own_times_has_a_window(string query, int? from, int? to)
    {
        var window = StreamSubtitlesFilter.PieceWindow(new Microsoft.AspNetCore.Http.QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query)));

        Assert.Equal(from is null ? null : (System.TimeSpan.FromSeconds(from.Value), System.TimeSpan.FromSeconds(to!.Value)), window);
    }

    [Fact]
    public void A_separator_line_with_spaces_still_separates_cues()
    {
        const string srt = "1\n00:00:01,000 --> 00:00:03,000\nA\n \n2\n00:00:02,000 --> 00:00:04,000\nB\n";

        Assert.Equal(
            "1\n00:00:01,000 --> 00:00:02,000\nA\n\n2\n00:00:02,000 --> 00:00:03,000\nA\nB\n\n3\n00:00:03,000 --> 00:00:04,000\nB\n\n",
            SubtitleOverlap.Join(srt, "srt"));
    }

    [Fact]
    public void Pieces_of_a_stream_only_hold_their_own_time_so_a_line_across_two_shows_once()
    {
        // Jellyfin puts a line that runs across the 6 s mark in both pieces.
        const string first = "WEBVTT\n\n00:00:01.000 --> 00:00:05.000\nB\n\n00:00:04.000 --> 00:00:08.000\nA\n";
        const string second = "WEBVTT\n\n00:00:04.000 --> 00:00:08.000\nA\n";

        Assert.Equal(
            "WEBVTT\n\n00:00:01.000 --> 00:00:04.000\nB\n\n00:00:04.000 --> 00:00:05.000\nB\nA\n\n00:00:05.000 --> 00:00:06.000\nA\n\n",
            SubtitleOverlap.Join(first, "vtt", (System.TimeSpan.Zero, System.TimeSpan.FromSeconds(6))));
        Assert.Equal(
            "WEBVTT\n\n00:00:06.000 --> 00:00:08.000\nA\n\n",
            SubtitleOverlap.Join(second, "vtt", (System.TimeSpan.FromSeconds(6), System.TimeSpan.FromSeconds(12))));
        Assert.Null(SubtitleOverlap.Join("WEBVTT\n\n00:00:07.000 --> 00:00:08.000\nC\n", "vtt", (System.TimeSpan.FromSeconds(6), System.TimeSpan.FromSeconds(12))));
    }

    [Theory]
    [InlineData("00:00:01.000 --> 00:00:03.000\nA\n\n00:00:01.500 --> 00:00:08.000\nSIGN\n\n00:00:02.900 --> 00:00:05.000\nB", "B", 2.9)]
    [InlineData("00:00:01.000 --> 00:00:05.000\nA\n\n00:00:02.000 --> 00:00:02.100\nX", "X", 2.0)]
    public void A_short_line_is_never_shown_before_its_time(string cues, string line, double at)
    {
        var joined = SubtitleOverlap.Join("WEBVTT\n\n" + cues + "\n", "vtt")!;

        var first = System.Text.RegularExpressions.Regex.Matches(joined, @"(\S+) --> \S+\n((?:.+\n)+)")
            .First(m => m.Groups[2].Value.Split('\n').Contains(line)).Groups[1].Value;
        Assert.Equal(System.TimeSpan.FromSeconds(at), System.TimeSpan.Parse(first, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_piece_that_cant_be_joined_is_still_cut_to_its_time()
    {
        const string vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:02.000 line:0\nSign\n\n00:00:05.000 --> 00:00:08.000\nX\n";

        Assert.Equal(
            "WEBVTT\n\n00:00:01.000 --> 00:00:02.000 line:0\nSign\n\n00:00:05.000 --> 00:00:06.000\nX\n\n",
            SubtitleOverlap.Join(vtt, "vtt", (System.TimeSpan.Zero, System.TimeSpan.FromSeconds(6))));
        Assert.Null(SubtitleOverlap.Join(vtt, "vtt"));
    }

    [Fact]
    public void Several_blank_lines_between_cues_are_one_separator()
        => Assert.NotNull(SubtitleOverlap.Join("1\n00:00:01,000 --> 00:00:03,000\nA\n \n \n2\n00:00:02,000 --> 00:00:04,000\nB\n", "srt"));

    [Fact]
    public void Blank_lines_inside_an_srt_cue_keep_its_text_together()
    {
        const string srt = "1\r\n00:00:01,000 --> 00:00:03,000\r\nGet ingredients\r\n\r\n"
            + "2\r\n00:00:02,000 --> 00:00:04,000\r\nSave as\r\n\r\nPrint\r\n\r\nOpen\r\n\r\n"
            + "3\r\n00:00:05,000 --> 00:00:06,000\r\nDone\r\n";

        Assert.Equal(
            "1\r\n00:00:01,000 --> 00:00:02,000\r\nGet ingredients\r\n\r\n"
            + "2\r\n00:00:02,000 --> 00:00:03,000\r\nGet ingredients\r\nSave as\r\nPrint\r\nOpen\r\n\r\n"
            + "3\r\n00:00:03,000 --> 00:00:04,000\r\nSave as\r\nPrint\r\nOpen\r\n\r\n"
            + "4\r\n00:00:05,000 --> 00:00:06,000\r\nDone\r\n\r\n",
            SubtitleOverlap.Join(srt, "srt"));
    }

    [Fact]
    public void A_cue_whose_text_starts_after_a_blank_line_has_no_empty_first_line()
    {
        const string srt = "1\n00:00:01,000 --> 00:00:03,000\n\nText\n\n2\n00:00:02,000 --> 00:00:04,000\nB\n";

        Assert.Contains("00:00:02,000 --> 00:00:03,000\nText\nB\n", SubtitleOverlap.Join(srt, "srt"), System.StringComparison.Ordinal);
    }

    private static string Events(params (long From, long To, string Text)[] cues)
        => System.Text.Json.JsonSerializer.Serialize(new { TrackEvents = cues.Select((c, i) => new { Id = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), c.Text, StartPositionTicks = c.From * 10_000_000, EndPositionTicks = c.To * 10_000_000 }) });

    private static List<(long From, long To, string Text)> Read(string json)
        => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("TrackEvents").EnumerateArray()
            .Select(e => (e.GetProperty("StartPositionTicks").GetInt64() / 10_000_000, e.GetProperty("EndPositionTicks").GetInt64() / 10_000_000, e.GetProperty("Text").GetString()!))
            .ToList();

    [Fact]
    public void A_json_track_with_lines_on_screen_together_shows_both()
    {
        var joined = SubtitleOverlap.JoinEvents(Events((1, 5, "HOTEL"), (2, 4, "Bienvenidos")));

        Assert.NotNull(joined);
        Assert.Equal(new List<(long, long, string)> { (1, 2, "HOTEL"), (2, 4, "HOTEL\nBienvenidos"), (4, 5, "HOTEL") }, Read(joined!));
    }

    [Fact]
    public void A_json_track_without_overlaps_or_one_it_cant_keep_is_left_alone()
    {
        Assert.Null(SubtitleOverlap.JoinEvents(Events((1, 2, "Uno"), (3, 4, "Dos"))));
        Assert.Null(SubtitleOverlap.JoinEvents("{\"TrackEvents\":[{\"Id\":\"1\",\"Text\":\"a\",\"StartPositionTicks\":\"1\",\"EndPositionTicks\":5}]}"));
        Assert.Null(SubtitleOverlap.JoinEvents("{\"TrackEvents\":[],\"Other\":1}"));
        Assert.Null(SubtitleOverlap.JoinEvents("not json"));
        Assert.Null(SubtitleOverlap.JoinEvents("{\"TrackEvents\":[{\"Id\":\"1\",\"Text\":\"a\",\"StartPositionTicks\":1,\"EndPositionTicks\":5,\"Style\":\"x\"},{\"Id\":\"2\",\"Text\":\"b\",\"StartPositionTicks\":2,\"EndPositionTicks\":4}]}"));
    }

    [Fact]
    public void A_json_track_with_a_position_tag_is_still_joined()
    {
        var joined = SubtitleOverlap.JoinEvents(Events((1, 5, "{\\an8}HOTEL"), (2, 4, "Abajo")));

        Assert.Equal("{\\an8}HOTEL\nAbajo", Read(joined!)[1].Text);
    }

    [Fact]
    public void The_same_line_twice_at_once_in_a_json_track_shows_once()
    {
        var joined = SubtitleOverlap.JoinEvents(Events((10, 14, "¡Theo!"), (12, 16, "¡Theo!")));

        Assert.Equal(new List<(long, long, string)> { (10, 12, "¡Theo!"), (12, 14, "¡Theo!"), (14, 16, "¡Theo!") }, Read(joined!));
    }
}
