using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Daily rotation of a library's home row (<c>RotateRows</c>; owner decision 2026-12-06, made gentler 2026-12-08): a row
/// ordered by release date showed the same titles in the same order every day, and one drawn afresh each day kept
/// nothing from the day before. A category row's front (<see cref="Front"/>) is up to <see cref="Lead"/> titles
/// released in the last <see cref="LeadDays"/> days, then titles drawn from the whole library -- each kept about
/// <see cref="Stay"/> days, staggered, so about a third of the front changes each day -- in a new order each day.
/// The rest follow by release as before. A ranked row (the Novedades ones) keeps its titles and only moves each a few
/// places a day (<see cref="Jitter"/>). Draws depend only on the library, the day and the title, so everyone sees the
/// same row all day long.
/// </summary>
/// <remarks>
/// A row's order is its titles' <c>dateadded</c>, so the chosen titles are re-dated on disk
/// (<see cref="RecentPlanner.RankAdded"/>), their own date kept in <see cref="NaturalMark"/> and put back the day they
/// leave the front. A title's own date is always a whole day (a release or air date), a re-dated one never is.
/// </remarks>
public static class Rotation
{
    /// <summary>How many just-released titles may lead the front.</summary>
    public const int Lead = 2;

    /// <summary>A title released this many days ago or fewer counts as just released (<see cref="Lead"/>).</summary>
    public const int LeadDays = 30;

    /// <summary>How many titles the front holds: about what a home row shows.</summary>
    public const int Size = 16;

    /// <summary>About how many days a drawn title stays at the front; each title's turn starts on its own day.</summary>
    public const int Stay = 3;

    /// <summary>How many places a ranked row's title may move a day (<see cref="Jitter"/>).</summary>
    public const double Spread = 6;

    /// <summary>The file in a title's folder holding its own date while it's at the front.</summary>
    public const string NaturalMark = ".portalito-natural";

    /// <summary>
    /// The day's front of a row, in order: up to <see cref="Lead"/> titles released within <see cref="LeadDays"/> days,
    /// newest first, then others drawn for <paramref name="library"/> (each title's draw renewed every <see cref="Stay"/>
    /// days, on its own phase), shuffled for <paramref name="day"/>; <see cref="Size"/> in all.
    /// </summary>
    public static IReadOnlyList<string> Front(IReadOnlyList<(string Id, DateTime Released)> titles, string library, DateTime day)
    {
        var newest = titles
            .Where(t => (day.Date - t.Released.Date).TotalDays is >= 0 and <= LeadDays)
            .OrderByDescending(t => t.Released)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .Take(Lead)
            .Select(t => t.Id)
            .ToList();
        var drawn = titles.Where(t => !newest.Contains(t.Id))
            .OrderBy(t => Turn(library, day, t.Id))
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .Take(Size - newest.Count)
            .OrderBy(t => Draw(library, DayText(day), t.Id))
            .Select(t => t.Id);
        return newest.Concat(drawn).ToList();
    }

    /// <summary>
    /// A ranked row's places for the day: each title's rank plus up to <see cref="Spread"/> drawn for
    /// <paramref name="library"/> and <paramref name="day"/>, sorted -- the best stay near the top, in a slightly different
    /// order each day. Returns each id's place (0 first).
    /// </summary>
    public static IReadOnlyDictionary<string, int> Jitter(IReadOnlyList<string> ranked, string library, DateTime day)
        => ranked
            .Select((id, rank) => (Id: id, Key: rank + (Spread * Unit(Draw(library, "jitter|" + DayText(day), id))), Rank: rank))
            .OrderBy(x => x.Key)
            .ThenBy(x => x.Rank)
            .Select((x, place) => (x.Id, place))
            .GroupBy(x => x.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().place, StringComparer.Ordinal);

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

    /// <summary>
    /// A title's draw for its current turn at the front: renewed every <see cref="Stay"/> days, each title on its own
    /// phase, so on any day about a third of the titles get a new draw and the rest keep theirs.
    /// </summary>
    private static ulong Turn(string library, DateTime day, string id)
    {
        var phase = (int)(Draw(library, "phase", id) % Stay);
        var turn = (DateOnly.FromDateTime(day).DayNumber + phase) / Stay;
        return Draw(library, "turn" + turn.ToString(CultureInfo.InvariantCulture), id);
    }

    private static string DayText(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A draw as a number from 0 (inclusive) to 1 (exclusive).</summary>
    private static double Unit(ulong draw) => (draw >> 11) * (1.0 / (1UL << 53));

    /// <summary>A stable pseudo-random number for a title in a library, for a tag (a day, a turn).</summary>
    private static ulong Draw(string library, string tag, string id)
        => BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(library + "|" + tag + "|" + id)), 0);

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
