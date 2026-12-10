using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Jellyfin.Plugin.Portalito.Catalog;

namespace Jellyfin.Plugin.Portalito.Metadata;

/// <summary>
/// GETs one TMDB v3 endpoint: the response text, or null when TMDB says there's nothing there (404). Any other failure (a
/// rate limit, a 5xx, a rejected key, no network) throws <see cref="HttpRequestException"/>, so it is never cached as
/// "no match" -- until 0.1.2.0 a TMDB outage left the titles looked up during it without synopsis or poster for a week.
/// Testable without a network.
/// </summary>
public interface ITmdbTransport
{
    Task<string?> GetAsync(string path, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken);
}

/// <summary>HttpClient-backed <see cref="ITmdbTransport"/> against the real TMDB v3 API (auth: the v3 key as <c>api_key</c>).</summary>
public sealed class HttpTmdbTransport : ITmdbTransport
{
    private const string BaseUrl = "https://api.themoviedb.org/3/";

    private readonly HttpClient _http;

    public HttpTmdbTransport(HttpClient http) => _http = http;

    public async Task<string?> GetAsync(string path, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken)
    {
        var pairs = query.Select(kv => $"{HttpUtility.UrlEncode(kv.Key)}={HttpUtility.UrlEncode(kv.Value)}");
        using var response = await _http.GetAsync(new Uri($"{BaseUrl}{path}?{string.Join('&', pairs)}"), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        // The status only: the request URL carries the API key.
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : throw new HttpRequestException($"TMDB answered {(int)response.StatusCode} for {path}", null, response.StatusCode);
    }
}

/// <summary>
/// What to look a Portalito title up by: its display name, its <c>alias</c> (original/English title), year, and — when the
/// portal's <c>keyWords</c> gave one — its IMDb id, which yields an exact TMDB match with no title guessing.
/// </summary>
public sealed record TitleQuery(string Title, string? OriginalTitle, int? Year, bool IsSeries, string? ImdbId = null);

/// <summary>What TMDB can fill in. Any field may be null. <see cref="Id"/> is the match's TMDB id; <see cref="Votes"/> how many voted its rating.</summary>
/// <see cref="Title"/> is its Latin American (es-MX) title -- TMDB gives the original one when there's no translation --
/// and <see cref="OriginalTitle"/> its original one.
public sealed record TmdbInfo(string? Overview, string? PosterUrl, int? Year = null, double? Rating = null, int? Id = null, int? Votes = null, string? Title = null, string? OriginalTitle = null);

/// <summary>A show's landscape art: a textless backdrop, a titled landscape (Jellyfin's Thumb), and its logo. Any may be null.</summary>
public sealed record TmdbArtwork(string? BackdropUrl, string? ThumbUrl, string? LogoUrl)
{
    internal static readonly TmdbArtwork None = new(null, null, null);
}

/// <summary>One TMDB season: how many episodes it lists, and the still of each episode number that has one.</summary>
public sealed record TmdbSeason(int EpisodeCount, IReadOnlyDictionary<int, string> Stills)
{
    internal static readonly TmdbSeason None = new(0, new Dictionary<int, string>());
}

/// <summary>Picks the TMDB search result that is really the same title, or none.</summary>
public static class TmdbMatching
{
    /// <summary>
    /// A result matches when its title or original title, normalized (lowercase, no accents, letters and digits
    /// only), equals the query's title or original title. Movies must also be within a year of the query's year:
    /// Portalito's year is reliable for movies (e.g. The Dark Knight, 2008). Series only use the year to prefer the
    /// closest of several exact-title matches: a season's <c>releaseTime</c> is often its upload date, not the show's
    /// first air date (measured: "Avatar: The last airbender" T2 reports 2026). A miss is fine -- TMDB only ever
    /// fills fields Portalito left blank, so the cost of refusing a match is nothing, and of a wrong one is a wrong synopsis.
    /// </summary>
    public static JsonObject? Pick(JsonArray? results, TitleQuery query)
    {
        var wanted = new[] { query.Title, query.OriginalTitle }.Select(Normalize).Where(t => t.Length > 0).ToHashSet();
        if (wanted.Count == 0)
        {
            return null;
        }

        var candidates = (results ?? new JsonArray()).OfType<JsonObject>()
            .Where(r => new[] { Str(r, "title"), Str(r, "name"), Str(r, "original_title"), Str(r, "original_name") }
                .Any(t => wanted.Contains(Normalize(t))))
            .Select(r => (Result: r, Year: PortalJson.Year(r[query.IsSeries ? "first_air_date" : "release_date"])))
            .ToList();

        if (!query.IsSeries)
        {
            return query.Year is { } year
                ? candidates.FirstOrDefault(c => c.Year is { } y && Math.Abs(y - year) <= 1).Result
                : null;
        }

        return query.Year is { } showYear
            ? candidates.OrderBy(c => c.Year is { } y ? Math.Abs(y - showYear) : int.MaxValue).FirstOrDefault().Result
            : candidates.FirstOrDefault().Result;
    }

    public static string Normalize(string? text)
    {
        var builder = new StringBuilder();
        foreach (var ch in (text ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    private static string? Str(JsonObject o, string key) => PortalJson.Str(o[key]);
}

/// <summary>
/// TMDB as a fallback for what Portalito leaves blank: mostly the synopsis (the portal's <c>description</c> is usually
/// empty), sometimes the poster (owner decision 2026-09-23). The one exception is "Destacado": its configured rows
/// are TMDB lists (trending, popular, discover...) via <see cref="ListAsync"/>, but even there only titles the portal
/// actually has are listed, and what plays is always the portal's (owner decision 2026-09-30).
/// </summary>
public sealed class TmdbClient
{
    private const string Language = "es-MX";
    private const string FallbackLanguage = "en-US";
    internal const string PosterBase = "https://image.tmdb.org/t/p/w342";
    internal const string BackdropBase = "https://image.tmdb.org/t/p/w1280";
    internal const string LogoBase = "https://image.tmdb.org/t/p/w500";
    internal const string StillBase = "https://image.tmdb.org/t/p/original";

    private static readonly TmdbInfo NoMatch = new(null, null);

    private readonly ITmdbTransport _transport;
    private readonly string _apiKey;

    // Misses are cached too (as NoMatch), so a title TMDB doesn't know isn't looked up again on every listing.
    private readonly TtlCache<TmdbInfo> _cache;
    private readonly TtlCache<string> _portuguese;
    private readonly TtlCache<string> _taste;

    // Trending/popular move during the day; six hours keeps a row fresh without refetching on every listing.
    private readonly TtlCache<IReadOnlyList<TmdbEntry>> _lists;

    // "Siguiendo" art. A season whose every episode has a still won't change; one with gaps is likely airing, and TMDB
    // adds a new episode's still days after it airs -- so it's asked again daily.
    private readonly TtlCache<TmdbArtwork> _artwork;
    private readonly TtlCache<TmdbSeason> _completeSeasons;
    private readonly TtlCache<TmdbSeason> _airingSeasons;

    public TmdbClient(ITmdbTransport transport, string apiKey, TimeProvider clock)
    {
        _transport = transport;
        _apiKey = apiKey;
        _cache = new TtlCache<TmdbInfo>(clock, TimeSpan.FromDays(7), capacity: 20_000);
        _lists = new TtlCache<IReadOnlyList<TmdbEntry>>(clock, TimeSpan.FromHours(6), capacity: 256);
        // Sized for a whole nightly sync (~1,300 library movies, ~1,000 shows, their seasons) so the next night's run
        // reuses them: at 512/2,048 most entries were evicted before they were asked for again.
        _artwork = new TtlCache<TmdbArtwork>(clock, TimeSpan.FromDays(7), capacity: 8_192);
        _completeSeasons = new TtlCache<TmdbSeason>(clock, TimeSpan.FromDays(14), capacity: 8_192);
        _airingSeasons = new TtlCache<TmdbSeason>(clock, TimeSpan.FromHours(24), capacity: 8_192);
        _recommendations = new TtlCache<IReadOnlyList<TmdbEntry>>(clock, TimeSpan.FromDays(3), capacity: 4_096);
        _tvdb = new TtlCache<int>(clock, TimeSpan.FromDays(30), capacity: 4_096);
        _portuguese = new TtlCache<string>(clock, TimeSpan.FromDays(7), capacity: 8_192);
        _taste = new TtlCache<string>(clock, TimeSpan.FromDays(30), capacity: 8_192);
    }

    private readonly TtlCache<int> _tvdb;

    private readonly TtlCache<IReadOnlyList<TmdbEntry>> _recommendations;

    /// <summary>A TV show's backdrop, landscape and logo (<see cref="PickArtwork"/>). A failed request throws and isn't cached.</summary>
    public Task<TmdbArtwork> ArtworkAsync(int tvId, CancellationToken cancellationToken)
        => ImagesAsync("tv", tvId, cancellationToken);

    /// <summary>A movie's backdrop, landscape and logo, picked the same way as a show's. A failed request throws and isn't cached.</summary>
    public Task<TmdbArtwork> MovieArtworkAsync(int movieId, CancellationToken cancellationToken)
        => ImagesAsync("movie", movieId, cancellationToken);

    private async Task<TmdbArtwork> ImagesAsync(string kind, int id, CancellationToken cancellationToken)
    {
        var key = kind + "/" + id.ToString(CultureInfo.InvariantCulture);
        if (_artwork.TryGet(key, out var cached))
        {
            return cached;
        }

        var body = await _transport.GetAsync(
            $"{key}/images",
            new Dictionary<string, string> { ["api_key"] = _apiKey, ["include_image_language"] = "es,en,null" },
            cancellationToken).ConfigureAwait(false);
        var artwork = body is null ? TmdbArtwork.None : PickArtwork(JsonNode.Parse(body) as JsonObject);
        _artwork.Set(key, artwork);
        return artwork;
    }

    /// <summary>One season's episode count and stills; <see cref="TmdbSeason.None"/> when TMDB has no such season.</summary>
    public async Task<TmdbSeason> SeasonAsync(int tvId, int season, CancellationToken cancellationToken)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{tvId}/{season}");
        if (_completeSeasons.TryGet(key, out var cached) || _airingSeasons.TryGet(key, out cached))
        {
            return cached;
        }

        var body = await _transport.GetAsync(
            $"tv/{key.Replace("/", "/season/", StringComparison.Ordinal)}",
            new Dictionary<string, string> { ["api_key"] = _apiKey, ["language"] = Language },
            cancellationToken).ConfigureAwait(false);
        var episodes = body is null ? new List<JsonObject>() : PortalJson.Objects(JsonNode.Parse(body)?["episodes"]).ToList();
        var stills = new Dictionary<int, string>();
        foreach (var episode in episodes)
        {
            if (PortalJson.Int(episode["episode_number"]) is { } number && PortalJson.NonBlank(episode["still_path"]) is { } still)
            {
                stills.TryAdd(number, StillBase + still);
            }
        }

        var result = episodes.Count == 0 ? TmdbSeason.None : new TmdbSeason(episodes.Count, stills);
        (stills.Count == episodes.Count ? _completeSeasons : _airingSeasons).Set(key, result);
        return result;
    }

    /// <summary>
    /// Picks from a <c>tv/{id}/images</c> answer, best-voted first: the backdrop without text (<c>iso_639_1</c> null) as
    /// Jellyfin's Backdrop, a Spanish then English one (it carries the title, as a library's landscape does) as its
    /// Thumb, and a Spanish then English logo. A missing kind falls back to whatever backdrop/logo there is.
    /// </summary>
    internal static TmdbArtwork PickArtwork(JsonObject? images)
    {
        static IReadOnlyList<(string Path, string? Language)> Ranked(JsonNode? list)
            => PortalJson.Objects(list)
                .Select(i => (Path: PortalJson.NonBlank(i["file_path"]), Language: PortalJson.NonBlank(i["iso_639_1"]), Votes: double.TryParse(PortalJson.Str(i["vote_average"]), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0))
                .Where(i => i.Path is not null)
                .OrderByDescending(i => i.Votes)
                .Select(i => (i.Path!, i.Language))
                .ToList();

        static string? First(IReadOnlyList<(string Path, string? Language)> ranked, params string?[] languages)
            => languages.Select(l => ranked.FirstOrDefault(i => i.Language == l).Path).FirstOrDefault(p => p is not null);

        var backdrops = Ranked(images?["backdrops"]);
        var logos = Ranked(images?["logos"]);
        var backdrop = First(backdrops, null, "es", "en") ?? backdrops.FirstOrDefault().Path;
        var thumb = First(backdrops, "es", "en") ?? backdrop;
        var logo = First(logos, "es", "en", null) ?? logos.FirstOrDefault().Path;
        return new TmdbArtwork(
            backdrop is null ? null : BackdropBase + backdrop,
            thumb is null ? null : BackdropBase + thumb,
            logo is null ? null : LogoBase + logo);
    }

    /// <summary>
    /// One configured row's TMDB list, newest-first as TMDB ranks it: each page fetched in es-MX (the titles the portal's
    /// Spanish names match best) and en-US (for the portal's English <c>alias</c>). Empty for an unknown source or when
    /// TMDB answers nothing; an empty first page isn't cached, so a transient TMDB failure isn't remembered.
    /// </summary>
    public Task<IReadOnlyList<TmdbEntry>> ListAsync(FeaturedRow row, CancellationToken cancellationToken)
        => ListAsync(row, TmdbLists.MaxPages, cancellationToken);

    /// <summary>The same, letting the row's <c>pages</c> go up to <paramref name="maxPages"/> (a library built from it).</summary>
    public async Task<IReadOnlyList<TmdbEntry>> ListAsync(FeaturedRow row, int maxPages, CancellationToken cancellationToken)
    {
        if (TmdbLists.Endpoint(row, maxPages) is not { } endpoint)
        {
            return Array.Empty<TmdbEntry>();
        }

        var excluded = TmdbLists.ExcludedLanguages(row);
        var key = endpoint.Path + "?" + string.Join('&', endpoint.Query.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)) + "#" + endpoint.Pages
                  + (excluded.Count == 0 ? string.Empty : "!" + string.Join(',', excluded.Order(StringComparer.OrdinalIgnoreCase)));
        if (_lists.TryGet(key, out var cached))
        {
            return cached;
        }

        var spanish = new List<JsonObject>();
        var english = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var complete = true;
        for (var page = 1; page <= endpoint.Pages; page++)
        {
            IReadOnlyList<JsonObject> es, en;
            try
            {
                es = await ListPageAsync(endpoint.Path, endpoint.Query, Language, page, cancellationToken).ConfigureAwait(false);
                en = es.Count == 0 ? Array.Empty<JsonObject>() : await ListPageAsync(endpoint.Path, endpoint.Query, FallbackLanguage, page, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (page > 1)
            {
                // A later page failed: show what came, but don't keep a short list for six hours.
                complete = false;
                break;
            }

            if (es.Count == 0)
            {
                break;
            }

            spanish.AddRange(es);
            foreach (var r in en)
            {
                if (TmdbLists.Key(r, endpoint.IsSeries) is { } k)
                {
                    english.TryAdd(k, r);
                }
            }
        }

        // Cached when TMDB answered at all, even if the language filter then left nothing: that is a real answer.
        var fetched = TmdbLists.ToEntries(spanish, english, endpoint.IsSeries, PosterBase);
        var entries = TmdbLists.WithoutLanguages(fetched, excluded);
        if (fetched.Count > 0 && complete)
        {
            _lists.Set(key, entries);
        }

        return entries;
    }

    /// <summary>A series' TVDB id (what fanart.tv knows series by), from its TMDB external ids; null when TMDB has none.</summary>
    public async Task<int?> TvdbIdAsync(int tvId, CancellationToken cancellationToken)
    {
        var path = "tv/" + tvId.ToString(CultureInfo.InvariantCulture) + "/external_ids";
        if (_tvdb.TryGet(path, out var cached))
        {
            return cached == 0 ? null : cached;
        }

        var body = await _transport.GetAsync(path, new Dictionary<string, string> { ["api_key"] = _apiKey }, cancellationToken).ConfigureAwait(false);
        var id = body is null ? null : PortalJson.Int(JsonNode.Parse(body)?["tvdb_id"]);
        _tvdb.Set(path, id ?? 0);
        return id;
    }

    /// <summary>
    /// The same TMDB image in high resolution: a poster at 780 px wide instead of 342, a backdrop or landscape at its
    /// original size (1920 or 3840 px) instead of 1280. Any other URL is returned as it is.
    /// </summary>
    public static string? Hd(string? url)
        => url?.Replace("/t/p/w342/", "/t/p/w780/", StringComparison.Ordinal).Replace("/t/p/w1280/", "/t/p/original/", StringComparison.Ordinal);

    /// <summary>
    /// TMDB's recommendations for one title ("people who liked this also liked"), first page, as list entries: what a
    /// "Para ti" library builds on. Cached for days -- they barely move. A failed request throws and isn't cached.
    /// </summary>
    public async Task<IReadOnlyList<TmdbEntry>> RecommendationsAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var path = (isSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture) + "/recommendations";
        if (_recommendations.TryGet(path, out var cached))
        {
            return cached;
        }

        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        var es = await ListPageAsync(path, empty, Language, 1, cancellationToken).ConfigureAwait(false);
        var en = es.Count == 0 ? Array.Empty<JsonObject>() : await ListPageAsync(path, empty, FallbackLanguage, 1, cancellationToken).ConfigureAwait(false);
        var english = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var r in en)
        {
            if (TmdbLists.Key(r, isSeries) is { } k)
            {
                english.TryAdd(k, r);
            }
        }

        var entries = TmdbLists.ToEntries(es, english, isSeries, PosterBase);
        _recommendations.Set(path, entries);
        return entries;
    }

    /// <summary>
    /// TMDB's recommendations, then its similar titles, three pages of each, in that order without repeats: a wider list
    /// than <see cref="RecommendationsAsync"/>, for matching against a fixed set of titles ("Porque viste X"). Ids and kinds
    /// only matter there, so only the Spanish pages are read. Cached like the recommendations.
    /// </summary>
    public async Task<IReadOnlyList<TmdbEntry>> RelatedAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var path = (isSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture);
        if (_recommendations.TryGet(path + "#related", out var cached))
        {
            return cached;
        }

        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        var english = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var all = new List<TmdbEntry>();
        foreach (var kind in new[] { "/recommendations", "/similar" })
        {
            for (var page = 1; page <= 3; page++)
            {
                var results = await ListPageAsync(path + kind, empty, Language, page, cancellationToken).ConfigureAwait(false);
                all.AddRange(TmdbLists.ToEntries(results, english, isSeries, PosterBase));
                if (results.Count < 20)
                {
                    break;
                }
            }
        }

        var entries = all.DistinctBy(e => e.Id).ToList();
        _recommendations.Set(path + "#related", entries);
        return entries;
    }

    /// <summary>
    /// The title's Brazilian Portuguese (pt-BR) title, or null: what tells a portal name filed in Portuguese apart from a
    /// Spanish one when the Latin American title is just the original (<see cref="LatinTitle"/>). Cached a week.
    /// </summary>
    public async Task<string?> PortugueseTitleAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var path = (isSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture);
        if (_portuguese.TryGet(path, out var cached))
        {
            return cached.Length == 0 ? null : cached;
        }

        var query = new Dictionary<string, string>(StringComparer.Ordinal) { ["api_key"] = _apiKey, ["language"] = "pt-BR" };
        var body = await _transport.GetAsync(path, query, cancellationToken).ConfigureAwait(false);
        var title = body is null ? null : PortalJson.NonBlank(JsonNode.Parse(body)?[isSeries ? "name" : "title"]);
        _portuguese.Set(path, title ?? string.Empty);
        return title;
    }

    /// <summary>
    /// A title's genres (TMDB's English names, split where TMDB joins two: "Action &amp; Adventure") and its countries of
    /// origin -- what a person's imported history says about their taste (<see cref="Recent.RecentSyncTask"/>'s personal
    /// row order). Empty on a TMDB failure. Cached 30 days.
    /// </summary>
    public async Task<(IReadOnlyList<string> Genres, IReadOnlyList<string> Countries)> TasteAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var parts = await DetailAsync(id, isSeries, cancellationToken).ConfigureAwait(false);
        return parts is null ? (Array.Empty<string>(), Array.Empty<string>()) : (Split(parts[0]), Split(parts[1]));
    }

    /// <summary>
    /// A title's English (en-US) and original names and its first year, from the same cached answer as
    /// <see cref="TasteAsync"/>: what an anime is searched by on AniList. Nulls on a TMDB failure.
    /// </summary>
    public async Task<(string? English, string? Original, int? Year)> NamesAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var parts = await DetailAsync(id, isSeries, cancellationToken).ConfigureAwait(false);
        return parts is null
            ? (null, null, null)
            : (NullIfEmpty(parts[2]), NullIfEmpty(parts[3]), int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null);

        static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
    }

    private static string[] Split(string list) => list.Split('|', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The languages a title's translated names are taken in (<see cref="TitlesAsync"/>).</summary>
    private static readonly string[] TitleLanguages = { "es", "pt", "en" };

    /// <summary>The countries a title's alternative names are taken from (<see cref="TitlesAsync"/>).</summary>
    private static readonly string[] TitleCountries = { "MX", "ES", "AR", "CO", "CL", "PE", "VE", "BR", "US" };

    /// <summary>
    /// The names a title goes by -- its own, its original, its Spanish, Portuguese and English translations and its
    /// alternative names in those countries -- and its first year: what tells that a local copy filed under one name
    /// ("The Handmaid's Tale") is the portal's title filed under another ("El cuento de la criada"). One request. No
    /// names for an id TMDB doesn't know; null on a TMDB failure (worth asking again). Not cached here: the caller keeps
    /// the answer (<see cref="Following.LocalTitles"/>).
    /// </summary>
    public async Task<(IReadOnlyList<string> Names, int? Year)?> TitlesAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        var path = (isSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture);
        try
        {
            var query = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["api_key"] = _apiKey, ["language"] = "en-US", ["append_to_response"] = "translations,alternative_titles",
            };
            var body = await _transport.GetAsync(path, query, cancellationToken).ConfigureAwait(false);
            return body is null ? (Array.Empty<string>(), null) : ParseTitles(JsonNode.Parse(body), isSeries);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>The names and first year in a TMDB detail answer that carries its translations and alternative titles.</summary>
    internal static (IReadOnlyList<string> Names, int? Year) ParseTitles(JsonNode? node, bool isSeries)
    {
        var names = new List<string>();
        void Add(JsonNode? value)
        {
            if (PortalJson.NonBlank(value) is { } name && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        Add(node?[isSeries ? "name" : "title"]);
        Add(node?[isSeries ? "original_name" : "original_title"]);
        foreach (var translation in node?["translations"]?["translations"] as JsonArray ?? new JsonArray())
        {
            if (PortalJson.NonBlank(translation?["iso_639_1"]) is { } language && TitleLanguages.Contains(language, StringComparer.Ordinal))
            {
                Add(translation?["data"]?[isSeries ? "name" : "title"]);
            }
        }

        // A series lists them under "results", a movie under "titles".
        var alternatives = node?["alternative_titles"];
        foreach (var alternative in (alternatives?["results"] ?? alternatives?["titles"]) as JsonArray ?? new JsonArray())
        {
            if (PortalJson.NonBlank(alternative?["iso_3166_1"]) is { } country && TitleCountries.Contains(country, StringComparer.Ordinal))
            {
                Add(alternative?["title"]);
            }
        }

        return (names, PortalJson.Year(node?[isSeries ? "first_air_date" : "release_date"]));
    }

    /// <summary>
    /// A title's en-US detail, kept as five fields: genres and countries ('|'-joined), English name, original name, year.
    /// Null on a TMDB failure (not cached).
    /// </summary>
    private async Task<string[]?> DetailAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        const char Field = '\u001f';
        var path = (isSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture);
        if (!_taste.TryGet(path, out var cached))
        {
            try
            {
                var query = new Dictionary<string, string>(StringComparer.Ordinal) { ["api_key"] = _apiKey, ["language"] = "en-US" };
                var body = await _transport.GetAsync(path, query, cancellationToken).ConfigureAwait(false);
                var node = body is null ? null : JsonNode.Parse(body);
                var genres = (node?["genres"] as JsonArray ?? new JsonArray())
                    .Select(g => PortalJson.NonBlank(g?["name"]))
                    .OfType<string>()
                    .SelectMany(TasteGenres);
                var countries = (node?["origin_country"] as JsonArray ?? new JsonArray())
                    .Select(c => c?.GetValueKind() == System.Text.Json.JsonValueKind.String ? c.GetValue<string>() : null)
                    .OfType<string>();
                var english = PortalJson.NonBlank(node?[isSeries ? "name" : "title"]) ?? string.Empty;
                var original = PortalJson.NonBlank(node?[isSeries ? "original_name" : "original_title"]) ?? string.Empty;
                var year = PortalJson.Year(node?[isSeries ? "first_air_date" : "release_date"])?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                cached = string.Join(Field, string.Join('|', genres), string.Join('|', countries), english.Replace(Field, ' '), original.Replace(Field, ' '), year);
                _taste.Set(path, cached);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return null;
            }
        }

        var parts = cached.Split(Field);
        return parts.Length == 5 ? parts : null;
    }

    /// <summary>TMDB's TV genres join two ("Sci-Fi &amp; Fantasy"); the portal's tags, which the libraries carry, name one.</summary>
    internal static IEnumerable<string> TasteGenres(string tmdbGenre) => tmdbGenre switch
    {
        "Science Fiction" => new[] { "Sci-Fi" },
        "Action & Adventure" => new[] { "Action", "Adventure" },
        "Sci-Fi & Fantasy" => new[] { "Sci-Fi", "Fantasy" },
        "War & Politics" => new[] { "War" },
        _ => new[] { tmdbGenre },
    };

    /// <summary>
    /// <see cref="PortugueseTitleAsync"/>, with a TMDB failure taken as "no Portuguese title": the name is only a tie-break,
    /// and a failure here mustn't cost the caller the lookup, artwork and id it already has.
    /// </summary>
    public async Task<string?> TryPortugueseTitleAsync(int id, bool isSeries, CancellationToken cancellationToken)
    {
        try
        {
            return await PortugueseTitleAsync(id, isSeries, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>
    /// A title found by its Brazilian Portuguese name (TMDB's search in pt-BR), with its Latin American and original
    /// titles: for a portal name in Portuguese the Spanish lookup can't match (no English alias to fall back on). Null
    /// when TMDB has no confident match. Cached like the other lookups.
    /// </summary>
    public async Task<TmdbInfo?> LookupByPortugueseAsync(TitleQuery query, CancellationToken cancellationToken)
    {
        var key = "pt|" + (query.IsSeries ? "tv|" : "movie|") + TmdbMatching.Normalize(query.Title) + "|" + query.Year?.ToString(CultureInfo.InvariantCulture);
        if (_cache.TryGet(key, out var cached))
        {
            return ReferenceEquals(cached, NoMatch) ? null : cached;
        }

        var match = await SearchAsync(query.Title, query with { OriginalTitle = null, ImdbId = null }, "pt-BR", cancellationToken).ConfigureAwait(false);
        if (PortalJson.Int(match?["id"]) is not { } id)
        {
            _cache.Set(key, NoMatch);
            return null;
        }

        var path = (query.IsSeries ? "tv/" : "movie/") + id.ToString(CultureInfo.InvariantCulture);
        var body = await _transport.GetAsync(path, new Dictionary<string, string> { ["api_key"] = _apiKey, ["language"] = Language }, cancellationToken).ConfigureAwait(false);
        if (body is null || JsonNode.Parse(body) is not JsonObject details)
        {
            return null;
        }

        var info = new TmdbInfo(
            PortalJson.NonBlank(details["overview"]),
            null,
            Id: id,
            Title: PortalJson.NonBlank(details[query.IsSeries ? "name" : "title"]),
            OriginalTitle: PortalJson.NonBlank(details[query.IsSeries ? "original_name" : "original_title"]));
        _cache.Set(key, info);
        return info;
    }

    /// <summary>
    /// The name a title is shown by: TMDB's Latin American title when TMDB translated it (it differs from the original),
    /// or when the portal's name is the Portuguese one (<paramref name="portuguese"/>; Latin America often keeps the
    /// original, "Avengers: Endgame"); otherwise the portal's own name, which may be a translation TMDB lacks.
    /// </summary>
    public static string LatinTitle(string portal, TmdbInfo? info, string? portuguese = null)
    {
        if (info?.Title is not { } latin || TmdbMatching.Normalize(latin) == TmdbMatching.Normalize(portal))
        {
            return portal;
        }

        if (info.OriginalTitle is not { } original || TmdbMatching.Normalize(latin) != TmdbMatching.Normalize(original))
        {
            return latin;
        }

        return portuguese is not null && TmdbMatching.Normalize(portuguese) == TmdbMatching.Normalize(portal) ? latin : portal;
    }

    /// <summary>Whether <see cref="LatinTitle"/> needs the Portuguese title to decide.</summary>
    public static bool NeedsPortuguese(string portal, TmdbInfo? info)
        => info is { Title: { } latin, OriginalTitle: { } original, Id: not null }
           && TmdbMatching.Normalize(latin) == TmdbMatching.Normalize(original)
           && TmdbMatching.Normalize(latin) != TmdbMatching.Normalize(portal);

    /// <summary>One saved cache entry (<see cref="SaveCache"/>): <see cref="Miss"/> marks a remembered no-match.</summary>
    private sealed record SavedEntry<T>(string Key, T? Value, DateTimeOffset At, bool Miss = false);

    private sealed record SavedCache(
        List<SavedEntry<TmdbInfo>>? Lookups,
        List<SavedEntry<TmdbArtwork>>? Artwork,
        List<SavedEntry<TmdbSeason>>? Seasons,
        List<SavedEntry<string>>? Portuguese);

    /// <summary>
    /// Saves the lookups, artwork, finished seasons and Portuguese titles to <paramref name="path"/>, so a restart of the
    /// server doesn't start them over (they live a week or two; a nightly sync asks for thousands). Best effort.
    /// </summary>
    public void SaveCache(string path)
    {
        try
        {
            var saved = new SavedCache(
                _cache.Snapshot().Select(e => ReferenceEquals(e.Value, NoMatch) ? new SavedEntry<TmdbInfo>(e.Key, null, e.StoredAt, true) : new SavedEntry<TmdbInfo>(e.Key, e.Value, e.StoredAt)).ToList(),
                _artwork.Snapshot().Select(e => new SavedEntry<TmdbArtwork>(e.Key, e.Value, e.StoredAt)).ToList(),
                _completeSeasons.Snapshot().Select(e => new SavedEntry<TmdbSeason>(e.Key, e.Value, e.StoredAt)).ToList(),
                _portuguese.Snapshot().Select(e => new SavedEntry<string>(e.Key, e.Value, e.StoredAt)).ToList());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(saved));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Not fatal: the answers are asked for again after a restart.
        }
    }

    /// <summary>Loads what <see cref="SaveCache"/> wrote; a missing or unreadable file just starts empty.</summary>
    public void LoadCache(string path)
    {
        try
        {
            if (!File.Exists(path) || System.Text.Json.JsonSerializer.Deserialize<SavedCache>(File.ReadAllText(path)) is not { } saved)
            {
                return;
            }

            _cache.Restore((saved.Lookups ?? new()).Where(e => e.Miss || e.Value is not null).Select(e => (e.Key, e.Miss ? NoMatch : e.Value!, e.At)));
            _artwork.Restore((saved.Artwork ?? new()).Where(e => e.Value is not null).Select(e => (e.Key, e.Value!, e.At)));
            _completeSeasons.Restore((saved.Seasons ?? new()).Where(e => e.Value is not null).Select(e => (e.Key, e.Value!, e.At)));
            _portuguese.Restore((saved.Portuguese ?? new()).Where(e => e.Value is not null).Select(e => (e.Key, e.Value!, e.At)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            // Starts empty, as before.
        }
    }

    private async Task<IReadOnlyList<JsonObject>> ListPageAsync(string path, IReadOnlyDictionary<string, string> query, string language, int page, CancellationToken cancellationToken)
    {
        var full = new Dictionary<string, string>(query, StringComparer.Ordinal)
        {
            ["api_key"] = _apiKey,
            ["language"] = language,
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
        };
        var body = await _transport.GetAsync(path, full, cancellationToken).ConfigureAwait(false);
        return body is null ? Array.Empty<JsonObject>() : PortalJson.Objects(JsonNode.Parse(body)?["results"]).ToArray();
    }

    /// <summary>The match's synopsis, poster, year and rating, or null when TMDB has no confident match.</summary>
    public async Task<TmdbInfo?> LookupAsync(TitleQuery query, CancellationToken cancellationToken)
    {
        var key = $"{(query.IsSeries ? "tv" : "movie")}|{query.ImdbId}|{TmdbMatching.Normalize(query.Title)}|{TmdbMatching.Normalize(query.OriginalTitle)}|{query.Year}";
        if (_cache.TryGet(key, out var cached))
        {
            return ReferenceEquals(cached, NoMatch) ? null : cached;
        }

        // An IMDb id (from the portal's keyWords) is an exact match with no title guessing. Otherwise search by the
        // original title first -- the portal often files international titles under their original name, which TMDB
        // indexes best -- then the display title. Whichever text matched is remembered for the en-US retry below.
        JsonObject? match = null;
        string? matchedText = null;
        if (!string.IsNullOrWhiteSpace(query.ImdbId))
        {
            match = await FindAsync(query.ImdbId!, query, Language, cancellationToken).ConfigureAwait(false);
        }

        if (match is null)
        {
            foreach (var text in new[] { query.OriginalTitle, query.Title }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct())
            {
                match = await SearchAsync(text!, query, Language, cancellationToken).ConfigureAwait(false);
                if (match is not null)
                {
                    matchedText = text;
                    break;
                }
            }
        }

        if (match is null)
        {
            _cache.Set(key, NoMatch);
            return null;
        }

        var overview = PortalJson.NonBlank(match["overview"]);
        var poster = PortalJson.NonBlank(match["poster_path"]) is { } path ? PosterBase + path : null;

        // Many titles have no es-MX synopsis but do have an English one; fetch the same match again in en-US just for
        // it (the poster and the rest stay from the es-MX response).
        if (overview is null)
        {
            var english = query.ImdbId is { } imdb && !string.IsNullOrWhiteSpace(imdb)
                ? await FindAsync(imdb, query, FallbackLanguage, cancellationToken).ConfigureAwait(false)
                : matchedText is not null
                    ? await SearchAsync(matchedText, query, FallbackLanguage, cancellationToken).ConfigureAwait(false)
                    : null;
            overview ??= PortalJson.NonBlank(english?["overview"]);
        }

        var info = new TmdbInfo(
            overview,
            poster,
            PortalJson.Year(match[query.IsSeries ? "first_air_date" : "release_date"]),
            PortalJson.Str(match["vote_average"]) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) && rating > 0 ? rating : null,
            PortalJson.Int(match["id"]),
            PortalJson.Int(match["vote_count"]),
            PortalJson.NonBlank(match[query.IsSeries ? "name" : "title"]),
            PortalJson.NonBlank(match[query.IsSeries ? "original_name" : "original_title"]));
        _cache.Set(key, info);
        return info;
    }

    /// <summary>An exact TMDB lookup by IMDb id; the single tv/movie result, or null if TMDB doesn't know the id.</summary>
    private async Task<JsonObject?> FindAsync(string imdbId, TitleQuery query, string language, CancellationToken cancellationToken)
    {
        var body = await _transport.GetAsync(
            $"find/{imdbId}",
            new Dictionary<string, string> { ["api_key"] = _apiKey, ["language"] = language, ["external_source"] = "imdb_id" },
            cancellationToken).ConfigureAwait(false);
        var results = body is null ? null : JsonNode.Parse(body)?[query.IsSeries ? "tv_results" : "movie_results"] as JsonArray;
        return results?.OfType<JsonObject>().FirstOrDefault();
    }

    private async Task<JsonObject?> SearchAsync(string text, TitleQuery query, string language, CancellationToken cancellationToken)
    {
        var body = await _transport.GetAsync(
            query.IsSeries ? "search/tv" : "search/movie",
            new Dictionary<string, string> { ["api_key"] = _apiKey, ["language"] = language, ["query"] = text },
            cancellationToken).ConfigureAwait(false);
        return body is null ? null : TmdbMatching.Pick(JsonNode.Parse(body)?["results"] as JsonArray, query);
    }
}
