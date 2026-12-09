using System.Collections.Concurrent;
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
/// read keeps its number, and a new one always gets the next.
/// <para>
/// A segment is told apart by its file name alone -- not its host, folders or query -- so the same file is recognized
/// after a CDN failover, a redirect to another edge, or a panel that puts a per-request token in the path. Thread-safe;
/// one instance per channel (<see cref="LiveSequencers"/>), shared by everyone watching it: numbers depend only on the
/// segments, not on who asks.
/// </para>
/// </remarks>
public sealed partial class LiveSequencer
{
    /// <summary>How many segments are remembered: far more than any live window (a few dozen).</summary>
    public const int Remembered = 256;

    private readonly Dictionary<string, long> _numbers = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();
    private long _next = -1;

    /// <summary>
    /// <paramref name="playlist"/> with its <c>#EXT-X-MEDIA-SEQUENCE</c> set from the stable numbers of the segments it
    /// lists. The first playlist keeps the CDN's own number; after that, the newest segment already numbered anchors the
    /// list, and a list with none seen before continues after the last number given (its segments are all new). A
    /// playlist without that tag, without segments, or whose segments can't be told apart by name comes back unchanged.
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
        if (keys.Count == 0 || keys.Any(k => k is null) || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
        {
            return playlist;
        }

        long first;
        lock (_gate)
        {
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

    /// <summary>A segment's identity: the file name of its URI (no host, folders or query); null when it has none.</summary>
    private static string? Key(string line, Uri? baseUri)
    {
        var uri = Uri.TryCreate(line, UriKind.Absolute, out var absolute)
            ? absolute
            : baseUri is not null && Uri.TryCreate(baseUri, line, out var relative) ? relative : null;
        var name = uri is null ? null : Uri.UnescapeDataString(uri.Segments[^1]);
        return string.IsNullOrEmpty(name) || name.EndsWith('/') ? null : name;
    }

    [GeneratedRegex(@"#EXT-X-MEDIA-SEQUENCE:\s*(\d+)")]
    private static partial Regex SequenceRegex();
}

/// <summary>
/// The <see cref="LiveSequencer"/> of each live channel. One instance lives as long as the plugin runtime, so a settings
/// change that rebuilds the proxy service keeps the numbers players already follow; a channel unused for
/// <see cref="IdleAfter"/> is dropped, so channels zapped through don't pile up.
/// </summary>
public sealed class LiveSequencers
{
    /// <summary>How long a channel's numbers outlive its last playlist: longer than any pause before a player gives up.</summary>
    public static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many channels have numbers right now.</summary>
    public int Count => _entries.Count;

    /// <summary>The sequencer for <paramref name="channel"/> (created on first use), marked used at <paramref name="now"/>; idle ones are dropped.</summary>
    public LiveSequencer For(string channel, DateTimeOffset now)
    {
        var entry = _entries.GetOrAdd(channel, _ => new Entry(new LiveSequencer()));
        entry.LastUsed = now;
        foreach (var (key, other) in _entries)
        {
            if (now - other.LastUsed > IdleAfter)
            {
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, other));
            }
        }

        return entry.Sequencer;
    }

    private sealed class Entry(LiveSequencer sequencer)
    {
        public LiveSequencer Sequencer { get; } = sequencer;

        public DateTimeOffset LastUsed { get; set; }
    }
}
