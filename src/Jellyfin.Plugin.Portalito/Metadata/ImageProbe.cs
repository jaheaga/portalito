namespace Jellyfin.Plugin.Portalito.Metadata;

/// <summary>An image's pixel width from the start of its bytes (JPEG, PNG or WebP), without decoding it.</summary>
public static class ImageProbe
{
    /// <summary>The width the header declares; null when the bytes aren't a JPEG/PNG/WebP header it can read.</summary>
    public static int? Width(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 24 && b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G')
        {
            return (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
        }

        if (b.Length >= 30 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[8] == (byte)'W' && b[12] == (byte)'V' && b[13] == (byte)'P' && b[14] == (byte)'8')
        {
            return b[15] switch
            {
                (byte)' ' => (b[26] | (b[27] << 8)) & 0x3FFF,
                (byte)'L' => 1 + (b[21] | ((b[22] & 0x3F) << 8)),
                (byte)'X' => 1 + (b[24] | (b[25] << 8) | (b[26] << 16)),
                _ => null,
            };
        }

        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8)
        {
            return null;
        }

        var i = 2;
        while (i + 9 < b.Length)
        {
            if (b[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = b[i + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                return (b[i + 7] << 8) | b[i + 8];
            }

            if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }

            i += 2 + ((b[i + 2] << 8) | b[i + 3]);
        }

        return null;
    }
}
