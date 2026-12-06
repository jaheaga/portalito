using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Portalito.Metadata;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// One title a user watched (or marked favorite), as a "Para ti" library starts from it: its TMDB id when known (else
/// <see cref="Title"/>/<see cref="Year"/> find it), whether it's a series, when it was last played, and whether it was a
/// favorite or finished. Seeds come from the user's Jellyfin history and from imported history (<see cref="ForYou.ParseImported"/>).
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
    string? ImdbId = null);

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

    /// <summary>The key a title is told apart by: <c>movie:603</c>, <c>tv:1396</c>.</summary>
    public static string Key(bool isSeries, string tmdbId) => (isSeries ? "tv:" : "movie:") + tmdbId;

    /// <summary>A seed's weight: halved every <see cref="HalfLife"/> since it was last played, more for a favorite or a finished title.</summary>
    public static double Weight(ForYouSeed seed, DateTime now)
    {
        var age = seed.LastPlayed is { } played ? Math.Max(0, (now - played).TotalDays) : HalfLife.TotalDays * 2;
        return Math.Pow(0.5, age / HalfLife.TotalDays) * (seed.Favorite ? 1.5 : 1.0) * (seed.Finished ? 1.2 : 1.0);
    }

    /// <summary>
    /// The seeds recommendations are drawn from: those with a TMDB id, one per title (its latest play, favorite or finished
    /// if any copy was), heaviest first, at most <see cref="MaxSeeds"/>.
    /// </summary>
    public static IReadOnlyList<ForYouSeed> PickSeeds(IEnumerable<ForYouSeed> seeds, DateTime now)
        => seeds
            .Where(s => s.TmdbId is not null)
            .GroupBy(s => Key(s.IsSeries, s.TmdbId!.Value.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(s => s.LastPlayed ?? DateTime.MinValue).First() with
            {
                Favorite = g.Any(s => s.Favorite),
                Finished = g.Any(s => s.Finished),
            })
            .OrderByDescending(s => Weight(s, now))
            .Take(MaxSeeds)
            .ToList();

    /// <summary>
    /// The recommendations of every seed, merged: a title scores each seed's weight divided by its place in that seed's
    /// list (1 for the first), so one recommended by several recent titles rises. Titles in <paramref name="exclude"/>
    /// (seen, or seeds) and ones not out yet are dropped. The movie/series mix follows the seeds' (by weight), each kind
    /// kept to at least <see cref="MinShare"/>, interleaved so the row's first cards are already mixed.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> Rank(IReadOnlyList<(ForYouSeed Seed, IReadOnlyList<TmdbEntry> Recommended)> lists, IReadOnlySet<string> exclude, DateTime now)
    {
        var scores = new Dictionary<string, (TmdbEntry Entry, double Score)>(StringComparer.Ordinal);
        foreach (var (seed, recommended) in lists)
        {
            var weight = Weight(seed, now);
            for (var i = 0; i < recommended.Count; i++)
            {
                var entry = recommended[i];
                var key = Key(entry.IsSeries, entry.Id);
                if (exclude.Contains(key) || entry.Year > now.Year)
                {
                    continue;
                }

                var score = weight / (1 + i);
                scores[key] = scores.TryGetValue(key, out var known) ? (known.Entry, known.Score + score) : (entry, score);
            }
        }

        var ranked = scores.Values.OrderByDescending(v => v.Score).ThenBy(v => v.Entry.Id, StringComparer.Ordinal).Select(v => v.Entry).ToList();
        var seriesWeight = lists.Where(l => l.Seed.IsSeries).Sum(l => Weight(l.Seed, now));
        var total = lists.Sum(l => Weight(l.Seed, now));
        var seriesShare = total > 0 ? Math.Clamp(seriesWeight / total, MinShare, 1 - MinShare) : 0.5;
        return Interleave(ranked, seriesShare);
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
    /// whoever has too little history or too few matches -- seen or repeated titles left out.
    /// </summary>
    public static IReadOnlyList<TmdbEntry> WithFallback(IReadOnlyList<TmdbEntry> recommended, IReadOnlyList<TmdbEntry> fallback, IReadOnlySet<string> exclude)
        => recommended.Concat(fallback.Where(e => !exclude.Contains(Key(e.IsSeries, e.Id))))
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
