using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;

namespace Jellyfin.Plugin.Portalito.Metadata;

/// <summary>
/// POSTs one GraphQL query to AniList: the response text. Any failure (a rate limit, a 5xx, no network) throws
/// <see cref="HttpRequestException"/>, so it is never cached as "no match". Testable without a network.
/// </summary>
public interface IAniListTransport
{
    Task<string> PostAsync(string query, IReadOnlyDictionary<string, object?> variables, CancellationToken cancellationToken);
}

/// <summary>HttpClient-backed <see cref="IAniListTransport"/> against AniList's public GraphQL API (no key).</summary>
public sealed class HttpAniListTransport : IAniListTransport
{
    private static readonly Uri Endpoint = new("https://graphql.anilist.co");

    private readonly HttpClient _http;

    public HttpAniListTransport(HttpClient http) => _http = http;

    public async Task<string> PostAsync(string query, IReadOnlyDictionary<string, object?> variables, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "Portalito");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : throw new HttpRequestException($"AniList answered {(int)response.StatusCode}", null, response.StatusCode);
    }
}

/// <summary>An anime AniList recommends: its English, romaji and native titles, start year, and whether it is a film.</summary>
public sealed record AniListTitle(string? English, string? Romaji, string? Native, int? Year, bool IsMovie);

/// <summary>
/// AniList's fan-voted recommendations for an anime ("if you liked X, watch Y"): what "Para ti" draws from when someone
/// watched anime, since TMDB's recommendations for anime are weak. The title is found by AniList's search and accepted
/// only on an exact name match (English, romaji, native or a synonym) of the same kind within
/// <see cref="YearTolerance"/> years. Calls are spaced out (<see cref="MinInterval"/>) to stay under AniList's rate
/// limit (30 a minute), and answers are cached a week (no match too).
/// </summary>
public sealed class AniListClient
{
    /// <summary>How many recommendations are kept per title, best-rated first.</summary>
    public const int PerTitle = 12;

    /// <summary>How far a title's start year may be from the one asked for: Jellyfin's year can be a later release.</summary>
    public const int YearTolerance = 2;

    /// <summary>The least time between two AniList calls: under 30 a minute, the limit its API announces.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(2100);

    /// <summary>How long to hold off after AniList answers 429 (too many requests) before the one retry.</summary>
    public static readonly TimeSpan RateLimitPause = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long AniList is left alone after a call failed even after its retry: every later call gives up at once, so a
    /// long block or outage costs one pause, not one per anime seed.
    /// </summary>
    public static readonly TimeSpan BreakerPause = TimeSpan.FromMinutes(10);

    /// <summary>At most this many of a title's names are searched: each search costs a call of the per-minute budget.</summary>
    public const int MaxSearches = 2;

    private const string Query = """
        query ($search: String) {
          Page(perPage: 6) {
            media(search: $search, type: ANIME, isAdult: false) {
              title { romaji english native }
              synonyms
              format
              startDate { year }
              recommendations(sort: RATING_DESC, perPage: 25) {
                nodes {
                  rating
                  mediaRecommendation { title { romaji english native } format startDate { year } countryOfOrigin isAdult }
                }
              }
            }
          }
        }
        """;

    private readonly IAniListTransport _transport;
    private readonly TimeProvider _clock;
    private readonly TtlCache<IReadOnlyList<AniListTitle>> _cache;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private DateTimeOffset _openUntil = DateTimeOffset.MinValue;

    public AniListClient(IAniListTransport transport, TimeProvider clock)
    {
        _transport = transport;
        _clock = clock;
        _cache = new TtlCache<IReadOnlyList<AniListTitle>>(clock, TimeSpan.FromDays(7), capacity: 4_096);
    }

    /// <summary>
    /// The recommendations for the anime known by any of <paramref name="titles"/> (the first <see cref="MaxSearches"/>
    /// distinct ones searched in order until one matches),
    /// of the kind <paramref name="isSeries"/> and around <paramref name="year"/>: empty when AniList has no such title,
    /// null when AniList couldn't be asked (try another source).
    /// </summary>
    public async Task<IReadOnlyList<AniListTitle>?> RecommendationsAsync(IReadOnlyList<string?> titles, int? year, bool isSeries, CancellationToken cancellationToken)
    {
        var names = titles.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).DistinctBy(TmdbMatching.Normalize, StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return Array.Empty<AniListTitle>();
        }

        var key = (isSeries ? "tv|" : "movie|") + year + "|" + string.Join('|', names.Select(TmdbMatching.Normalize));
        if (_cache.TryGet(key, out var cached))
        {
            return cached;
        }

        foreach (var name in names.Take(MaxSearches))
        {
            string body;
            try
            {
                body = await PostSpacedAsync(name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _openUntil = _clock.GetUtcNow() + BreakerPause;
                return null;
            }

            if (Pick(Media(body), names, year, isSeries) is { } media)
            {
                var found = Recommendations(media);
                _cache.Set(key, found);
                return found;
            }
        }

        _cache.Set(key, Array.Empty<AniListTitle>());
        return Array.Empty<AniListTitle>();
    }

    /// <summary>The <c>Page.media</c> results of a search answer; empty for an unreadable one.</summary>
    public static IReadOnlyList<JsonObject> Media(string body)
    {
        try
        {
            return PortalJson.Objects(JsonNode.Parse(body)?["data"]?["Page"]?["media"]).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<JsonObject>();
        }
    }

    /// <summary>
    /// The search result that is the wanted title: one of its names (English, romaji, native, synonyms) equals one of
    /// <paramref name="names"/> once normalized, it is a film exactly when <paramref name="isSeries"/> is false, and its
    /// start year is within <see cref="YearTolerance"/> of <paramref name="year"/> when both are known.
    /// </summary>
    public static JsonObject? Pick(IEnumerable<JsonObject> media, IEnumerable<string> names, int? year, bool isSeries)
    {
        var wanted = names.Select(TmdbMatching.Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        return media.FirstOrDefault(m =>
            IsMovie(m) != isSeries
            && (year is not { } y || Year(m) is not { } start || Math.Abs(start - y) <= YearTolerance)
            && Names(m).Any(n => wanted.Contains(TmdbMatching.Normalize(n))));
    }

    /// <summary>
    /// A title's recommendations, best-rated first: Japanese, not adult, not a music video, voted up by at least one person, at most
    /// <see cref="PerTitle"/>.
    /// </summary>
    public static IReadOnlyList<AniListTitle> Recommendations(JsonObject media)
        => PortalJson.Objects(media["recommendations"]?["nodes"])
            .Where(n => PortalJson.Int(n["rating"]) is > 0)
            .Select(n => n["mediaRecommendation"] as JsonObject)
            .OfType<JsonObject>()
            .Where(r => PortalJson.Str(r["countryOfOrigin"]) == "JP" && r["isAdult"]?.GetValueKind() != JsonValueKind.True
                        && PortalJson.Str(r["format"]) is { } format && format != "MUSIC")
            .Select(r => new AniListTitle(
                PortalJson.NonBlank(r["title"]?["english"]),
                PortalJson.NonBlank(r["title"]?["romaji"]),
                PortalJson.NonBlank(r["title"]?["native"]),
                Year(r),
                IsMovie(r)))
            .Where(t => t.English is not null || t.Romaji is not null)
            .Take(PerTitle)
            .ToList();

    private static bool IsMovie(JsonObject media) => PortalJson.Str(media["format"]) == "MOVIE";

    private static int? Year(JsonObject media) => PortalJson.Int(media["startDate"]?["year"]);

    private static IEnumerable<string> Names(JsonObject media)
        => new[] { media["title"]?["english"], media["title"]?["romaji"], media["title"]?["native"] }
            .Select(PortalJson.NonBlank)
            .Concat((media["synonyms"] as JsonArray ?? new JsonArray()).Select(PortalJson.NonBlank))
            .OfType<string>();

    /// <summary>One search, at least <see cref="MinInterval"/> after the previous call.</summary>
    private async Task<string> PostSpacedAsync(string search, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Checked once the gate is ours: calls queued behind the one that failed give up too.
            if (_clock.GetUtcNow() < _openUntil)
            {
                throw new HttpRequestException("AniList is paused after a failure");
            }

            var wait = _next - _clock.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
            }

            var variables = new Dictionary<string, object?> { ["search"] = search };
            try
            {
                return await _transport.PostAsync(Query, variables, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                // Over the budget (another client on the same address, or a lower limit than announced): hold off, then
                // one retry; a second refusal goes to the caller, which falls back to TMDB.
                await Task.Delay(RateLimitPause, _clock, cancellationToken).ConfigureAwait(false);
                return await _transport.PostAsync(Query, variables, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _next = _clock.GetUtcNow() + MinInterval;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
