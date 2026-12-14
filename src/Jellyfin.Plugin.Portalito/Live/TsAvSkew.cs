namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>
/// How far apart a live segment's sound and picture are stamped: the first PTS of its audio stream minus the first PTS
/// of its video stream, in seconds, read from the 188-byte packet headers alone (PAT, PMT, then the PES headers).
/// A player that plays a channel's own playlist keeps the picture on the sound's clock, so a channel stamped hours apart
/// (measured 2026-12-14 on an IPTV 1080p channel: audio 10,213 s behind the video, in every segment) shows one frame and
/// then a frozen picture while the sound plays on. The server's encoding stamps the two again, which is why the same
/// channel plays there (<see cref="Following.DirectHlsFilter"/> plays a channel directly only when this is small).
/// </summary>
public static class TsAvSkew
{
    private const int PacketSize = 188;

    // 33-bit PTS at 90 kHz.
    private const long Wrap = 1L << 33;

    /// <summary>
    /// Audio minus video, in seconds, the 33-bit clock's wrap taken into account (the nearest of the two readings); null
    /// when the segment has no PMT, no audio or video stream, or no PTS for one of them.
    /// </summary>
    public static double? Measure(ReadOnlySpan<byte> segment)
    {
        int pmtPid = -1, videoPid = -1, audioPid = -1;
        long? video = null, audio = null;
        for (var at = 0; at + PacketSize <= segment.Length && (video is null || audio is null); at += PacketSize)
        {
            var p = segment.Slice(at, PacketSize);
            if (p[0] != 0x47)
            {
                continue;
            }

            var pid = ((p[1] & 0x1f) << 8) | p[2];
            var start = (p[1] & 0x40) != 0;
            var adaptation = (p[3] >> 4) & 3;
            if ((adaptation & 1) == 0)
            {
                continue; // no payload
            }

            var payload = (adaptation & 2) != 0 ? 5 + p[4] : 4;
            if (!start || payload >= PacketSize)
            {
                continue;
            }

            if (pid == 0 && pmtPid < 0)
            {
                pmtPid = PmtPid(p, payload);
            }
            else if (pid == pmtPid && pmtPid >= 0 && videoPid < 0)
            {
                (videoPid, audioPid) = Streams(p, payload);
            }
            else if (pid == videoPid && video is null)
            {
                video = Pts(p[payload..]);
            }
            else if (pid == audioPid && audio is null)
            {
                audio = Pts(p[payload..]);
            }
        }

        if (video is not { } v || audio is not { } a)
        {
            return null;
        }

        var difference = (a - v) % Wrap;
        if (difference > Wrap / 2)
        {
            difference -= Wrap;
        }
        else if (difference < -Wrap / 2)
        {
            difference += Wrap;
        }

        return difference / 90000.0;
    }

    private static int PmtPid(ReadOnlySpan<byte> p, int payload)
    {
        var s = payload + 1 + p[payload];
        if (s + 3 > PacketSize)
        {
            return -1;
        }

        var sectionEnd = Math.Min(PacketSize, s + 3 + (((p[s + 1] & 0x0f) << 8) | p[s + 2]) - 4);
        for (var e = s + 8; e + 4 <= sectionEnd; e += 4)
        {
            if (((p[e] << 8) | p[e + 1]) != 0)
            {
                return ((p[e + 2] & 0x1f) << 8) | p[e + 3];
            }
        }

        return -1;
    }

    // The first video stream (H.264, HEVC, MPEG-2) and the first audio stream (AAC, AAC LATM, MPEG audio, AC-3, E-AC-3).
    private static (int Video, int Audio) Streams(ReadOnlySpan<byte> p, int payload)
    {
        var s = payload + 1 + p[payload];
        if (s + 12 > PacketSize)
        {
            return (-1, -1);
        }

        var sectionLength = ((p[s + 1] & 0x0f) << 8) | p[s + 2];
        var programInfo = ((p[s + 10] & 0x0f) << 8) | p[s + 11];
        var j = s + 12 + programInfo;
        var end = Math.Min(PacketSize, s + 3 + sectionLength - 4);
        int video = -1, audio = -1;
        while (j + 5 <= end)
        {
            var type = p[j];
            var pid = ((p[j + 1] & 0x1f) << 8) | p[j + 2];
            var info = ((p[j + 3] & 0x0f) << 8) | p[j + 4];
            if (video < 0 && type is 0x24 or 0x1b or 0x02)
            {
                video = pid;
            }
            else if (audio < 0 && type is 0x0f or 0x11 or 0x03 or 0x04 or 0x81 or 0x87)
            {
                audio = pid;
            }

            j += 5 + info;
        }

        return (video, audio);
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
