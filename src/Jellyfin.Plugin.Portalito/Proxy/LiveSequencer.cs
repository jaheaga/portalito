using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Keeps one live channel's segment numbers steady when the CDN shifts its own numbering by a segment or two for the
/// same files. Every playlist goes out with the CDN's <c>#EXT-X-MEDIA-SEQUENCE</c> plus a per-channel offset; the
/// offset only moves when files already served would otherwise change number by at most <see cref="MaxShift"/> (two or
/// more of them agreeing, or a single one that doesn't take the newest number back), and after a restart of the CDN's
/// numbering it carries on after the last number served.
/// </summary>
/// <remarks>
/// ffmpeg's HLS demuxer follows a live playlist by sequence number alone. The portal's CDN now and then lists the same
/// files one number off (measured 2026-12-08 on a sports channel: a segment fetched in full was fetched again after
/// the next reload, and a later one was skipped). A repeated segment feeds its audio a second time, so the copied audio
/// track goes seconds back in time ("Non-monotonic DTS") and an Android TV player stutters and restarts the channel.
/// <para>
/// The CDN's own numbering is followed otherwise -- it is what tells new segments, lagging edges and restarts apart --
/// and a file is recognized by its name (no host, folders or query) only to pin a small shift: a name met again far
/// from where its number says (a panel that recycles names, a token in the name) is ignored. A list whose names can't
/// be told apart keeps the current offset. Thread-safe; one instance per channel (<see cref="LiveSequencers"/>), shared
/// by everyone watching it: numbers depend only on the segments, not on who asks.
/// </para>
/// </remarks>
public sealed partial class LiveSequencer
{
    /// <summary>The largest shift of the CDN's numbering, for files already served, that is corrected.</summary>
    public const int MaxShift = 2;

    /// <summary>How many file names are remembered: far more than any live window (a few dozen).</summary>
    public const int Remembered = 256;

    private readonly Dictionary<string, long> _numbers = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();
    private long _offset;
    private long _lastEnd = -1;

    /// <summary>
    /// <paramref name="playlist"/> with its <c>#EXT-X-MEDIA-SEQUENCE</c> set to the CDN's number plus this channel's
    /// offset, the offset first corrected when the newest file already served sits within <see cref="MaxShift"/> of where
    /// that number puts it. A playlist without that tag comes back unchanged.
    /// </summary>
    public string Renumber(string playlist, Uri? baseUri)
    {
        var lines = playlist.Split('\n');
        var tagIndex = Array.FindIndex(lines, l => l.TrimStart().StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal));
        if (tagIndex < 0 || UpstreamSequence(lines[tagIndex]) is not { } upstream)
        {
            return playlist;
        }

        var keys = lines
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => Key(l, baseUri))
            .ToList();
        var named = keys.Count > 0 && keys.All(k => k is not null) && keys.Distinct(StringComparer.Ordinal).Count() == keys.Count;

        long first;
        lock (_gate)
        {
            first = upstream + _offset;

            // What the files already numbered say the list's first number is: one value when they agree.
            var known = named
                ? keys.Select((k, i) => _numbers.TryGetValue(k!, out var n) ? n - i : (long?)null).OfType<long>().ToList()
                : new List<long>();
            var agreed = known.Count > 0 && known.All(n => n == known[0]) ? known[0] : (long?)null;

            if (known.Count == 0 && _lastEnd >= 0 && first + keys.Count - 1 + MaxShift < _lastEnd)
            {
                // Nothing in the list was served before and its numbers fell well back (a restart, another CDN): start
                // over, carrying on after the last number served so players move on instead of waiting.
                _numbers.Clear();
                _order.Clear();
                first = _lastEnd + 1;
            }
            else if (agreed is { } pinned && pinned >= 0 && Math.Abs(pinned - first) <= MaxShift
                     && (known.Count >= 2 || pinned + keys.Count - 1 >= _lastEnd))
            {
                // Two or more known files agreeing are the true numbering, even from a lagging edge. A single match may
                // be a recycled name, so it is trusted only if it doesn't take the newest number back.
                first = pinned;
            }
            else if (agreed is { } far && Math.Abs(far - first) > MaxShift)
            {
                // Names met far from their old numbers were recycled: they are new files now.
                foreach (var k in keys)
                {
                    _numbers.Remove(k!);
                }
            }

            first = Math.Max(0, first);
            _offset = first - upstream;
            _lastEnd = Math.Max(_lastEnd, first + keys.Count - 1);
            if (named)
            {
                // Only names not numbered yet get a number: a file keeps the one it was first served with, so a list
                // whose correction was refused can't rewrite the numbers of files already played.
                for (var i = 0; i < keys.Count; i++)
                {
                    if (_numbers.TryAdd(keys[i]!, first + i))
                    {
                        _order.Enqueue(keys[i]!);
                    }
                }

                while (_order.Count > Remembered)
                {
                    _numbers.Remove(_order.Dequeue());
                }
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

    private readonly Dictionary<string, (LiveSequencer Sequencer, DateTimeOffset LastUsed)> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>How many channels have numbers right now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>The sequencer for <paramref name="channel"/> (created on first use), marked used at <paramref name="now"/>; idle ones are dropped.</summary>
    public LiveSequencer For(string channel, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var key in _entries.Where(e => now - e.Value.LastUsed > IdleAfter).Select(e => e.Key).ToList())
            {
                _entries.Remove(key);
            }

            var sequencer = _entries.TryGetValue(channel, out var entry) ? entry.Sequencer : new LiveSequencer();
            _entries[channel] = (sequencer, now);
            return sequencer;
        }
    }
}
