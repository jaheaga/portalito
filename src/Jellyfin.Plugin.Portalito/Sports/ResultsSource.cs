using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.Portalito.Sports;

/// <summary>A team as the results source lists it.</summary>
public sealed record SportsTeamInfo(string Id, string Name, string? Short, string? Logo, string? Color);

/// <summary>A match (or one session of a race weekend) on a given day.</summary>
public sealed record SportsMatch
{
    public string Id { get; init; } = string.Empty;

    /// <summary>Gets the event's name ("Arsenal at Paris Saint-Germain", "Mexico City Grand Prix").</summary>
    public string Name { get; init; } = string.Empty;

    public DateTimeOffset Start { get; init; }

    /// <summary>Gets the round (<c>semifinals</c>, <c>playoffs---finals</c>), as the source names it.</summary>
    public string? Stage { get; init; }

    /// <summary>Gets a race weekend's session (<c>Qual</c>, <c>Race</c>); null for a match.</summary>
    public string? Session { get; init; }

    public SportsTeamInfo? Home { get; init; }

    public SportsTeamInfo? Away { get; init; }

    public string? LeagueLogo { get; init; }
}

/// <summary>
/// The public results source the operator's events script also reads (ESPN's site API, no key): a league's teams, for
/// choosing the followed ones, and a day's matches, for adding an event by hand. Kept in memory a while (teams a day,
/// matches ten minutes). Only the "Sports" page asks; when the source fails or changes, that page can't list teams or
/// matches, and nothing else is affected.
/// </summary>
public sealed class ResultsSource
{
    /// <summary>The source's address; the league code goes after it.</summary>
    public const string BaseUrl = "https://site.api.espn.com/apis/site/v2/sports/";

    private static readonly TimeSpan TeamsFor = TimeSpan.FromDays(1);
    private static readonly TimeSpan MatchesFor = TimeSpan.FromMinutes(10);
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, object Value)> _cache = new(StringComparer.Ordinal);

    public ResultsSource(HttpClient? http = null, TimeProvider? time = null)
    {
        _http = http ?? CreateClient();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>A client that takes gzip: the source compresses some answers even when asked not to.</summary>
    public static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        return client;
    }

    /// <summary>The league's teams, A to Z. Throws <see cref="ArgumentException"/> for a code that isn't one.</summary>
    public async Task<IReadOnlyList<SportsTeamInfo>> TeamsAsync(string code, CancellationToken cancellationToken)
    {
        if (!SportsRulesJson.IsCode(code))
        {
            throw new ArgumentException("Not a league code.", nameof(code));
        }

        return await Cached("teams|" + code, TeamsFor, async () =>
        {
            using var doc = await GetAsync(BaseUrl + code + "/teams", cancellationToken).ConfigureAwait(false);
            return ParseTeams(doc.RootElement);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The league's matches (a race weekend's sessions, one each) starting on <paramref name="day"/> in
    /// <paramref name="offset"/>'s time, soonest first.
    /// </summary>
    public async Task<IReadOnlyList<SportsMatch>> MatchesAsync(string code, DateOnly day, TimeSpan offset, CancellationToken cancellationToken)
    {
        if (!SportsRulesJson.IsCode(code))
        {
            throw new ArgumentException("Not a league code.", nameof(code));
        }

        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var to = from.AddDays(1);
        var found = new Dictionary<string, SportsMatch>(StringComparer.Ordinal);

        // The source's days are another time zone's: the day after holds this day's late matches.
        foreach (var sourceDay in new[] { day, day.AddDays(1) })
        {
            var stamp = sourceDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var matches = await Cached("matches|" + code + "|" + stamp, MatchesFor, async () =>
            {
                using var doc = await GetAsync(BaseUrl + code + "/scoreboard?dates=" + stamp, cancellationToken).ConfigureAwait(false);
                return ParseMatches(doc.RootElement);
            }).ConfigureAwait(false);
            foreach (var match in matches.Where(m => m.Start >= from && m.Start < to))
            {
                found[match.Id + "|" + match.Session] = match;
            }
        }

        return found.Values.OrderBy(m => m.Start).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The teams in a <c>/teams</c> answer.</summary>
    public static IReadOnlyList<SportsTeamInfo> ParseTeams(JsonElement root)
    {
        var teams = new List<SportsTeamInfo>();
        foreach (var sport in Array(root, "sports"))
        {
            foreach (var league in Array(sport, "leagues"))
            {
                foreach (var entry in Array(league, "teams"))
                {
                    if (entry.TryGetProperty("team", out var team) && Team(team) is { } info)
                    {
                        teams.Add(info);
                    }
                }
            }
        }

        return teams.DistinctBy(t => t.Id).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>The matches in a <c>/scoreboard</c> answer; a race weekend gives one per session.</summary>
    public static IReadOnlyList<SportsMatch> ParseMatches(JsonElement root)
    {
        var leagueLogo = Array(root, "leagues").SelectMany(l => Array(l, "logos")).Select(l => Text(l, "href")).FirstOrDefault(h => h is not null);
        var matches = new List<SportsMatch>();
        foreach (var ev in Array(root, "events"))
        {
            var id = Text(ev, "id");
            var name = Text(ev, "name") ?? string.Empty;
            if (id is null)
            {
                continue;
            }

            var stage = ev.TryGetProperty("season", out var season) ? Text(season, "slug") : null;
            foreach (var comp in Array(ev, "competitions"))
            {
                var session = comp.TryGetProperty("type", out var type) ? Text(type, "abbreviation") : null;
                var competitors = Array(comp, "competitors").ToList();
                var racing = competitors.Count != 2 || !competitors.All(c => c.TryGetProperty("homeAway", out _));
                if (!DateTimeOffset.TryParse(Text(comp, "date") ?? Text(ev, "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start))
                {
                    continue;
                }

                SportsTeamInfo? Side(string side) => competitors
                    .Where(c => Text(c, "homeAway") == side && c.TryGetProperty("team", out _))
                    .Select(c => Team(c.GetProperty("team")))
                    .FirstOrDefault();

                matches.Add(new SportsMatch
                {
                    Id = id,
                    Name = name,
                    Start = start,
                    Stage = stage,
                    Session = racing ? session : null,
                    Home = racing ? null : Side("home"),
                    Away = racing ? null : Side("away"),
                    LeagueLogo = leagueLogo,
                });

                if (!racing)
                {
                    break; // a match lists one competition
                }
            }
        }

        return matches;
    }

    private static SportsTeamInfo? Team(JsonElement team)
    {
        var id = Text(team, "id");
        var name = Text(team, "displayName") ?? Text(team, "name");
        if (id is null || name is null)
        {
            return null;
        }

        var logo = Text(team, "logo") ?? Array(team, "logos").Select(l => Text(l, "href")).FirstOrDefault(h => h is not null);
        return new SportsTeamInfo(id, name, Text(team, "shortDisplayName"), logo, Text(team, "color"));
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string? Text(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString() is { Length: > 0 } s ? s : null, JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private async Task<JsonDocument> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<T>> Cached<T>(string key, TimeSpan keep, Func<Task<IReadOnlyList<T>>> fetch)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < keep)
        {
            return (IReadOnlyList<T>)hit.Value;
        }

        var value = await fetch().ConfigureAwait(false);
        _cache[key] = (now, value);
        if (_cache.Count > 500)
        {
            foreach (var old in _cache.Where(kv => now - kv.Value.At > MatchesFor).Select(kv => kv.Key).ToList())
            {
                _cache.TryRemove(old, out _);
            }
        }

        return value;
    }
}
