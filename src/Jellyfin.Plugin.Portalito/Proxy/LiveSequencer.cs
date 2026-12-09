using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Gives one live channel's segments sequence numbers that never change: a segment keeps the number it got the first
/// time a playlist listed it, and every playlist served goes out with the <c>#EXT-X-MEDIA-SEQUENCE</c> those numbers
/// imply.
/// </summary>
/// <remarks>
/// ffmpeg's HLS demuxer follows a live playlist by sequence number alone. The portal's CDN now and then shifts the
/// number by one while listing the same files (measured 2026-12-08 on a sports channel: a segment fetched in full was
/// fetched again after the next reload, and a later one was skipped). A repeated segment feeds its audio a second time,
/// so the copied audio track goes seconds back in time ("Non-monotonic DTS") and an Android TV player stutters and
/// restarts the channel; a skipped one is a jump. Numbering by the segment itself makes both impossible: a file already
/// read keeps its number, and a new one always gets the next. Thread-safe; one instance per channel, shared by everyone
/// watching it (numbers depend only on the segments, not on who asks).
/// </remarks>
public sealed partial class LiveSequencer
{
    /// <summary>How many segments are remembered: far more than any live window (a few dozen).</summary>
    public const int Remembered = 512;

    private readonly Dictionary<string, long> _numbers = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();
    private long _next = -1;

    /// <summary>
    /// <paramref name="playlist"/> with its <c>#EXT-X-MEDIA-SEQUENCE</c> set from the stable numbers of the segments it
    /// lists (relative URIs resolved against <paramref name="baseUri"/>; a segment is told apart by its URI without the
    /// query). A playlist without that tag or without segments comes back unchanged. The first playlist keeps the CDN's
    /// own number; after that, new segments continue from the last number given, even when the CDN's list moved on
    /// entirely.
    /// </summary>
    public string Renumber(string playlist, Uri? baseUri)
    {
        var lines = playlist.Split('\n');
        var tagIndex = Array.FindIndex(lines, l => l.TrimStart().StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal));
        if (tagIndex < 0)
        {
            return playlist;
        }

        var keys = lines
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => Key(l, baseUri))
            .ToList();
        if (keys.Count == 0 || keys.Any(k => k is null))
        {
            return playlist;
        }

        long first;
        lock (_gate)
        {
            // The newest segment already numbered anchors the list; failing that, continue after the last number given
            // (the very first list keeps the CDN's own number).
            var anchor = keys.FindLastIndex(k => _numbers.ContainsKey(k!));
            first = anchor >= 0
                ? _numbers[keys[anchor]!] - anchor
                : _next >= 0 ? _next : UpstreamSequence(lines[tagIndex]) ?? 0;

            for (var i = 0; i < keys.Count; i++)
            {
                if (_numbers.TryAdd(keys[i]!, first + i))
                {
                    _order.Enqueue(keys[i]!);
                }
            }

            _next = Math.Max(_next, first + keys.Count);
            while (_order.Count > Remembered)
            {
                _numbers.Remove(_order.Dequeue());
            }
        }

        var indent = lines[tagIndex][..(lines[tagIndex].Length - lines[tagIndex].TrimStart().Length)];
        var carriage = lines[tagIndex].EndsWith('\r') ? "\r" : string.Empty;
        lines[tagIndex] = indent + "#EXT-X-MEDIA-SEQUENCE:" + first.ToString(CultureInfo.InvariantCulture) + carriage;
        return string.Join('\n', lines);
    }

    private static long? UpstreamSequence(string tagLine)
        => SequenceRegex().Match(tagLine) is { Success: true } m
           && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;

    /// <summary>A segment's identity: its absolute URI without the query (tokens there change from one reload to the next).</summary>
    private static string? Key(string line, Uri? baseUri)
    {
        var uri = Uri.TryCreate(line, UriKind.Absolute, out var absolute)
            ? absolute
            : baseUri is not null && Uri.TryCreate(baseUri, line, out var relative) ? relative : null;
        return uri?.GetLeftPart(UriPartial.Path);
    }

    [GeneratedRegex(@"#EXT-X-MEDIA-SEQUENCE:\s*(\d+)")]
    private static partial Regex SequenceRegex();
}
