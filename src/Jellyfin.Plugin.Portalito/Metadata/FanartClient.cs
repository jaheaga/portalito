using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;

namespace Jellyfin.Plugin.Portalito.Metadata;

/// <summary>
/// A title's art from fanart.tv, each null when it has none: a poster, a landscape card made for 16:9 tiles (with the
/// title drawn in), a background without text, and a logo.
/// </summary>
public sealed record FanartArt(string? PosterUrl, string? ThumbUrl, string? BackgroundUrl, string? LogoUrl)
{
    public static readonly FanartArt None = new(null, null, null, null);
}

/// <summary>
/// fanart.tv (v3 API, a personal key): high-resolution art for the "Para ti" libraries -- 1000x1500 posters, 1000x562
/// landscape cards with the title as art, 1920x1080 backgrounds, HD logos. Movies are looked up by TMDB id, series by
/// TVDB id. Answers (a miss included) are cached a week; a failed request throws and isn't cached.
/// </summary>
public sealed class FanartClient
{
    private const string Base = "https://webservice.fanart.tv/v3/";

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private sealed record Shared(string Key, FanartClient Client);

    private static volatile Shared? _shared;

    /// <summary>The client for <paramref name="apiKey"/> (one per key, kept for its cache); null without a key.</summary>
    public static FanartClient? For(string? apiKey)
    {
        var key = apiKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            return null;
        }

        var shared = _shared;
        if (shared is null || shared.Key != key)
        {
            _shared = shared = new Shared(key, new FanartClient(SharedHttp, key, TimeProvider.System));
        }

        return shared.Client;
    }

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly TtlCache<FanartArt> _cache;

    public FanartClient(HttpClient http, string apiKey, TimeProvider clock)
    {
        _http = http;
        _apiKey = apiKey;
        _cache = new TtlCache<FanartArt>(clock, TimeSpan.FromDays(7), capacity: 4_096);
    }

    /// <summary>A movie's art, by its TMDB id.</summary>
    public Task<FanartArt> MovieAsync(int tmdbId, CancellationToken cancellationToken)
        => GetAsync("movies/" + tmdbId.ToString(CultureInfo.InvariantCulture), series: false, cancellationToken);

    /// <summary>A series' art, by its TVDB id.</summary>
    public Task<FanartArt> SeriesAsync(int tvdbId, CancellationToken cancellationToken)
        => GetAsync("tv/" + tvdbId.ToString(CultureInfo.InvariantCulture), series: true, cancellationToken);

    private async Task<FanartArt> GetAsync(string path, bool series, CancellationToken cancellationToken)
    {
        if (_cache.TryGet(path, out var cached))
        {
            return cached;
        }

        using var response = await _http.GetAsync(new Uri(Base + path + "?api_key=" + Uri.EscapeDataString(_apiKey)), cancellationToken).ConfigureAwait(false);
        var art = response.StatusCode == System.Net.HttpStatusCode.NotFound
            ? FanartArt.None
            : Pick(JsonNode.Parse(await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject, series);
        _cache.Set(path, art);
        return art;
    }

    /// <summary>
    /// Picks from a fanart.tv answer, most-liked first: a Spanish, else English, else text-free poster, landscape card and
    /// logo (in that order, so a card's title reads in Spanish when there is one), and a text-free background. An error
    /// answer ("Not found" comes back as 200) has none of the lists, so it picks nothing.
    /// </summary>
    public static FanartArt Pick(JsonObject? answer, bool series)
    {
        static string? Best(JsonNode? list, params string[] languages)
        {
            var ranked = PortalJson.Objects(list)
                .Select(i => (Url: PortalJson.NonBlank(i["url"]), Lang: PortalJson.Str(i["lang"]) ?? string.Empty, Likes: int.TryParse(PortalJson.Str(i["likes"]), NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : 0))
                .Where(i => i.Url is not null && i.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(i => i.Likes)
                .ToList();
            return languages.Select(lang => ranked.FirstOrDefault(i => i.Lang == lang).Url).FirstOrDefault(u => u is not null);
        }

        var text = new[] { "es", "en", "00", string.Empty };
        return new FanartArt(
            Best(answer?[series ? "tvposter" : "movieposter"], text),
            Best(answer?[series ? "tvthumb" : "moviethumb"], text),
            Best(answer?[series ? "showbackground" : "moviebackground"], string.Empty, "00", "en", "es"),
            Best(answer?[series ? "hdtvlogo" : "hdmovielogo"], text));
    }
}
