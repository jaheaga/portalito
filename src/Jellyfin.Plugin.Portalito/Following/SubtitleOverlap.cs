using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Joins subtitle lines that are on screen at the same time into one, one under the other. A file made from a styled
/// original keeps a sign ("Hotel ...") and the line spoken over it, or two people talking at once, as cues that overlap
/// in time, with no position: Wholphin's player draws each such SRT cue at the bottom, on top of each other (2026-12-27,
/// 25 of 290 cues of one episode). One cue with both lines shows in every app. A cue that only runs into the next by a
/// moment (<see cref="Nudge"/>) is ended where the next starts instead, so a line doesn't flash doubled.
/// </summary>
internal static partial class SubtitleOverlap
{
    /// <summary>An overlap this short is a timing slip, not two lines meant together.</summary>
    internal static readonly TimeSpan Nudge = TimeSpan.FromMilliseconds(250);

    private sealed record Cue(TimeSpan Start, TimeSpan End, string Text, int Order);

    // A span of the joined file: the original cues on screen during it.
    private sealed record Span(TimeSpan Start, TimeSpan End, IReadOnlyList<Cue> On);

    [GeneratedRegex(@"^[ \t]*([0-9]{1,3}:)?([0-9]{1,2}):([0-9]{2})[,.]([0-9]{1,3})[ \t]*-->[ \t]*([0-9]{1,3}:)?([0-9]{1,2}):([0-9]{2})[,.]([0-9]{1,3})[ \t]*$")]
    private static partial Regex Timing();

    [GeneratedRegex(@"\n(?:[ \t]*\n)+")]
    private static partial Regex BlankLine();

    /// <summary>
    /// <paramref name="body"/> (SRT or WebVTT, by <paramref name="format"/>) with overlapping cues joined; null when there
    /// is nothing to change or the file has anything this can't keep as it is (cue settings or position tags, styles,
    /// notes, a timing it can't read). With a <paramref name="window"/> (one piece of a stream's subtitles, whose cues
    /// carry the title's own times) every cue is also cut to the piece's time: a line that runs across two pieces is
    /// joined differently in each, and an app that puts the pieces together must not get it twice.
    /// </summary>
    internal static string? Join(string body, string? format, (TimeSpan From, TimeSpan To)? window = null)
    {
        var vtt = string.Equals(format, "vtt", StringComparison.OrdinalIgnoreCase);
        if (!vtt && !string.Equals(format, "srt", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            // A piece this can't join (cue settings, position tags) is still cut to its time, as its neighbours are: an
            // app that drops a line repeated across pieces must see the same timing in both.
            return JoinText(body, vtt, window) is { } joined ? joined : window is { } piece && vtt ? Clip(body, piece) : null;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // A file this can't read is served as it came.
            return null;
        }
    }

    /// <summary>
    /// Jellyfin's JSON subtitle track (<c>Stream.js</c>: <c>{"TrackEvents":[{"Id","Text","StartPositionTicks",
    /// "EndPositionTicks"}]}</c>) with overlapping lines joined, as <see cref="Join"/> does for a file; null when there is
    /// nothing to change or it holds anything this can't keep (another field, a time that isn't a number). A position tag
    /// (<c>{\an8}</c>) is kept in its line: the web client strips every such tag before drawing, so it never placed a
    /// line anywhere there, and a track with one sign is still joined. The web client asks for it
    /// where it draws subtitles itself (TV apps on a browser engine), and shows only the first line on screen at a time:
    /// a sign or a second speaker over another line was never shown (jellyfin-web <c>updateSubtitleText</c>, 2026-12-30).
    /// </summary>
    internal static string? JoinEvents(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || document.RootElement.EnumerateObject().Count() != 1
                || !document.RootElement.TryGetProperty("TrackEvents", out var events)
                || events.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }

            var cues = new List<Cue>();
            foreach (var e in events.EnumerateArray())
            {
                if (e.ValueKind != System.Text.Json.JsonValueKind.Object
                    || e.EnumerateObject().Any(f => f.Name is not ("Id" or "Text" or "StartPositionTicks" or "EndPositionTicks"))
                    || !e.TryGetProperty("Text", out var text) || text.ValueKind != System.Text.Json.JsonValueKind.String
                    || !e.TryGetProperty("StartPositionTicks", out var start) || start.ValueKind != System.Text.Json.JsonValueKind.Number || !start.TryGetInt64(out var from)
                    || !e.TryGetProperty("EndPositionTicks", out var end) || end.ValueKind != System.Text.Json.JsonValueKind.Number || !end.TryGetInt64(out var to))
                {
                    return null;
                }

                cues.Add(new Cue(TimeSpan.FromTicks(from), TimeSpan.FromTicks(to), text.GetString()!, cues.Count));
            }

            var spans = Spans(cues, null, out var changed);
            if (!changed)
            {
                return null;
            }

            var result = new { TrackEvents = spans.Select((span, i) => new
            {
                Id = (i + 1).ToString(CultureInfo.InvariantCulture),
                Text = Text(span),
                StartPositionTicks = span.Start.Ticks,
                EndPositionTicks = span.End.Ticks,
            }) };
            return System.Text.Json.JsonSerializer.Serialize(result);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? JoinText(string body, bool vtt, (TimeSpan From, TimeSpan To)? window)
    {
        var newline = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var blocks = BlankLine().Split(body.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF'))
            .Select(b => b.Trim('\n')).Where(b => b.Trim().Length > 0).ToList();

        string? header = null;
        var cues = new List<Cue>();
        foreach (var block in blocks)
        {
            var lines = block.Split('\n');
            var at = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (at < 0)
            {
                // Only the WebVTT header may come without a timing, and only before the first cue.
                if (vtt && cues.Count == 0 && header is null && block.StartsWith("WEBVTT", StringComparison.Ordinal))
                {
                    header = block;
                    continue;
                }

                // An SRT cue's text may hold blank lines (a menu on screen, one option a line): what follows them is
                // still that cue's, as Jellyfin reads it -- not a damaged file.
                // A lone number, a broken timing or a position tag isn't such text: the file is served as it came.
                if (!vtt && cues.Count > 0 && !LooksLikeCueStart(lines) && !block.Contains("{\\", StringComparison.Ordinal))
                {
                    cues[^1] = cues[^1] with { Text = cues[^1].Text.Length == 0 ? block : cues[^1].Text + "\n" + block };
                    continue;
                }

                return null;
            }

            // Anything before the timing other than one id line (an SRT number, a WebVTT cue id) isn't a plain cue, and
            // a position tag ({\an8} -- a sign at the top) is one this would move with the lines it joins.
            var text = string.Join("\n", lines.Skip(at + 1));
            if (at > 1 || Timing().Match(lines[at]) is not { Success: true } m || text.Contains("{\\", StringComparison.Ordinal))
            {
                return null;
            }

            cues.Add(new Cue(Time(m, 1), Time(m, 5), text, cues.Count));
        }

        if (vtt && header is null)
        {
            return null;
        }

        var spans = Spans(cues, window, out var changed);
        if (!changed)
        {
            return null;
        }

        var result = new StringBuilder();
        if (vtt)
        {
            result.Append(header).Append("\n\n");
        }

        var separator = vtt ? '.' : ',';
        for (var i = 0; i < spans.Count; i++)
        {
            if (!vtt)
            {
                result.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            result.Append(Format(spans[i].Start, separator)).Append(" --> ").Append(Format(spans[i].End, separator)).Append('\n')
                .Append(Text(spans[i])).Append("\n\n");
        }

        return newline == "\n" ? result.ToString() : result.ToString().Replace("\n", newline, StringComparison.Ordinal);
    }

    /// <summary>The lines on screen, the earliest-started on top; the same line twice (a styled original's layers) once.</summary>
    private static string Text(Span span)
        => string.Join("\n", span.On.Select(c => c.Text).Where(t => t.Trim().Length > 0).Distinct(StringComparer.Ordinal));

    /// <summary>The cues as spans that don't overlap, in time order; <paramref name="changed"/> is false when they already were.</summary>
    private static List<Span> Spans(List<Cue> cues, (TimeSpan From, TimeSpan To)? window, out bool changed)
    {
        var sorted = cues.Where(c => c.End > c.Start && c.Text.Trim().Length > 0).OrderBy(c => c.Start).ThenBy(c => c.Order).ToList();
        changed = false;

        // A slip into the next line is cut where that one starts.
        for (var i = 0; i + 1 < sorted.Count; i++)
        {
            var next = sorted[i + 1];
            if (next.Start < sorted[i].End && sorted[i].End - next.Start <= Nudge && next.Start > sorted[i].Start
                && (i + 2 >= sorted.Count || sorted[i + 2].Start >= sorted[i].End))
            {
                sorted[i] = sorted[i] with { End = next.Start };
                changed = true;
            }
        }

        // Every moment a cue starts or ends opens a span showing the cues on then (one sweep over the cues in time order).
        var marks = sorted.SelectMany(c => new[] { c.Start, c.End }).Distinct().Order().ToList();
        var spans = new List<Span>();
        var active = new List<Cue>();
        var nextCue = 0;
        for (var i = 0; i + 1 < marks.Count; i++)
        {
            var (from, to) = (marks[i], marks[i + 1]);
            active.RemoveAll(c => c.End <= from);
            while (nextCue < sorted.Count && sorted[nextCue].Start <= from)
            {
                active.Add(sorted[nextCue++]);
            }

            if (active.Count == 0)
            {
                continue;
            }

            changed |= active.Count > 1;
            var on = active.ToList();
            if (spans.Count > 0 && spans[^1].End == from && spans[^1].On.SequenceEqual(on))
            {
                spans[^1] = spans[^1] with { End = to };
            }
            else
            {
                spans.Add(new Span(from, to, on));
            }
        }

        // A sliver the split left where two lines end (or start) a moment apart is folded into the span beside it when
        // that one shows all its lines -- never a short line of its own, which would vanish or show early and long.
        for (var i = 0; i < spans.Count; i++)
        {
            if (spans[i].End - spans[i].Start >= Nudge)
            {
                continue;
            }

            if (i > 0 && spans[i - 1].End == spans[i].Start && Within(spans[i], spans[i - 1]))
            {
                spans[i - 1] = spans[i - 1] with { End = spans[i].End };
                spans.RemoveAt(i--);
            }
            else if (i + 1 < spans.Count && spans[i + 1].Start == spans[i].End && Within(spans[i], spans[i + 1]))
            {
                spans[i + 1] = spans[i + 1] with { Start = spans[i].Start };
                spans.RemoveAt(i--);
            }
        }

        if (window is { } piece)
        {
            var clipped = new List<Span>();
            foreach (var span in spans)
            {
                var (from, to) = (span.Start > piece.From ? span.Start : piece.From, span.End < piece.To ? span.End : piece.To);
                if (to > from)
                {
                    clipped.Add(span with { Start = from, End = to });
                }
            }

            changed |= clipped.Count != spans.Count || clipped.Zip(spans).Any(p => p.First != p.Second);
            spans = clipped;
        }

        return spans;
    }

    // Every line of the sliver is on in the span beside it, so folding it in shows nothing new.
    private static bool Within(Span sliver, Span beside) => sliver.On.All(beside.On.Contains);

    [GeneratedRegex(@"^([ \t]*([0-9]{1,3}:)?([0-9]{1,2}):([0-9]{2})[,.]([0-9]{1,3})[ \t]*-->[ \t]*([0-9]{1,3}:)?([0-9]{1,2}):([0-9]{2})[,.]([0-9]{1,3}))((?:[ \t].*)?)$")]
    private static partial Regex TimingWithSettings();

    /// <summary>A WebVTT piece with every cue's time cut to <paramref name="piece"/>, its settings kept; null when nothing changes.</summary>
    private static string? Clip(string body, (TimeSpan From, TimeSpan To) piece)
    {
        var newline = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var blocks = BlankLine().Split(body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'));
        var kept = new List<string>();
        var changed = false;
        foreach (var block in blocks)
        {
            var lines = block.Split('\n');
            var at = Array.FindIndex(lines, l => l.Contains("-->", StringComparison.Ordinal));
            if (at < 0)
            {
                kept.Add(block);
                continue;
            }

            if (TimingWithSettings().Match(lines[at]) is not { Success: true } m || Timing().Match(m.Groups[1].Value) is not { Success: true } t)
            {
                return null;
            }

            var (start, end) = (Time(t, 1), Time(t, 5));
            var (from, to) = (start > piece.From ? start : piece.From, end < piece.To ? end : piece.To);
            if (to <= from)
            {
                changed = true;
                continue;
            }

            if (from != start || to != end)
            {
                lines[at] = Format(from, '.') + " --> " + Format(to, '.') + m.Groups[10].Value;
                changed = true;
            }

            kept.Add(string.Join("\n", lines));
        }

        return changed ? (string.Join("\n\n", kept) + "\n\n").Replace("\n", newline, StringComparison.Ordinal) : null;
    }

    [GeneratedRegex(@"^[ \t]*[0-9]+[ \t]*$|^[ \t]*[0-9]+:[0-9]+:[0-9]+")]
    private static partial Regex CueStartLike();

    // An index alone, or a line that starts like a timing (one with a broken arrow), in the block's first two lines.
    private static bool LooksLikeCueStart(string[] lines) => lines.Take(2).Any(l => CueStartLike().IsMatch(l));

    private static TimeSpan Time(Match m, int group)
    {
        int Part(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value.TrimEnd(':'), CultureInfo.InvariantCulture) : 0;
        var fraction = m.Groups[group + 3].Value.PadRight(3, '0');
        return new TimeSpan(0, Part(group), Part(group + 1), Part(group + 2), int.Parse(fraction, CultureInfo.InvariantCulture));
    }

    private static string Format(TimeSpan time, char separator)
        => string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}{separator}{time.Milliseconds:000}");
}
