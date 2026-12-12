using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Portalito.Metadata;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// One title a user watched (or marked favorite), as a "Para ti" library starts from it: its TMDB id when known (else
/// <see cref="Title"/>/<see cref="Year"/> find it), whether it's a series, when it was last played, and whether it was a
/// favorite or finished. Seeds come from the user's Jellyfin history and from imported history (<see cref="ForYou.ParseImported"/>).
/// <see cref="EpisodesPlayed"/> is how many distinct episodes of a series were played here (null when unknown: imported
/// history, or a movie); <see cref="Abandoned"/> marks a title started and dropped (<see cref="ForYou.IsAbandonedMovie"/>,
/// <see cref="ForYou.IsAbandonedSeries"/>), whose recommendations count against.
/// </summary>
public sealed record ForYouSeed(
    int? TmdbId,
    bool IsSeries,
    string Title,
    int? Year,
    DateTime? LastPlayed,
    bool Favorite,
    bool Finished,
    string? OriginalTitle = null,
    string? ImdbId = null,
    int? EpisodesPlayed = null,
    bool Abandoned = false);

/// <summary>
/// How a "Para ti" title has been shown: on how many days the user was active while it sat unplayed in the row's visible
/// places (<see cref="Days"/>), when that was last counted, and when it was last in those places.
/// </summary>
public sealed record ForYouShown(int Days, DateTime Counted, DateTime Last);

/// <summary>Which scoring <see cref="ForYou"/> uses: the current one, or the one before engagement weighting (kept for the offline check).</summary>
public enum ForYouModel
{
    /// <summary>Engagement-weighted seeds (abandoned ones count against), at most <see cref="ForYou.PerSeed"/> titles per seed up front, shown titles fading.</summary>
    Current,

    /// <summary>Recency, favorite and finished only; no cap per seed, no fading.</summary>
    Legacy,
}

/// <summary>A title a "Para ti" library holds, since when, and whether it came from the recommendations (not the trending fill).</summary>
public sealed record ForYouHeld(TmdbEntry Entry, DateTime Since, bool Recommended = true);

/// <summary>
/// What a user's "Para ti" library recommends, from what they watched: TMDB's recommendations for their recent and
/// favorite titles, merged and ranked, the movie/series mix following theirs. Pure: no TMDB, portal or Jellyfin calls.
/// </summary>
public static class ForYou
{
    /// <summary>How many titles a "Para ti" library holds: the home row shows 16, the rest cover titles that fail to write.</summary>
    public const int Cap = 24;

    /// <summary>Recommendations need at least this many seeds; with fewer the library is trending titles only.</summary>
    public const int MinSeeds = 3;

    /// <summary>
    /// How many of the user's titles the recommendations are drawn from (each costs one TMDB call, cached for days). Enough
    /// for a whole imported history (a year of Netflix: about 85 titles), so older tastes still count, if less.
    /// </summary>
    public const int MaxSeeds = 100;

    /// <summary>How long a play keeps half its weight: a title from a season ago still counts half, from a year ago a little.</summary>
    public static readonly TimeSpan HalfLife = TimeSpan.FromDays(90);

    /// <summary>Each kind (movies, series) gets at least this share of the list when there are candidates of it.</summary>
    public const double MinShare = 0.25;

    /// <summary>A title started and left this long ago, without finishing, counts as dropped.</summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(14);

    /// <summary>A movie stopped before this share of its length, and left, counts as dropped.</summary>
    public const double AbandonedProgress = 0.2;

    /// <summary>A series with at most this many episodes played, more waiting, and left, counts as dropped.</summary>
    public const int AbandonedEpisodes = 2;

    /// <summary>A dropped title's engagement: its recommendations count against, half as much as a watched one's count for.</summary>
    public const double AbandonedEngagement = -0.5;

    /// <summary>A series counts fully once this many of its episodes were played; fewer, proportionally less (from half).</summary>
    public const int EpisodesForFull = 6;

    /// <summary>
    /// How many titles one seed may bring before every other seed has brought as many: the row's first places cover more
    /// of what the user watches instead of piling up after the last show they binged.
    /// </summary>
    public const int PerSeed = 3;

    /// <summary>How many of a "Para ti" library's titles the home row shows: the ones counted as seen (<see cref="ForYouShown"/>).</summary>
    public const int Visible = 16;

    /// <summary>A shown title's score is multiplied by this for every active day it sat unplayed in the visible places.</summary>
    public const double ShownDecay = 0.9;

    /// <summary>
    /// A title last in the visible places longer ago than this wasn't there in between: runs are nightly, plus refreshes;
    /// a missed night still counts as there.
    /// </summary>
    public static readonly TimeSpan ShownGap = TimeSpan.FromHours(50);

    /// <summary>A title out of the visible places this long has its shown days forgotten: it may come back fresh.</summary>
    public static readonly TimeSpan ShownForgetAfter = TimeSpan.FromDays(30);

    /// <summary>How many of a user's latest titles the offline check (<see cref="HoldOut"/>) hides and tries to recommend back.</summary>
    public const int HeldOut = 5;

    /// <summary>The key a title is told apart by: <c>movie:603</c>, <c>tv:1396</c>.</summary>
    public static string Key(bool isSeries, string tmdbId) => (isSeries ? "tv:" : "movie:") + tmdbId;

    /// <summary>A seed's key (<see cref="Key"/>); it must have a TMDB id.</summary>
    public static string Key(ForYouSeed seed) => Key(seed.IsSeries, seed.TmdbId!.Value.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// A seed's weight: halved every <see cref="HalfLife"/> since it was last played, more for a favorite, times how much
    /// of it was watched (<see cref="Engagement"/>) -- negative for a dropped title. <see cref="ForYouModel.Legacy"/>:
    /// more for a finished title instead, never negative.
    /// </summary>
    public static double Weight(ForYouSeed seed, DateTime now, ForYouModel model = ForYouModel.Current)
    {
        var age = seed.LastPlayed is { } played ? Math.Max(0, (now - played).TotalDays) : HalfLife.TotalDays * 2;
        var recency = Math.Pow(0.5, age / HalfLife.TotalDays) * (seed.Favorite ? 1.5 : 1.0);
        return recency * (model == ForYouModel.Legacy ? (seed.Finished ? 1.2 : 1.0) : Engagement(seed));
    }

    /// <summary>
    /// How much of a title was watched, as a weight factor: <see cref="AbandonedEngagement"/> for a dropped one (never a
    /// favorite); for a series with a known episode count, from 0.5 (none finished) up to 1.2 at <see cref="EpisodesForFull"/>
    /// episodes; otherwise 1.2 finished, 1.0 not.
    /// </summary>
    public static double Engagement(ForYouSeed seed)
    {
        if (seed.Abandoned && !seed.Favorite)
        {
            return AbandonedEngagement;
        }

        if (seed.IsSeries && seed.EpisodesPlayed is { } episodes)
        {
            return 0.5 + (0.7 * Math.Min(1.0, (double)Math.Max(0, episodes) / EpisodesForFull));
        }

        return seed.Finished ? 1.2 : 1.0;
    }

    /// <summary>
    /// Whether a movie was dropped: started (a play date), not finished, not a favorite, left at least
    /// <see cref="AbandonedAfter"/> ago, and stopped before <see cref="AbandonedProgress"/> of its length -- or with no
    /// resume point at all (Jellyfin keeps none for a play stopped in its first minutes). A resume point on a movie of
    /// unknown length can't tell, so it doesn't count.
    /// </summary>
    public static bool IsAbandonedMovie(bool played, long positionTicks, long? runtimeTicks, DateTime? lastPlayed, bool favorite, DateTime now)
        => !played && !favorite && lastPlayed is { } last && now - last >= AbandonedAfter
           && (positionTicks <= 0 || (runtimeTicks > 0 && (double)positionTicks / runtimeTicks.Value < AbandonedProgress));

    /// <summary>
    /// Whether a series was dropped: at most <see cref="AbandonedEpisodes"/> episodes played while at least two more are
    /// there, not a favorite, left at least <see cref="AbandonedAfter"/> ago. One waiting for new episodes isn't.
    /// </summary>
    public static bool IsAbandonedSeries(int episodesPlayed, int episodesAvailable, DateTime? lastPlayed, bool favorite, DateTime now)
        => !favorite && lastPlayed is { } last && now - last >= AbandonedAfter
           && episodesPlayed <= AbandonedEpisodes && episodesAvailable >= episodesPlayed + 2;

    /// <summary>
    /// The seeds recommendations are drawn from: those with a TMDB id, one per title (its latest play; favorite or
    /// finished if any copy was, the most episodes any copy counted, dropped only if every copy was), strongest first
    /// (dropped ones count by how much they weigh against), at most <see cref="MaxSeeds"/>.
    /// </summary>
    public static IReadOnlyList<ForYouSeed> PickSeeds(IEnumerable<ForYouSeed> seeds, DateTime now, ForYouModel model = ForYouModel.Current)
        => Merge(seeds)
            .OrderByDescending(s => Math.Abs(Weight(s, now, model)))
            .Take(MaxSeeds)
            .ToList();

    /// <summary>The seeds with a TMDB id, one per title, merged as <see cref="PickSeeds"/> does, uncapped.</summary>
    public static IReadOnlyList<ForYouSeed> Merge(IEnumerable<ForYouSeed> seeds)
        => seeds
            .Where(s => s.TmdbId is not null)
            .GroupBy(Key, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(s => s.LastPlayed ?? DateTime.MinValue).First() with
            {
                Favorite = g.Any(s => s.Favorite),
                Finished = g.Any(s => s.Finished),
                EpisodesPlayed = g.Max(s => s.EpisodesPlayed),
                Abandoned = g.All(s => s.Abandoned),
            })
            .ToList();

    /// <summary>Whether there are enough seeds that count for (not dropped ones) to recommend from: <see cref="MinSeeds"/>.</summary>
    public static bool Enough(IEnumerable<ForYouSeed> picked, DateTime now, ForYouModel model = ForYouModel.Current)
        => picked.Count(s => Weight(s, now, model) > 0) >= MinSeeds;

    /// <summary>How much a shown title's score is kept: <see cref="ShownDecay"/> to the power of its active shown days.</summary>
    public static double ShownPenalty(ForYouShown? shown) => shown is null ? 1.0 : Math.Pow(ShownDecay, Math.Max(0, shown.Days));

    /// <summary>
    /// The recommendations of every seed, merged: a title scores each seed's weight divided by its place in that seed's
    /// list (1 for the first), so one recommended by several recent titles rises, and one a dropped title recommends
    /// sinks (left out when its score isn't positive). Titles in <paramref name="exclude"/> (seen, or seeds) and ones not
    /// out yet are dropped. With <see cref="ForYouModel.Current"/>, a title the user kept skipping fades
    /// (<see cref="ShownPenalty"/> from <paramref name="shown"/>), and each seed brings at most <see cref="PerSeed"/>
    /// titles before every other seed has had as many (the seed that gave a title most of its score brings it). The
    /// movie/series mix follows the seeds' (by weight), each kind kept to at least <see cref="MinShare"/>, interleaved so
    /// the row's first cards are already mixed.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> Rank(
        IReadOnlyList<(ForYouSeed Seed, IReadOnlyList<TmdbEntry> Recommended)> lists,
        IReadOnlySet<string> exclude,
        DateTime now,
        IReadOnlyDictionary<string, ForYouShown>? shown = null,
        ForYouModel model = ForYouModel.Current)
    {
        var scores = new Dictionary<string, Scored>(StringComparer.Ordinal);
        foreach (var (seed, recommended) in lists)
        {
            var weight = Weight(seed, now, model);
            var seedKey = seed.TmdbId is null ? seed.Title : Key(seed);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < recommended.Count; i++)
            {
                var entry = recommended[i];
                var key = Key(entry.IsSeries, entry.Id);
                if (exclude.Contains(key) || entry.Year > now.Year || !seen.Add(key))
                {
                    continue;
                }

                var score = weight / (1 + i);
                var known = scores.TryGetValue(key, out var k) ? k : new Scored(entry, 0, null, 0);
                scores[key] = score > known.Top
                    ? known with { Score = known.Score + score, Seed = seedKey, Top = score }
                    : known with { Score = known.Score + score };
            }
        }

        var current = model == ForYouModel.Current;
        var ranked = scores
            .Select(s => s.Value with { Score = s.Value.Score * (current ? ShownPenalty(shown?.GetValueOrDefault(s.Key)) : 1.0) })
            .Where(v => v.Score > 0)
            .OrderByDescending(v => v.Score)
            .ThenBy(v => v.Entry.Id, StringComparer.Ordinal)
            .ToList();
        var ordered = current ? CapPerSeed(ranked) : ranked.Select(v => v.Entry).ToList();

        var positive = lists.Select(l => Math.Max(0, Weight(l.Seed, now, model))).ToList();
        var seriesWeight = lists.Select((l, i) => l.Seed.IsSeries ? positive[i] : 0).Sum();
        var total = positive.Sum();
        var seriesShare = total > 0 ? Math.Clamp(seriesWeight / total, MinShare, 1 - MinShare) : 0.5;
        return Interleave(ordered, seriesShare);
    }

    /// <summary>
    /// The ranked titles reordered in rounds: each seed's best <see cref="PerSeed"/> first (in rank order), then each
    /// one's next <see cref="PerSeed"/>, and so on.
    /// </summary>
    private static List<TmdbEntry> CapPerSeed(IReadOnlyList<Scored> ranked)
    {
        var brought = new Dictionary<string, int>(StringComparer.Ordinal);
        return ranked
            .Select((v, i) =>
            {
                var n = brought.TryGetValue(v.Seed ?? string.Empty, out var c) ? c : 0;
                brought[v.Seed ?? string.Empty] = n + 1;
                return (v.Entry, Round: n / PerSeed, Place: i);
            })
            .OrderBy(x => x.Round)
            .ThenBy(x => x.Place)
            .Select(x => x.Entry)
            .ToList();
    }

    /// <summary>A candidate's running score, and the seed that gave it the most of it (<see cref="Top"/>).</summary>
    private sealed record Scored(TmdbEntry Entry, double Score, string? Seed, double Top);

    // ---- shown titles ----

    /// <summary>
    /// The shown record after a run that put <paramref name="visible"/> (keys, <see cref="Key(bool, string)"/>) in the
    /// row's visible places: a new one starts at 0 days; one still there since the run before (within
    /// <see cref="ShownGap"/>) gains a day when the run is on a later day than the last count and the user was active
    /// since it (<paramref name="lastActivity"/>), so days away don't count; one coming back after a gap keeps its days
    /// and starts counting again; one out of the places longer than <see cref="ShownForgetAfter"/> is forgotten.
    /// </summary>
    public static Dictionary<string, ForYouShown> UpdateShown(IReadOnlyDictionary<string, ForYouShown> known, IEnumerable<string> visible, DateTime? lastActivity, DateTime now)
    {
        var result = new Dictionary<string, ForYouShown>(StringComparer.Ordinal);
        foreach (var (key, record) in known)
        {
            if (now - record.Last <= ShownForgetAfter)
            {
                result[key] = record;
            }
        }

        foreach (var key in visible)
        {
            if (!result.TryGetValue(key, out var record))
            {
                result[key] = new ForYouShown(0, now, now);
            }
            else if (now - record.Last > ShownGap)
            {
                result[key] = record with { Counted = now, Last = now };
            }
            else if (now.Date > record.Counted.Date && lastActivity >= record.Counted)
            {
                result[key] = new ForYouShown(record.Days + 1, now, now);
            }
            else
            {
                result[key] = record with { Last = now };
            }
        }

        return result;
    }

    /// <summary>A user's shown record as stored; an empty one for missing or unreadable text.</summary>
    public static Dictionary<string, ForYouShown> ParseShown(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json)
                ? new Dictionary<string, ForYouShown>(StringComparer.Ordinal)
                : new Dictionary<string, ForYouShown>(JsonSerializer.Deserialize<Dictionary<string, ForYouShown>>(json, Json) ?? new(), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, ForYouShown>(StringComparer.Ordinal);
        }
    }

    /// <summary>A user's shown record as <see cref="ParseShown"/> reads it.</summary>
    public static string SerializeShown(IReadOnlyDictionary<string, ForYouShown> shown) => JsonSerializer.Serialize(shown);

    /// <summary>Where a user's shown record is kept: <c>portalito/parati/shown-&lt;user id&gt;.json</c> in Jellyfin's data folder.</summary>
    public static string ShownPath(string dataPath, Guid user)
        => Path.Combine(dataPath, "portalito", "parati", "shown-" + user.ToString("N", CultureInfo.InvariantCulture) + ".json");

    // ---- titles held ----

    /// <summary>
    /// How long a title that made it into a "Para ti" library is kept there whatever the next runs rank (unless it is
    /// watched meanwhile). The library is rebuilt whenever its owner finishes something, and the recommendation lists
    /// it is ranked from are not identical from one hour to the next: without this a title near the cut entered and
    /// left over and over, and each time its whole show was deleted and written again (one show removed nine times
    /// in two days, measured 2026-12-12).
    /// </summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromHours(24);

    /// <summary>
    /// How many titles are held at most (the ones that came in last): the rest of the library stays open to what ranks
    /// best now, so a library whose titles all came in together -- a new user's, or the first run with this -- doesn't
    /// stand still for a day.
    /// </summary>
    public const int HeldAtMost = Cap / 3;

    /// <summary>
    /// The candidates to look for in the portal: the titles held first, so they are found before the list is full,
    /// then the ranked ones. Held: a recommendation (never the trending fill) in the library since less than
    /// <see cref="HoldFor"/> and not in <paramref name="exclude"/>; the <see cref="HeldAtMost"/> that came in last.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> WithHeld(IReadOnlyList<TmdbEntry> ranked, IEnumerable<ForYouHeld> held, IReadOnlySet<string> exclude, DateTime now)
        => held.Where(h => h.Recommended && now - h.Since < HoldFor && !exclude.Contains(Key(h.Entry.IsSeries, h.Entry.Id)))
            .OrderByDescending(h => h.Since)
            .Take(HeldAtMost)
            .Select(h => h.Entry)
            .Concat(ranked)
            .DistinctBy(e => Key(e.IsSeries, e.Id), StringComparer.Ordinal)
            .ToList();

    /// <summary>The place of each ranked title, to put what the portal had back in rank order (a held title no longer ranked goes last).</summary>
    public static int Place(IReadOnlyList<TmdbEntry> ranked, TmdbEntry? entry)
    {
        if (entry is null)
        {
            return int.MaxValue;
        }

        for (var i = 0; i < ranked.Count; i++)
        {
            if (ranked[i].IsSeries == entry.IsSeries && string.Equals(ranked[i].Id, entry.Id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    /// <summary>
    /// What the library holds after a run: each title with when it came in (kept from <paramref name="known"/> when it
    /// was there already) and whether it is one of <paramref name="recommended"/> (or was, when it is held).
    /// </summary>
    public static List<ForYouHeld> UpdateHeld(IEnumerable<ForYouHeld> known, IEnumerable<TmdbEntry> now, IReadOnlySet<string> recommended, DateTime at)
    {
        var before = known.GroupBy(h => Key(h.Entry.IsSeries, h.Entry.Id), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return now.DistinctBy(e => Key(e.IsSeries, e.Id), StringComparer.Ordinal)
            .Select(e =>
            {
                var key = Key(e.IsSeries, e.Id);
                var was = before.GetValueOrDefault(key);
                return new ForYouHeld(e, was?.Since ?? at, recommended.Contains(key) || (was?.Recommended ?? false));
            })
            .ToList();
    }

    /// <summary>The held record from its file's text; empty when it is missing or unreadable.</summary>
    public static List<ForYouHeld> ParseHeld(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<List<ForYouHeld>>(json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>Where a user's held record is kept: <c>portalito/parati/held-&lt;user id&gt;.json</c> in Jellyfin's data folder.</summary>
    public static string HeldPath(string dataPath, Guid user)
        => Path.Combine(dataPath, "portalito", "parati", "held-" + user.ToString("N", CultureInfo.InvariantCulture) + ".json");

    // ---- offline check ----

    /// <summary>
    /// The offline check's split: the <see cref="HeldOut"/> titles watched last (with a TMDB id and a play date, watched
    /// rather than dropped: finished, or a series with an episode played) are hidden; the rest are what a run would
    /// recommend from. Seeds as <see cref="PickSeeds"/> merged them.
    /// </summary>
    public static (IReadOnlyList<ForYouSeed> Kept, IReadOnlyList<ForYouSeed> Hidden) HoldOut(IReadOnlyList<ForYouSeed> seeds, int count = HeldOut)
    {
        var hidden = seeds
            .Where(s => s.TmdbId is not null && s.LastPlayed is not null && !s.Abandoned && (s.Finished || s.EpisodesPlayed > 0))
            .OrderByDescending(s => s.LastPlayed)
            .Take(count)
            .ToList();
        return (seeds.Where(s => !hidden.Contains(s)).ToList(), hidden);
    }

    /// <summary>How many of the <paramref name="hidden"/> titles are in the first <paramref name="top"/> of <paramref name="ranked"/>.</summary>
    public static int Hits(IReadOnlyList<TmdbEntry> ranked, IEnumerable<ForYouSeed> hidden, int top = Cap)
    {
        var keys = ranked.Take(top).Select(e => Key(e.IsSeries, e.Id)).ToHashSet(StringComparer.Ordinal);
        return hidden.Count(s => s.TmdbId is not null && keys.Contains(Key(s)));
    }

    /// <summary>
    /// The list reordered so series take about <paramref name="seriesShare"/> of every prefix: each place goes to the kind
    /// further behind its share, each kind keeping its own order. When one kind runs out the other fills the rest.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> Interleave(IReadOnlyList<TmdbEntry> ranked, double seriesShare)
    {
        var series = new Queue<TmdbEntry>(ranked.Where(e => e.IsSeries));
        var movies = new Queue<TmdbEntry>(ranked.Where(e => !e.IsSeries));
        var result = new List<TmdbEntry>(ranked.Count);
        var seriesTaken = 0;
        while (series.Count > 0 || movies.Count > 0)
        {
            var wantSeries = movies.Count == 0 || (series.Count > 0 && seriesTaken < seriesShare * (result.Count + 1));
            result.Add(wantSeries ? series.Dequeue() : movies.Dequeue());
            seriesTaken += wantSeries ? 1 : 0;
        }

        return result;
    }

    /// <summary>
    /// The candidates a library is filled from: the recommendations first, then <paramref name="fallback"/> (trending) for
    /// whoever has too little history or too few matches -- seen or repeated titles left out. The fallback fades like the
    /// recommendations do: scored 1 / (1 + place) times <see cref="ShownPenalty"/>, so a trending title skipped for a week
    /// gives way to the next ones.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> WithFallback(IReadOnlyList<TmdbEntry> recommended, IReadOnlyList<TmdbEntry> fallback, IReadOnlySet<string> exclude, IReadOnlyDictionary<string, ForYouShown>? shown = null)
        => recommended
            .Concat(fallback
                .Where(e => !exclude.Contains(Key(e.IsSeries, e.Id)))
                .Select((e, i) => (Entry: e, Score: ShownPenalty(shown?.GetValueOrDefault(Key(e.IsSeries, e.Id))) / (1 + i), Place: i))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Place)
                .Select(x => x.Entry))
            .DistinctBy(e => Key(e.IsSeries, e.Id))
            .ToList();

    // ---- imported history ----

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>
    /// History imported from elsewhere (another server's watch history), as seeds: a JSON array of
    /// <c>{tmdbId, isSeries, title, year, lastPlayed, favorite, finished, imdbId}</c>; unknown fields ignored, entries
    /// without a title or TMDB id skipped. Throws <see cref="JsonException"/> on malformed JSON.
    /// </summary>
    public static IReadOnlyList<ForYouSeed> ParseImported(string json)
        => (JsonSerializer.Deserialize<List<ImportedSeed>>(json, Json) ?? new List<ImportedSeed>())
            .Where(s => s.TmdbId is not null || !string.IsNullOrWhiteSpace(s.Title))
            .Select(s => new ForYouSeed(s.TmdbId, s.IsSeries, s.Title?.Trim() ?? string.Empty, s.Year, ParseDate(s.LastPlayed), s.Favorite, s.Finished, null, s.ImdbId))
            .ToList();

    /// <summary>A play date as ISO 8601 or as Jellyfin's database writes it ("2026-12-03 01:23:45.123"), taken as UTC; null when unreadable.</summary>
    private static DateTime? ParseDate(string? text)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date) ? date : null;

    /// <summary>Imported seeds as stored: the same shape <see cref="ParseImported"/> reads.</summary>
    public static string SerializeImported(IEnumerable<ForYouSeed> seeds)
        => JsonSerializer.Serialize(
            seeds.Select(s => new ImportedSeed { TmdbId = s.TmdbId, IsSeries = s.IsSeries, Title = s.Title, Year = s.Year, LastPlayed = s.LastPlayed?.ToString("o", CultureInfo.InvariantCulture), Favorite = s.Favorite, Finished = s.Finished, ImdbId = s.ImdbId }).ToList(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

    /// <summary>Where a user's imported history is kept: <c>portalito/parati/seeds-&lt;user id&gt;.json</c> in Jellyfin's data folder.</summary>
    public static string ImportedPath(string dataPath, Guid user)
        => Path.Combine(dataPath, "portalito", "parati", "seeds-" + user.ToString("N", CultureInfo.InvariantCulture) + ".json");

    /// <summary>The file in a user's "Para ti" folder that says it holds only trending titles: they haven't watched enough yet.</summary>
    public const string StarterMark = ".portalito-starter";

    /// <summary>What the row is called while it holds only trending titles (<see cref="StarterMark"/>).</summary>
    public const string StarterTitle = "Populares para empezar";

    /// <summary>What the row is called once it's personal.</summary>
    public const string Title = "Para ti";

    /// <summary>Records in a user's "Para ti" folder whether its titles are only trending ones (<see cref="StarterMark"/>).</summary>
    public static void MarkStarter(string root, bool starter)
    {
        var mark = Path.Combine(root, StarterMark);
        if (starter)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(mark, string.Empty);
        }
        else if (File.Exists(mark))
        {
            File.Delete(mark);
        }
    }

    /// <summary>The row's title for the user whose "Para ti" folder is <paramref name="root"/>.</summary>
    public static string TitleFor(string root) => File.Exists(Path.Combine(root, StarterMark)) ? StarterTitle : Title;

    private sealed class ImportedSeed
    {
        public int? TmdbId { get; set; }

        public bool IsSeries { get; set; }

        public string? Title { get; set; }

        public int? Year { get; set; }

        public string? LastPlayed { get; set; }

        public bool Favorite { get; set; }

        public bool Finished { get; set; }

        public string? ImdbId { get; set; }
    }
}

/// <summary>
/// One user in the offline check (<c>RecentSyncTask.CheckForYouAsync</c>): how many titles they watched, the ones hidden,
/// and how many of those each scoring recommended back (and which). <see cref="Note"/> says why a user wasn't scored, or
/// what went wrong.
/// </summary>
public sealed record ForYouCheckUser(
    string User,
    int Seeds,
    IReadOnlyList<string> Hidden,
    int LegacyHits,
    int CurrentHits,
    IReadOnlyList<string> LegacyFound,
    IReadOnlyList<string> CurrentFound,
    string? Note = null);

/// <summary>The offline check's totals over the users it could score, out of the first <see cref="Top"/> places, and each user.</summary>
public sealed record ForYouCheckReport(int Top, int Users, int Hidden, int LegacyHits, int CurrentHits, IReadOnlyList<ForYouCheckUser> PerUser);
