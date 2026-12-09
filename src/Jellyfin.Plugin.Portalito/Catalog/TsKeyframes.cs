using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Portalito.Catalog;

/// <summary>
/// Where a portal title's keyframes are in its MPEG-TS file: the byte offset of each keyframe's first packet and its
/// presentation time, plus the PAT and PMT packets a player needs before any part. Built once per title by reading only
/// the 188-byte packet headers (<see cref="TsKeyframeScanner"/>), it lets the plugin cut the file into HLS parts that
/// each start on a keyframe, without ffmpeg (<see cref="Playlist"/>).
/// </summary>
/// <param name="Size">The file's length, when it was read.</param>
/// <param name="TableOffset">Where the PAT packet is (the PMT follows it).</param>
/// <param name="TableLength">The PAT and PMT packets' length together.</param>
/// <param name="Offsets">Each keyframe's first packet, in file order.</param>
/// <param name="Times">Each keyframe's presentation time in seconds (90 kHz PTS / 90000).</param>
public sealed record TsKeyframeIndex(
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("tableOffset")] long TableOffset,
    [property: JsonPropertyName("tableLength")] int TableLength,
    [property: JsonPropertyName("offsets")] IReadOnlyList<long> Offsets,
    [property: JsonPropertyName("times")] IReadOnlyList<double> Times)
{
    /// <summary>The part length aimed for: each part runs from a keyframe to the first one at least this much later.</summary>
    public const double TargetPart = 6.0;

    /// <summary>Whether the index can cut parts: tables found and at least two keyframes in order.</summary>
    [JsonIgnore]
    public bool Usable => TableLength > 0 && Offsets.Count >= 2 && Offsets.Count == Times.Count;

    /// <summary>
    /// The HLS playlist: one part per run of keyframes about <see cref="TargetPart"/> long, each a byte range of the
    /// file at <paramref name="fileUrl"/> starting on a keyframe (the first one from the file's start), with its real
    /// length, and the PAT/PMT as its initialization section. The cuts are positions in the file, so every request for a
    /// part gets the same bytes: after a jump the player has nothing to reconcile.
    /// </summary>
    public string Playlist(string fileUrl)
    {
        var cuts = new List<int> { 0 };
        for (var i = 1; i < Times.Count; i++)
        {
            if (Times[i] - Times[cuts[^1]] >= TargetPart)
            {
                cuts.Add(i);
            }
        }

        // The last part runs to the file's end: its keyframes' span plus a typical gap between keyframes for the frames after
        // the last one (the file has no time of its own for its end).
        var gaps = Enumerable.Range(1, Times.Count - 1).Select(i => Times[i] - Times[i - 1]).OrderBy(g => g).ToList();
        var typicalGap = gaps[gaps.Count / 2];
        var parts = new List<(long Start, long Length, double Seconds)>(cuts.Count);
        for (var c = 0; c < cuts.Count; c++)
        {
            var start = c == 0 ? 0 : Offsets[cuts[c]];
            var end = c + 1 < cuts.Count ? Offsets[cuts[c + 1]] : Size;
            var seconds = c + 1 < cuts.Count ? Times[cuts[c + 1]] - Times[cuts[c]] : Times[^1] - Times[cuts[c]] + typicalGap;
            parts.Add((start, end - start, seconds));
        }

        var text = new StringBuilder(64 * parts.Count);
        var target = (int)Math.Ceiling(parts.Max(p => p.Seconds));
        text.Append("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:").Append(target.ToString(CultureInfo.InvariantCulture))
            .Append("\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-INDEPENDENT-SEGMENTS\n")
            .Append("#EXT-X-MAP:URI=\"").Append(fileUrl).Append("\",BYTERANGE=\"")
            .Append(TableLength.ToString(CultureInfo.InvariantCulture)).Append('@').Append(TableOffset.ToString(CultureInfo.InvariantCulture)).Append("\"\n");
        foreach (var (start, length, seconds) in parts)
        {
            text.Append("#EXTINF:").Append(seconds.ToString("0.000000", CultureInfo.InvariantCulture)).Append(",\n")
                .Append("#EXT-X-BYTERANGE:").Append(length.ToString(CultureInfo.InvariantCulture)).Append('@').Append(start.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(fileUrl).Append('\n');
        }

        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }
}

/// <summary>
/// Reads an MPEG-TS file's keyframes from its packet headers alone: the video stream is the first H.264/HEVC/MPEG-2
/// one the PMT lists, and a keyframe is a packet of it whose adaptation field sets <c>random_access_indicator</c>, its
/// time the PES header's PTS in the same packet. Measured 2026-12-09 on three portal titles: the same 677, 1,767 and
/// 3,529 keyframes ffprobe finds, at the same offsets and times. Feed it the file in order or in ranges
/// (<see cref="Feed"/> takes whole packets at their file offset), then <see cref="Build"/>. Ranges read apart each get
/// their own scanner from the first one (<see cref="ForRange"/>, which knows the video stream), merged with
/// <see cref="Build(long, IEnumerable{TsKeyframeScanner})"/>. Not thread-safe: one scanner per reader.
/// </summary>
public sealed class TsKeyframeScanner
{
    private const int PacketSize = 188;

    private readonly List<(long Offset, long? Pts)> _keys = new();
    private int _pmtPid = -1;
    private int _videoPid = -1;
    private long _patOffset = -1;
    private long _pmtOffset = -1;

    /// <summary>
    /// Gets a value indicating whether the stream's tables were found as the playlist needs them: the PAT, the PMT right
    /// after it (they make the parts' initialization section), and a video stream in it.
    /// </summary>
    public bool HasTables => _videoPid >= 0 && _patOffset >= 0 && _pmtOffset == _patOffset + PacketSize;

    /// <summary>A scanner for another range of the same file: it knows the video stream already.</summary>
    public TsKeyframeScanner ForRange() => new() { _pmtPid = _pmtPid, _videoPid = _videoPid, _patOffset = _patOffset, _pmtOffset = _pmtOffset };

    /// <summary>
    /// Reads the whole packets in <paramref name="data"/>, found at file offset <paramref name="offset"/> (a multiple of
    /// 188). The tables must come first: give the file's start before the rest (any order after that).
    /// </summary>
    public void Feed(ReadOnlySpan<byte> data, long offset)
    {
        for (var at = 0; at + PacketSize <= data.Length; at += PacketSize)
        {
            var p = data.Slice(at, PacketSize);
            if (p[0] != 0x47)
            {
                continue;
            }

            var pid = ((p[1] & 0x1f) << 8) | p[2];
            var start = (p[1] & 0x40) != 0;
            var adaptation = (p[3] >> 4) & 3;
            var payload = 4;
            if ((adaptation & 2) != 0)
            {
                payload = 5 + p[4];
            }

            if (payload >= PacketSize)
            {
                continue;
            }

            if (pid == 0 && start && _pmtPid < 0)
            {
                // The first program's PMT (program 0 is the network table, not a program).
                var s = payload + 1 + p[payload];
                var sectionEnd = s + 3 + (((p[s + 1] & 0x0f) << 8) | p[s + 2]) - 4;
                for (var e = s + 8; e + 4 <= Math.Min(PacketSize, sectionEnd) && _pmtPid < 0; e += 4)
                {
                    if (((p[e] << 8) | p[e + 1]) != 0)
                    {
                        _pmtPid = ((p[e + 2] & 0x1f) << 8) | p[e + 3];
                        _patOffset = offset + at;
                    }
                }
            }
            else if (pid == _pmtPid && start && _videoPid < 0)
            {
                ReadPmt(p, payload);
                _pmtOffset = offset + at;
            }
            else if (pid == _videoPid && (adaptation & 2) != 0 && p[4] > 0 && (p[5] & 0x40) != 0)
            {
                _keys.Add((offset + at, start ? Pts(p[payload..]) : null));
            }
        }
    }

    /// <summary>The index of what was fed, in file order; null when the tables or the keyframe times are missing.</summary>
    public TsKeyframeIndex? Build(long size) => Build(size, Array.Empty<TsKeyframeScanner>());

    /// <summary>The index of what this scanner and <paramref name="ranges"/> (made by <see cref="ForRange"/>) were fed.</summary>
    public TsKeyframeIndex? Build(long size, IEnumerable<TsKeyframeScanner> ranges)
    {
        if (_videoPid < 0 || _patOffset < 0 || _pmtOffset != _patOffset + PacketSize)
        {
            return null;
        }

        var keys = _keys.Concat(ranges.SelectMany(r => r._keys)).Where(k => k.Pts is not null).OrderBy(k => k.Offset).ToList();
        if (keys.Count < 2)
        {
            return null;
        }

        // The 33-bit clock wraps (about every 26.5 h of stream time): unwrap it. Any other step back (two encodes spliced)
        // can't be cut on time, so such a file has no index and plays as before.
        const long Wrap = 1L << 33;
        var times = new List<double>(keys.Count);
        long add = 0, previous = keys[0].Pts!.Value;
        foreach (var (_, pts) in keys)
        {
            var value = pts!.Value + add;
            if (value < previous - (Wrap / 2))
            {
                add += Wrap;
                value += Wrap;
            }

            if (value < previous)
            {
                return null;
            }

            times.Add((value - keys[0].Pts!.Value) / 90000.0);
            previous = value;
        }

        return new TsKeyframeIndex(size, _patOffset, 2 * PacketSize, keys.Select(k => k.Offset).ToList(), times);
    }

    private void ReadPmt(ReadOnlySpan<byte> p, int payload)
    {
        var s = payload + 1 + p[payload];
        if (s + 12 > PacketSize)
        {
            return;
        }

        var sectionLength = ((p[s + 1] & 0x0f) << 8) | p[s + 2];
        var programInfo = ((p[s + 10] & 0x0f) << 8) | p[s + 11];
        var j = s + 12 + programInfo;
        var end = Math.Min(PacketSize, s + 3 + sectionLength - 4);
        while (j + 5 <= end)
        {
            var type = p[j];
            var pid = ((p[j + 1] & 0x1f) << 8) | p[j + 2];
            var info = ((p[j + 3] & 0x0f) << 8) | p[j + 4];
            if (type is 0x24 or 0x1b or 0x02)
            {
                _videoPid = pid;
                return;
            }

            j += 5 + info;
        }
    }

    // A PES header's PTS (33 bits at 90 kHz); null when the packet doesn't start one with a PTS.
    private static long? Pts(ReadOnlySpan<byte> pes)
    {
        if (pes.Length < 14 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1 || (pes[7] & 0x80) == 0)
        {
            return null;
        }

        return ((long)((pes[9] >> 1) & 7) << 30) | ((long)pes[10] << 22) | ((long)(pes[11] >> 1) << 15) | ((long)pes[12] << 7) | ((long)pes[13] >> 1);
    }
}
