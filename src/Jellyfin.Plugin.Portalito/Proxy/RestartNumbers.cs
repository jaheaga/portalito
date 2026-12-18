using System.Globalization;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Keeps an IPTV live channel's segment numbers going up when the panel restarts the channel. A panel runs a channel
/// only while someone watches it and restarts it when its own source breaks; the restarted channel numbers its segments
/// from 0 again (measured 2026-12-09: "Media sequence changed unexpectedly: 14 -> 0" five minutes into a channel).
/// ffmpeg follows a live playlist by number alone, so it waited for the numbers it had already passed and, a minute
/// later, ended the stream. Here a playlist that went back (it starts or ends before the last one did) continues right after the last number given out,
/// unless it still lists a segment of the one before it in its place -- the same file name, length and number (a
/// restarted channel reuses its names, from 0) -- and ends no more than <see cref="MaxStepBack"/> segments before that
/// one did: a new panel session for the same run may start a segment or two behind.
/// </summary>
/// <remarks>Not thread-safe: one instance per channel, used under that channel's lock.</remarks>
public sealed class RestartNumbers
{
    private const string Tag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string TargetTag = "#EXT-X-TARGETDURATION:";

    /// <summary>How many segments before the last list's end a list of the same run may end.</summary>
    public const int MaxStepBack = 2;

    private long _offset;
    private long _lastSource = -1;
    private long _lastEnd;
    private long _nextNumber;
    private Dictionary<string, long> _lastSegments = new(StringComparer.Ordinal);

    /// <summary>Gets the last playlist's <c>#EXT-X-TARGETDURATION</c>: how long its longest segment may be; null when it gave none.</summary>
    public TimeSpan? TargetDuration { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the last playlist listed a segment the one before it didn't (true when that can't
    /// be told: no number, no segments). A channel that stays false has stopped being fed.
    /// </summary>
    public bool Advanced { get; private set; } = true;

    /// <summary>Gets a value indicating whether the last playlist was taken for the channel starting over.</summary>
    public bool Restarted { get; private set; }

    /// <summary>Gets a value indicating whether the last restart was a source change (<see cref="NewSource"/>), not the panel's.</summary>
    public bool Forced { get; private set; }

    private bool _newSource;

    /// <summary>
    /// The next list comes from another source (a backup feed): its numbers carry on right after the last ones given out,
    /// whatever its own are, as after a restart -- higher ones would make players jump ahead, overlapping ones reuse
    /// numbers they've passed.
    /// </summary>
    public void NewSource() => _newSource = true;

    /// <summary>The source change didn't happen (it didn't answer).</summary>
    public void CancelNewSource() => _newSource = false;

    /// <summary>The numbering as it is now, to put back with <see cref="Restore"/> when a list it read is turned down.</summary>
    public object Save() => (_offset, _lastSource, _lastEnd, _nextNumber, new Dictionary<string, long>(_lastSegments, StringComparer.Ordinal), TargetDuration, Advanced, Restarted, Forced, _newSource);

    /// <summary>Puts back the numbering <see cref="Save"/> gave.</summary>
    public void Restore(object saved)
    {
        (_offset, _lastSource, _lastEnd, _nextNumber, _lastSegments, var target, var advanced, var restarted, var forced, _newSource)
            = ((long, long, long, long, Dictionary<string, long>, TimeSpan?, bool, bool, bool, bool))saved;
        TargetDuration = target;
        Advanced = advanced;
        Restarted = restarted;
        Forced = forced;
    }

    /// <summary>
    /// <paramref name="playlist"/> (as the panel sent it) with its <c>#EXT-X-MEDIA-SEQUENCE</c> moved so numbers never
    /// start over. A playlist without that tag, or without segments, comes back unchanged.
    /// </summary>
    public string Renumber(string playlist)
    {
        var lines = playlist.Split('\n');
        var tagLine = -1;
        long source = 0;
        var listed = new List<string>();
        TimeSpan? target = null;
        var length = string.Empty;
        var unreadable = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith(TargetTag, StringComparison.Ordinal))
            {
                target = double.TryParse(line.AsSpan(TargetTag.Length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 3600
                    ? TimeSpan.FromSeconds(seconds)
                    : target;
            }
            else if (line.StartsWith(Tag, StringComparison.Ordinal))
            {
                unreadable |= tagLine >= 0 || !long.TryParse(line.AsSpan(Tag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out source);
                tagLine = i;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                length = line;
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                // A segment is its file name and length: the address around the name may change with the panel session.
                var end = line.IndexOfAny(new[] { '?', '#' });
                var path = end < 0 ? line : line[..end];
                listed.Add(path[(path.LastIndexOf('/') + 1)..] + "\u001f" + length);
                length = string.Empty;
            }
        }

        TargetDuration = target;
        Restarted = false;
        if (tagLine < 0 || unreadable || listed.Count == 0)
        {
            Advanced = true; // can't be told
            return playlist;
        }

        // Each segment with the panel's number for it: the same name under another number is another segment.
        var segments = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < listed.Count; i++)
        {
            segments[listed[i]] = source + i;
        }

        bool Known(KeyValuePair<string, long> segment) => _lastSegments.TryGetValue(segment.Key, out var number) && number == segment.Value;
        var listEnd = source + listed.Count;
        // Gone back: it starts, or ends, before the last list did (a run that restarts young starts at 0 both times).
        var back = _lastSource >= 0 && (source < _lastSource || listEnd < _lastEnd);
        Restarted = _newSource || (back && (!segments.Any(Known) || _lastEnd - listEnd > MaxStepBack));
        Forced = _newSource;
        _newSource = false;
        Advanced = Restarted || !segments.All(Known);
        if (Restarted)
        {
            _offset = _nextNumber - source;
        }

        _lastSource = source;
        _lastEnd = listEnd;
        _lastSegments = segments;
        _nextNumber = Math.Max(_nextNumber, listEnd + _offset);
        if (_offset == 0)
        {
            return playlist;
        }

        lines[tagLine] = Tag + (source + _offset).ToString(CultureInfo.InvariantCulture) + (lines[tagLine].EndsWith('\r') ? "\r" : string.Empty);
        return string.Join('\n', lines);
    }
}
