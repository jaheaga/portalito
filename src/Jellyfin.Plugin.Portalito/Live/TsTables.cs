namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>The MPEG-TS program tables read from single 188-byte packets: the PAT's PMT, and the PMT's first video and audio streams.</summary>
internal static class TsTables
{
    private const int PacketSize = 188;

    /// <summary>The PMT's PID from a PAT packet whose payload starts at <paramref name="payload"/>; -1 when it names none.</summary>
    internal static int PmtPid(ReadOnlySpan<byte> p, int payload)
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
    internal static (int Video, int Audio) Streams(ReadOnlySpan<byte> p, int payload)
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
}
