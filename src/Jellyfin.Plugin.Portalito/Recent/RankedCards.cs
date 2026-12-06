using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// The numbers on "Top 10 de hoy"'s cards: each title's landscape image (what wide home rows show) redrawn with its place
/// (<see cref="Collage.CollageRenderer.RenderRanked"/>). The title's own image is kept beside it
/// (<see cref="SourceMark"/>) to redraw it when the place changes, and put back when the title leaves the ten.
/// </summary>
public static class RankedCards
{
    /// <summary>The title's own landscape image, kept while its card carries a number.</summary>
    public const string SourceMark = ".portalito-landscape-source";

    /// <summary>The place drawn on the card and the hash of the card written, so a fresh download is noticed.</summary>
    public const string RankMark = ".portalito-rank";

    /// <summary>The card's design: a card drawn with an older one is drawn again.</summary>
    private const string Design = "2";

    /// <summary>
    /// Numbers the cards of the library at <paramref name="root"/> by place (its titles' <c>dateadded</c>, newest first,
    /// the first <paramref name="count"/> of today's ranked ones) and restores the others. Returns whether a file changed.
    /// </summary>
    public static bool Apply(string root, IReadOnlyDictionary<string, string> folders, DateTime today, int count)
    {
        var dated = folders.Values
            .Select(folder => (Dir: Path.Combine(root, folder), Added: Added(Path.Combine(root, folder))))
            .Where(t => t.Added is not null)
            .OrderByDescending(t => t.Added)
            .ToList();
        var lowest = RecentPlanner.RankAdded(today, count - 1);
        var changed = false;
        for (var i = 0; i < dated.Count; i++)
        {
            var ranked = i < count && dated[i].Added >= lowest;
            changed |= ranked ? Number(dated[i].Dir, i + 1) : Restore(dated[i].Dir);
        }

        return changed;
    }

    private static bool Number(string dir, int rank)
    {
        if (Landscape(dir) is not { } landscape)
        {
            return false;
        }

        var source = Path.Combine(dir, SourceMark);
        var mark = Path.Combine(dir, RankMark);
        var current = File.ReadAllBytes(landscape);
        var written = File.Exists(mark) ? File.ReadAllText(mark).Split('|') : Array.Empty<string>();

        // Not the card written last time: the title's art was fetched again, and that is its own image now.
        if (!File.Exists(source) || written.Length != 2 || written[1] != Hash(current))
        {
            File.WriteAllBytes(source, current);
        }
        else if (written[0] == Design + ":" + rank.ToString(CultureInfo.InvariantCulture))
        {
            return false;
        }

        if (Collage.CollageRenderer.RenderRanked(File.ReadAllBytes(source), rank) is not { } card)
        {
            return false;
        }

        var target = Path.Combine(dir, "landscape.jpg");
        if (!string.Equals(landscape, target, StringComparison.Ordinal))
        {
            File.Delete(landscape);
        }

        File.WriteAllBytes(target, card);
        File.WriteAllText(mark, Design + ":" + rank.ToString(CultureInfo.InvariantCulture) + "|" + Hash(card));
        return true;
    }

    private static bool Restore(string dir)
    {
        var source = Path.Combine(dir, SourceMark);
        if (!File.Exists(source))
        {
            return false;
        }

        if (Landscape(dir) is { } numbered)
        {
            File.Delete(numbered);
        }

        var extension = Proxy.ImageTypes.Sniff(File.ReadAllBytes(source)) switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => ".jpg",
        };
        File.Move(source, Path.Combine(dir, "landscape" + extension));
        File.Delete(Path.Combine(dir, RankMark));
        return true;
    }

    private static string? Landscape(string dir)
        => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "landscape.*").FirstOrDefault() : null;

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static DateTime? Added(string dir)
    {
        var nfo = File.Exists(Path.Combine(dir, "tvshow.nfo")) ? Path.Combine(dir, "tvshow.nfo") : Path.Combine(dir, RecentFiles.MovieStem + ".nfo");
        try
        {
            return File.Exists(nfo) && XDocument.Load(nfo).Root?.Element("dateadded")?.Value is { } text
                   && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var added)
                ? added
                : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
