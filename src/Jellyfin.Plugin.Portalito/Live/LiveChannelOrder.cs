using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>
/// The order of an "En vivo" library: one copy of each channel first, the most watched ones leading, and the other copies
/// at the end. The portal lists a channel several times ("RCN HD", "RCN HD+", "RCN FHD", "RCN COL HD") and in no useful
/// order, so the row used to open on four RCNs and six Win Sports.
/// </summary>
public static class LiveChannelOrder
{
    /// <summary>
    /// Channels by audience, most watched first: Colombian broadcast TV as the ratings rank it (Caracol, RCN, Canal 1),
    /// then the most watched sports, news, kids and entertainment channels of the region. Each entry is a <see cref="Brand"/>;
    /// a channel matches the longest entry its brand is or starts with (<see cref="Rank"/>).
    /// </summary>
    internal static readonly IReadOnlyList<string> Popular = new[]
    {
        "caracol", "rcn", "canal 1", "win sports", "win sports+", "espn", "dazn", "fox sports", "tnt sports", "claro sports",
        "tudn", "ntn 24", "cnn", "discovery kids", "disney channel", "nickelodeon", "cartoon network", "tnt", "warner",
        "fox", "star channel", "telemundo", "univision", "azteca", "las estrellas", "caracol internacional", "rcn novelas",
        "senal", "city tv", "capital", "teleantioquia", "telepacifico", "telecaribe", "telemedellin", "cable noticias",
        "tnt series", "sony", "axn", "a&e", "history", "discovery", "national geographic", "lifetime", "disney xd",
        "nfl network", "nba", "golf", "dazn f1",
    };

    // Words that tell a copy's quality or country, not which channel it is.
    private static readonly HashSet<string> CopyWords = new(StringComparer.Ordinal)
    {
        "fhd", "hd", "uhd", "sd", "4k", "hd+", "fhd+", "720p", "1080p", "2160p", "col", "colombia",
    };

    /// <summary>
    /// The channels in the row's order: the best copy of each listed <see cref="Popular"/> channel by audience, then the
    /// best copy of every other channel in the portal's order, then the remaining copies (and the numbered feeds of a
    /// channel listed on its own, like "Win Sports 1-4" next to "Win Sports") in the portal's order.
    /// </summary>
    /// <param name="channels">The channels, in the order they were listed.</param>
    /// <param name="numberedFeedsAreCopies">False when a number names another channel ("ESPN 2" next to "ESPN"), as in an IPTV category of one brand.</param>
    public static IReadOnlyList<LiveChannelEntry> Arrange(IReadOnlyList<LiveChannelEntry> channels, bool numberedFeedsAreCopies = true)
    {
        var brands = channels.Select(c => Brand(c.Name)).ToList();
        var present = brands.Select(Compact).ToHashSet(StringComparer.Ordinal);
        var rest = new List<int>();
        var best = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < channels.Count; i++)
        {
            // A numbered feed of a channel the portal also lists plainly is one more copy of it.
            var key = numberedFeedsAreCopies && Family(brands[i]) is { } family && present.Contains(Compact(family)) ? null : Compact(brands[i]);
            if (key is null)
            {
                rest.Add(i);
            }
            else if (!best.TryGetValue(key, out var held))
            {
                best[key] = i;
            }
            else if (Quality(channels[i].Name) > Quality(channels[held].Name))
            {
                best[key] = i;
                rest.Add(held);
            }
            else
            {
                rest.Add(i);
            }
        }

        return best.Values
            .OrderBy(i => Rank(brands[i]))
            .ThenBy(i => i)
            .Concat(rest.OrderBy(i => i))
            .Select(i => channels[i])
            .ToList();
    }

    /// <summary>
    /// Which channel a name is, without its quality or country: lower case, no accents, "PLUS" as "+", and the words of
    /// <see cref="CopyWords"/> dropped ("WIN SPORTS PLUS+ HD" -> "win sports+", "RCN HD+" -> "rcn", "CARACOL COL FHD" ->
    /// "caracol").
    /// </summary>
    public static string Brand(string name)
    {
        var plain = new StringBuilder();
        foreach (var ch in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                plain.Append(char.ToLowerInvariant(ch));
            }
        }

        var words = plain.ToString()
            .Replace("plus+", "+", StringComparison.Ordinal)
            .Replace("plus", "+", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !CopyWords.Contains(w))
            .ToList();

        // A lone "+" belongs to the word before it ("win sports +" -> "win sports+").
        var joined = new List<string>();
        foreach (var word in words)
        {
            if (word == "+" && joined.Count > 0)
            {
                joined[^1] += "+";
            }
            else
            {
                joined.Add(word);
            }
        }

        return string.Join(' ', joined);
    }

    /// <summary>A brand ending in a feed number without it ("win sports 2" -> "win sports"); null when it has none.</summary>
    internal static string? Family(string brand)
    {
        var space = brand.LastIndexOf(' ');
        return space > 0 && brand[(space + 1)..].All(char.IsAsciiDigit) ? brand[..space] : null;
    }

    /// <summary>
    /// Where a brand stands in <see cref="Popular"/>: the longest entry it is or starts with as whole words ("fox sports 1
    /// usa" -> "fox sports", "caracol internacional" -> itself, not "caracol"); channels not listed come after all listed
    /// ones.
    /// </summary>
    internal static int Rank(string brand)
    {
        var rank = int.MaxValue;
        var length = 0;
        for (var i = 0; i < Popular.Count; i++)
        {
            var entry = Popular[i];
            if (entry.Length > length && (brand == entry || brand.StartsWith(entry + " ", StringComparison.Ordinal)))
            {
                rank = i;
                length = entry.Length;
            }
        }

        return rank;
    }

    // The same channel spelled with or without spaces ("Tele Medellin", "TELEMEDELLIN HD") is one channel.
    private static string Compact(string brand) => brand.Replace(" ", string.Empty, StringComparison.Ordinal);

    // The copy to show: FHD over HD+ over HD over anything else.
    private static int Quality(string name)
    {
        var words = name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Contains("fhd") || words.Contains("fhd+") || words.Contains("4k") || words.Contains("uhd") ? 3
            : words.Contains("hd+") ? 2
            : words.Contains("hd") ? 1
            : 0;
    }
}
