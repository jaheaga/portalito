using System.Text.Json;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// A person's home row order (<c>PersonalRowOrder</c>; owner decision 2026-12-13): every row below the fixed ones ("Para
/// ti", "Top 10", personal and seasonal rows, the server's own libraries) -- Novedades, platforms, genres, series and
/// custom rows -- ordered by a score per row. The score adds two signals, each scaled to the person's best row:
/// <list type="bullet">
/// <item><b>genres</b>: the row's main genres (and country) against what they watched (<see cref="RecentLibraries.Affinity"/>);</item>
/// <item><b>use</b>: how many of the row's titles are among what they watched lately, recent ones counting more (<see cref="Usage"/>).</item>
/// </list>
/// The Novedades rows get a head start (<see cref="NewBonus"/>). So rows don't jump about, each day's score is mostly
/// yesterday's (<see cref="Smooth"/>, kept on disk) and a row only passes another by a clear margin (<see cref="Steady"/>).
/// </summary>
public static class RowOrder
{
    /// <summary>A watched title this many plays back counts half as much as the latest one towards <see cref="Usage"/>.</summary>
    public const double UsageHalfLife = 40;

    /// <summary>What the Novedades rows get on top of their score (out of 1 for the best row), so they don't sink at once.</summary>
    public const double NewBonus = 0.15;

    /// <summary>How much of yesterday's score a row keeps (<see cref="Smooth"/>).</summary>
    public const double Keep = 0.7;

    /// <summary>A row passes the one above it only with a score this much higher (<see cref="Steady"/>).</summary>
    public const double Margin = 1.10;

    /// <summary>Below this a score counts as nothing (<see cref="Steady"/>): two rows with no signal never swap.</summary>
    public const double Floor = 0.01;

    /// <summary>
    /// How much a person used a row: for each title they watched lately (<paramref name="watchedNewestFirst"/>, newest first)
    /// that the row holds (<paramref name="rowTitles"/>), a weight halved every <see cref="UsageHalfLife"/> titles back.
    /// </summary>
    public static double Usage(IReadOnlyCollection<string> rowTitles, IReadOnlyList<string> watchedNewestFirst)
    {
        var sum = 0.0;
        for (var i = 0; i < watchedNewestFirst.Count; i++)
        {
            if (rowTitles.Contains(watchedNewestFirst[i]))
            {
                sum += Math.Pow(0.5, i / UsageHalfLife);
            }
        }

        return sum;
    }

    /// <summary>A title's key in <see cref="Usage"/>: its TMDB id and kind, <c>m:603</c> or <c>s:1399</c>.</summary>
    public static string TitleKey(int tmdbId, bool isSeries) => (isSeries ? "s:" : "m:") + tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Each row's score: its genre and use signals (<paramref name="raw"/>) each divided by the best row's, half and half,
    /// plus <see cref="NewBonus"/> for a Novedades row (<paramref name="newRows"/>). Null when the person has neither
    /// signal for any row (nothing watched yet): their rows keep the set order.
    /// </summary>
    public static IReadOnlyDictionary<Guid, double>? Scores(IReadOnlyDictionary<Guid, (double Genres, double Use)> raw, IReadOnlyCollection<Guid> newRows)
    {
        var bestGenres = raw.Values.Select(v => v.Genres).DefaultIfEmpty(0).Max();
        var bestUse = raw.Values.Select(v => v.Use).DefaultIfEmpty(0).Max();
        if (bestGenres <= 0 && bestUse <= 0)
        {
            return null;
        }

        return raw.ToDictionary(
            r => r.Key,
            r => (0.5 * (bestGenres > 0 ? r.Value.Genres / bestGenres : 0))
                 + (0.5 * (bestUse > 0 ? r.Value.Use / bestUse : 0))
                 + (newRows.Contains(r.Key) ? NewBonus : 0));
    }

    /// <summary>
    /// Today's scores blended with yesterday's (<paramref name="previous"/>): <see cref="Keep"/> of the old one, the rest
    /// new; a row new since yesterday takes its score as it is.
    /// </summary>
    public static IReadOnlyDictionary<Guid, double> Smooth(IReadOnlyDictionary<Guid, double>? previous, IReadOnlyDictionary<Guid, double> now)
        => now.ToDictionary(
            n => n.Key,
            n => previous is not null && previous.TryGetValue(n.Key, out var old) ? (Keep * old) + ((1 - Keep) * n.Value) : n.Value);

    /// <summary>
    /// <paramref name="start"/> (the rows in yesterday's order) reordered by <paramref name="scores"/>, best first, where a
    /// row only moves above a row it clearly beats -- by <see cref="Margin"/> (and <see cref="Floor"/>) -- and never above
    /// one clearly better than itself: rows whose scores are close keep their places, so the order changes only when
    /// tastes do. A row may pass a close one on its way up to one it clearly beats (0.92 passes 0.85 to get above 0.80).
    /// </summary>
    public static IReadOnlyList<Guid> Steady(IReadOnlyList<Guid> start, IReadOnlyDictionary<Guid, double> scores)
    {
        var order = start.ToList();
        double Of(Guid id) => scores.TryGetValue(id, out var s) ? s : 0;
        bool Beats(Guid a, Guid b) => Of(a) > (Of(b) * Margin) + Floor;

        // Each row in turn moves up to the highest row it clearly beats with nothing clearly better in between; passes
        // repeat until nothing moves (bounded, in case close scores would keep trading places).
        for (var pass = 0; pass <= order.Count; pass++)
        {
            var moved = false;
            for (var j = 1; j < order.Count; j++)
            {
                var row = order[j];
                var to = -1;
                for (var k = j - 1; k >= 0 && !Beats(order[k], row); k--)
                {
                    if (Beats(row, order[k]))
                    {
                        to = k;
                    }
                }

                if (to >= 0)
                {
                    order.RemoveAt(j);
                    order.Insert(to, row);
                    moved = true;
                }
            }

            if (!moved)
            {
                break;
            }
        }

        return order;
    }

    /// <summary>Where a person's row scores are kept between runs: <c>portalito/orden-filas/&lt;user id&gt;.json</c>.</summary>
    public static string SavedPath(string dataPath, Guid user)
        => Path.Combine(dataPath, "portalito", "orden-filas", user.ToString("N", System.Globalization.CultureInfo.InvariantCulture) + ".json");

    /// <summary>
    /// What is kept between runs: the day of the last run, the scores before that day (<see cref="Previous"/>) and the
    /// day's (<see cref="Scores"/>). Several runs on one day all blend with the same earlier scores, so the order moves
    /// at most one day's worth a day.
    /// </summary>
    public sealed record Saved(DateTime Day, Dictionary<Guid, double>? Previous, Dictionary<Guid, double> Scores);

    /// <summary>The scores today's should be blended with (<see cref="Smooth"/>): the day's earlier base on the same day, else the last ones.</summary>
    public static IReadOnlyDictionary<Guid, double>? Base(Saved? saved, DateTime today)
        => saved is null ? null : saved.Day.Date == today.Date ? saved.Previous : saved.Scores;

    /// <summary>The scores as JSON.</summary>
    public static string Write(Saved saved) => JsonSerializer.Serialize(saved);

    /// <summary>Scores read back from <see cref="Write(Saved)"/>; null when the text isn't that.</summary>
    public static Saved? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Saved>(json) is { Scores: not null } saved ? saved : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
