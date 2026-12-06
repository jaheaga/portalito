using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Daily rotation of a category library's home row (<c>RotateRows</c>; owner decision 2026-12-06): a row ordered by
/// release date showed the same titles in the same order every day. Each day its <see cref="Lead"/> newest titles stay
/// first and <see cref="Picks"/> others, drawn from the whole library, come right after; the rest follow by release as
/// before. The draw depends only on the library and the day, so everyone sees the same row all day long, and a new one
/// the next.
/// </summary>
/// <remarks>
/// A row's order is its titles' <c>dateadded</c>, so the chosen titles are re-dated on disk
/// (<see cref="RecentPlanner.RankAdded"/>), their own date kept in <see cref="NaturalMark"/> and put back the day they
/// leave the front. A title's own date is always a whole day (a release or air date), a re-dated one never is.
/// </remarks>
public static class Rotation
{
    /// <summary>How many of the newest titles stay first.</summary>
    public const int Lead = 4;

    /// <summary>How many other titles the day brings to the front.</summary>
    public const int Picks = 12;

    /// <summary>The file in a title's folder holding its own date while it's at the front.</summary>
    public const string NaturalMark = ".portalito-natural";

    /// <summary>
    /// The day's front of a row, in order: its <see cref="Lead"/> newest titles, then <see cref="Picks"/> others drawn by
    /// <paramref name="library"/> and <paramref name="day"/>.
    /// </summary>
    public static IReadOnlyList<string> Front(IReadOnlyList<(string Id, DateTime Released)> titles, string library, DateTime day)
    {
        var newest = titles.OrderByDescending(t => t.Released).ThenBy(t => t.Id, StringComparer.Ordinal).Take(Lead).Select(t => t.Id).ToList();
        var drawn = titles.Where(t => !newest.Contains(t.Id))
            .OrderBy(t => Draw(library, day, t.Id))
            .Take(Picks)
            .Select(t => t.Id);
        return newest.Concat(drawn).ToList();
    }

    /// <summary>
    /// Puts the day's front (<see cref="Front"/>) of the library at <paramref name="root"/> first, and the titles that left
    /// it back on their own date. <paramref name="folders"/> maps each title id to its folder. Returns whether a file changed.
    /// </summary>
    public static bool Apply(string root, IReadOnlyDictionary<string, string> folders, string library, DateTime today)
    {
        var titles = new List<(string Id, string Dir, bool Show, DateTime Released)>();
        foreach (var (id, folder) in folders)
        {
            var dir = Path.Combine(root, folder);
            var show = File.Exists(Path.Combine(dir, "tvshow.nfo"));
            var nfo = Path.Combine(dir, show ? "tvshow.nfo" : RecentFiles.MovieStem + ".nfo");
            if (Added(nfo) is not { } current)
            {
                continue;
            }

            // Rewritten from scratch since it was re-dated (its date is a whole day again), or still at the front.
            var released = current.TimeOfDay == TimeSpan.Zero ? current : Natural(dir) ?? current;
            titles.Add((id, dir, show, released));
        }

        var front = Front(titles.Select(t => (t.Id, t.Released)).ToList(), library, today);
        var changed = false;
        foreach (var title in titles)
        {
            var place = IndexOf(front, title.Id);
            var mark = Path.Combine(title.Dir, NaturalMark);
            if (place >= 0)
            {
                var text = title.Released.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!File.Exists(mark) || File.ReadAllText(mark) != text)
                {
                    File.WriteAllText(mark, text);
                }

                changed |= Redate(title.Dir, title.Show, RecentPlanner.RankAdded(today, place));
            }
            else if (File.Exists(mark))
            {
                changed |= Redate(title.Dir, title.Show, title.Released);
                File.Delete(mark);
            }
        }

        return changed;
    }

    private static bool Redate(string dir, bool show, DateTime added)
        => show ? RecentFiles.Redate(dir, added) : RecentFiles.RedateMovie(dir, added);

    private static int IndexOf(IReadOnlyList<string> list, string id)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == id)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>A stable pseudo-random number for a title on a day in a library.</summary>
    private static ulong Draw(string library, DateTime day, string id)
        => BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(library + "|" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|" + id)), 0);

    /// <summary>A title's own date while it's re-dated by the rotation (<see cref="NaturalMark"/>), if it has one.</summary>
    public static DateTime? Natural(string dir)
        => File.Exists(Path.Combine(dir, NaturalMark))
           && DateTime.TryParseExact(File.ReadAllText(Path.Combine(dir, NaturalMark)).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;

    private static DateTime? Added(string nfo)
    {
        if (!File.Exists(nfo))
        {
            return null;
        }

        try
        {
            return XDocument.Load(nfo).Root?.Element("dateadded")?.Value is { } text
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
