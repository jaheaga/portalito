using System.Globalization;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Marks where an IPTV channel's playlist went over to another source (a backup feed of the same broadcast, see
/// <see cref="PortalitoProxyService.GetXtreamLivePlaylistAsync"/>): the new source's segments carry their own clock, and a
/// player that isn't told keeps the old one and stalls. <c>#EXT-X-DISCONTINUITY</c> goes before the first segment from the
/// new source while it's in the list, and <c>#EXT-X-DISCONTINUITY-SEQUENCE</c> counts the marks that have left it, as HLS
/// asks (added to the panel's own, whose marks stay). Marks are the media sequence numbers of those first segments, in
/// the numbering the list is served with.
/// </summary>
public static class Discontinuities
{
    private const string SequenceTag = "#EXT-X-MEDIA-SEQUENCE:";
    private const string CountTag = "#EXT-X-DISCONTINUITY-SEQUENCE:";
    private const string Mark = "#EXT-X-DISCONTINUITY";

    /// <summary>The media sequence number of a playlist's first segment; null when it has none.</summary>
    public static long? FirstSequence(string playlist)
    {
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(SequenceTag, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(SequenceTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var first))
            {
                return first;
            }
        }

        return null;
    }

    /// <summary><paramref name="playlist"/> with the <paramref name="marks"/> in it; unchanged without marks or a media sequence.</summary>
    public static string Apply(string playlist, IReadOnlyCollection<long> marks)
    {
        if (marks.Count == 0 || FirstSequence(playlist) is not { } first)
        {
            return playlist;
        }

        // The panel's own count, if it sends one, with ours added; its own marks stay where they are.
        var panelCount = 0L;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(CountTag, StringComparison.Ordinal))
            {
                long.TryParse(line.AsSpan(CountTag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out panelCount);
            }
        }

        var count = panelCount + marks.Count(m => m < first);
        var output = new List<string>();
        var index = 0;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith(CountTag, StringComparison.Ordinal))
            {
                continue; // written again below, with ours added
            }

            if (trimmed.StartsWith("#EXTINF:", StringComparison.Ordinal) && marks.Contains(first + index) && (output.Count == 0 || output[^1].Trim() != Mark))
            {
                output.Add(Mark);
            }

            output.Add(line);
            if (trimmed.StartsWith(SequenceTag, StringComparison.Ordinal) && count > 0)
            {
                output.Add(CountTag + count.ToString(CultureInfo.InvariantCulture));
            }

            if (trimmed.Length > 0 && trimmed[0] != '#')
            {
                index++;
            }
        }

        return string.Join('\n', output);
    }
}
