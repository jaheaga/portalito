using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Portalito.Sports;

/// <summary>
/// Which sports events an operator's events script publishes (<see cref="Configuration.PluginConfiguration.SportsRules"/>):
/// the leagues in priority order, each with the matches it wants. The plugin only keeps, checks and serves these; the
/// script finds the matches, their channels and publishes them (<c>POST /Portalito/Events</c>).
/// </summary>
public sealed record SportsRules
{
    /// <summary>The <see cref="Version"/> this plugin writes. A script that doesn't know a version uses its own rules.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Gets the format's version.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Gets the most events a day, starred teams' matches and <see cref="SportsLeague.NoDailyLimit"/> leagues apart.</summary>
    public int MaxPerDay { get; init; } = 3;

    /// <summary>Gets how many hours ahead the script looks.</summary>
    public int HoursAhead { get; init; } = 36;

    /// <summary>Gets the leagues, most important first: when the daily limit makes the script choose, the higher one wins.</summary>
    public IReadOnlyList<SportsLeague> Leagues { get; init; } = Array.Empty<SportsLeague>();
}

/// <summary>One league or competition and what of it is published.</summary>
public sealed record SportsLeague
{
    /// <summary>Gets the results source's code: <c>sport/league</c> (<c>soccer/esp.1</c>, <c>racing/f1</c>).</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Gets the name shown under the event's title ("LaLiga").</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the league is published at all.</summary>
    public bool On { get; init; } = true;

    /// <summary>Gets which matches: <c>all</c>, <c>mine</c> (only <see cref="Teams"/>), or <c>mine-and-from</c> (those, and every match from <see cref="From"/> on).</summary>
    public string Show { get; init; } = SportsShow.Mine;

    /// <summary>Gets the first round whose every match is published, for <see cref="SportsShow.MineAndFrom"/>.</summary>
    public string? From { get; init; }

    /// <summary>Gets the teams followed. A starred one's matches come first and don't count for the daily limit.</summary>
    public IReadOnlyList<SportsTeam> Teams { get; init; } = Array.Empty<SportsTeam>();

    /// <summary>Gets the channels to look for the match on, in order of preference (names as Jellyfin lists them, or their brand).</summary>
    public IReadOnlyList<string> Channels { get; init; } = Array.Empty<string>();

    /// <summary>Gets words a TV guide uses for this league, confirming a channel carries it.</summary>
    public IReadOnlyList<string> GuideWords { get; init; } = Array.Empty<string>();

    /// <summary>Gets parts of the names of event-only channels without a guide, tried by their signal near the start.</summary>
    public IReadOnlyList<string> SignalChannels { get; init; } = Array.Empty<string>();

    /// <summary>Gets when the owner is told by message: <c>never</c>, <c>stars</c>, <c>finals</c>, <c>always</c>.</summary>
    public string Notify { get; init; } = SportsNotify.Never;

    /// <summary>Gets the sessions published for a racing series (<c>FP1</c>, <c>FP2</c>, <c>FP3</c>, <c>SS</c>, <c>SR</c>, <c>Qual</c>, <c>Race</c>).</summary>
    public IReadOnlyList<string> Sessions { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether this league's matches don't count for <see cref="SportsRules.MaxPerDay"/> (a World Cup).</summary>
    public bool NoDailyLimit { get; init; }
}

/// <summary>A followed team: the results source's id, else matched by name (a national team).</summary>
public sealed record SportsTeam
{
    public string? Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the team is starred: always first, outside the daily limit.</summary>
    public bool Star { get; init; }

    public string? Logo { get; init; }
}

/// <summary>The values of <see cref="SportsLeague.Show"/>.</summary>
public static class SportsShow
{
    public const string All = "all";
    public const string Mine = "mine";
    public const string MineAndFrom = "mine-and-from";
    public static readonly IReadOnlyList<string> Values = new[] { All, Mine, MineAndFrom };
}

/// <summary>The values of <see cref="SportsLeague.Notify"/>.</summary>
public static class SportsNotify
{
    public const string Never = "never";
    public const string Stars = "stars";
    public const string Finals = "finals";
    public const string Always = "always";
    public static readonly IReadOnlyList<string> Values = new[] { Never, Stars, Finals, Always };
}

/// <summary>Reading, checking and writing <see cref="SportsRules"/>.</summary>
public static class SportsRulesJson
{
    /// <summary>The rounds of <see cref="SportsLeague.From"/>, earliest first (the results source's stage names).</summary>
    public static readonly IReadOnlyList<string> Rounds = new[] { "round-of-16", "quarterfinals", "semifinals", "final" };

    /// <summary>The racing sessions <see cref="SportsLeague.Sessions"/> may name.</summary>
    public static readonly IReadOnlyList<string> RacingSessions = new[] { "FP1", "FP2", "FP3", "SS", "SR", "Qual", "Race" };

    /// <summary>Most leagues kept: more is a mistake, and each costs the script a call or two every pass.</summary>
    public const int MaxLeagues = 40;

    private static readonly Regex CodePattern = new(@"^[a-z]+/[a-z0-9_.]+$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Whether <paramref name="code"/> reads as a results-source code (<c>sport/league</c>); it goes into a URL.</summary>
    public static bool IsCode(string? code) => code is { Length: > 2 and < 60 } && CodePattern.IsMatch(code);

    /// <summary>Whether <paramref name="code"/> is a racing series (sessions, not matches between teams).</summary>
    public static bool IsRacing(string code) => code.StartsWith("racing/", StringComparison.Ordinal);

    /// <summary>The saved rules, or null when none are saved or they don't read (the script then uses its own).</summary>
    public static SportsRules? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SportsRules>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The rules as saved.</summary>
    public static string Write(SportsRules rules) => JsonSerializer.Serialize(rules, Options);

    /// <summary>
    /// <paramref name="rules"/> tidied (names trimmed, empties and repeats dropped, numbers kept in range) and what's
    /// wrong with them: an unknown choice, a bad code, a league twice. Nothing is saved while there are problems.
    /// </summary>
    public static (SportsRules Rules, IReadOnlyList<string> Problems) Clean(SportsRules rules)
    {
        var problems = new List<string>();
        var leagues = new List<SportsLeague>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var league in rules.Leagues ?? Array.Empty<SportsLeague>())
        {
            if (league is null)
            {
                continue;
            }

            var code = (league.Code ?? string.Empty).Trim().ToLowerInvariant();
            var name = (league.Name ?? string.Empty).Trim();
            var label = name.Length > 0 ? name : code;
            if (!IsCode(code))
            {
                problems.Add($"\"{label}\": the code must read like soccer/esp.1 or racing/f1.");
                continue;
            }

            if (!seen.Add(code))
            {
                problems.Add($"\"{label}\" is in the list twice ({code}).");
                continue;
            }

            if (!SportsShow.Values.Contains(league.Show))
            {
                problems.Add($"\"{label}\": unknown choice of matches \"{league.Show}\".");
            }

            var from = string.IsNullOrWhiteSpace(league.From) ? null : league.From.Trim();
            if (league.Show == SportsShow.MineAndFrom && (from is null || !Rounds.Contains(from)))
            {
                problems.Add($"\"{label}\": choose the round from which every match is published.");
            }

            if (!SportsNotify.Values.Contains(league.Notify))
            {
                problems.Add($"\"{label}\": unknown message choice \"{league.Notify}\".");
            }

            var sessions = Distinct(league.Sessions);
            if (sessions.FirstOrDefault(s => !RacingSessions.Contains(s)) is { } badSession)
            {
                problems.Add($"\"{label}\": unknown session \"{badSession}\".");
            }

            if (IsRacing(code) && league.On && sessions.Count == 0)
            {
                problems.Add($"\"{label}\": choose at least one session.");
            }

            var teams = new List<SportsTeam>();
            foreach (var team in league.Teams ?? Array.Empty<SportsTeam>())
            {
                var teamName = (team?.Name ?? string.Empty).Trim();
                var id = string.IsNullOrWhiteSpace(team?.Id) ? null : team!.Id!.Trim();
                if (teamName.Length == 0 && id is null)
                {
                    continue;
                }

                if (teams.Any(t => (id is not null && t.Id == id) || (id is null && string.Equals(t.Name, teamName, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                teams.Add(new SportsTeam { Id = id, Name = teamName, Star = team!.Star, Logo = string.IsNullOrWhiteSpace(team.Logo) ? null : team.Logo.Trim() });
            }

            leagues.Add(league with
            {
                Code = code,
                Name = name.Length > 0 ? name : code,
                From = league.Show == SportsShow.MineAndFrom ? from : null,
                Teams = teams,
                Channels = Distinct(league.Channels),
                GuideWords = Distinct(league.GuideWords),
                SignalChannels = Distinct(league.SignalChannels),
                Sessions = IsRacing(code) ? sessions : Array.Empty<string>(),
            });
        }

        if (leagues.Count > MaxLeagues)
        {
            problems.Add($"At most {MaxLeagues} leagues.");
        }

        if (rules.Version != SportsRules.CurrentVersion)
        {
            problems.Add($"This plugin writes version {SportsRules.CurrentVersion} of the rules, not {rules.Version}.");
        }

        var clean = rules with
        {
            Version = SportsRules.CurrentVersion,
            MaxPerDay = Math.Clamp(rules.MaxPerDay, 0, 20),
            HoursAhead = Math.Clamp(rules.HoursAhead, 6, 72),
            Leagues = leagues,
        };
        return (clean, problems);
    }

    private static List<string> Distinct(IReadOnlyList<string>? values)
        => (values ?? Array.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
