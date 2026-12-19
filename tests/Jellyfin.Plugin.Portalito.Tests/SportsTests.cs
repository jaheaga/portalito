using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Sports;
using Jint;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class SportsRulesTests
{
    private static SportsLeague League(string code, string show = SportsShow.Mine) => new() { Code = code, Name = "L " + code, Show = show };

    [Fact]
    public void Clean_tidies_names_lists_and_numbers()
    {
        var rules = new SportsRules
        {
            MaxPerDay = 99,
            HoursAhead = 1,
            Leagues = new[]
            {
                League(" Soccer/ESP.1 ") with
                {
                    Name = "  LaLiga ",
                    Channels = new[] { " ESPN ", "espn", "", "DSports" },
                    Teams = new[]
                    {
                        new SportsTeam { Id = "1", Name = " Uno ", Star = true },
                        new SportsTeam { Id = "1", Name = "Uno again" },
                        new SportsTeam { Name = "Colombia" },
                        new SportsTeam { Name = "colombia" },
                        new SportsTeam { Name = " " },
                    },
                    Sessions = new[] { "Race" },
                },
            },
        };

        var (clean, problems) = SportsRulesJson.Clean(rules);

        Assert.Empty(problems);
        Assert.Equal(20, clean.MaxPerDay);
        Assert.Equal(6, clean.HoursAhead);
        var league = Assert.Single(clean.Leagues);
        Assert.Equal("soccer/esp.1", league.Code);
        Assert.Equal("LaLiga", league.Name);
        Assert.Equal(new[] { "ESPN", "DSports" }, league.Channels);
        Assert.Equal(new[] { "Uno", "Colombia" }, league.Teams.Select(t => t.Name));
        Assert.True(league.Teams[0].Star);
        Assert.Empty(league.Sessions); // not a racing series
    }

    [Theory]
    [InlineData("soccer", "the code")]
    [InlineData("soccer/esp.1?x=1", "the code")]
    [InlineData("../soccer/esp.1", "the code")]
    public void Clean_refuses_a_code_that_isnt_one(string code, string expected)
    {
        var (_, problems) = SportsRulesJson.Clean(new SportsRules { Leagues = new[] { League(code) } });

        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Clean_names_every_problem()
    {
        var rules = new SportsRules
        {
            Leagues = new[]
            {
                League("soccer/esp.1"),
                League("soccer/esp.1"),
                League("soccer/col.1", SportsShow.MineAndFrom),
                League("soccer/eng.1", "some"),
                League("soccer/ita.1") with { Notify = "loud" },
                League("racing/f1", SportsShow.All),
                League("racing/moto") with { Sessions = new[] { "Warmup" } },
            },
        };

        var (clean, problems) = SportsRulesJson.Clean(rules);

        Assert.Contains(problems, p => p.Contains("twice", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("round", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unknown choice of matches", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unknown message choice", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("at least one session", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unknown session", StringComparison.Ordinal));
        Assert.Equal(6, clean.Leagues.Count);
    }

    [Fact]
    public void From_is_kept_only_for_mine_and_from()
    {
        var (clean, problems) = SportsRulesJson.Clean(new SportsRules
        {
            Leagues = new[]
            {
                League("soccer/col.1", SportsShow.MineAndFrom) with { From = "semifinals" },
                League("soccer/esp.1") with { From = "final" },
            },
        });

        Assert.Empty(problems);
        Assert.Equal("semifinals", clean.Leagues[0].From);
        Assert.Null(clean.Leagues[1].From);
    }

    [Fact]
    public void Another_version_is_refused()
    {
        var (_, problems) = SportsRulesJson.Clean(new SportsRules { Version = 2 });

        Assert.Contains(problems, p => p.Contains("version", StringComparison.Ordinal));
    }

    [Fact]
    public void Rules_read_back_as_written_and_nothing_or_junk_reads_as_none()
    {
        var rules = SportsRulesJson.Clean(new SportsRules
        {
            Leagues = new[] { League("racing/f1", SportsShow.All) with { Sessions = new[] { "Qual", "Race" }, NoDailyLimit = true } },
        }).Rules;

        var back = SportsRulesJson.Parse(SportsRulesJson.Write(rules))!;

        Assert.Equal(SportsRulesJson.Write(rules), SportsRulesJson.Write(back));
        Assert.Equal(new[] { "Qual", "Race" }, back.Leagues[0].Sessions);
        Assert.Null(SportsRulesJson.Parse(string.Empty));
        Assert.Null(SportsRulesJson.Parse("{not json"));
    }

    [Fact]
    public void The_plugin_ships_no_rules()
        => Assert.Equal(string.Empty, new Configuration.PluginConfiguration().SportsRules);
}

public sealed class SportsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "portalito-sports-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public void A_report_is_kept_with_when_it_came()
    {
        var store = new SportsStore(_dir, _clock);
        Assert.Null(store.Report());

        Assert.True(store.SaveReport(JsonNode.Parse("""{"Found": 4, "Published": [{"Title": "A vs. B"}]}""")));

        var report = new SportsStore(_dir, _clock).Report()!;
        Assert.Equal(4, report["Found"]!.GetValue<int>());
        Assert.Equal("A vs. B", report["Published"]![0]!["Title"]!.GetValue<string>());
        Assert.NotNull(report["Received"]);
    }

    [Fact]
    public void A_report_that_isnt_an_object_or_is_too_big_is_refused()
    {
        var store = new SportsStore(_dir, _clock);

        Assert.False(store.SaveReport(JsonNode.Parse("[1, 2]")));
        Assert.False(store.SaveReport(null));
        Assert.False(store.SaveReport(new JsonObject { ["Big"] = new string('x', SportsStore.MaxReportBytes) }));
        Assert.Null(store.Report());
    }

    [Fact]
    public void Skips_are_added_once_removed_and_forgotten_after_the_event()
    {
        var store = new SportsStore(_dir, _clock);
        var start = _clock.Now.AddHours(5);

        store.AddSkip("espn-esp.1-1", "A vs. B", start);
        store.AddSkip("espn-esp.1-1", "A vs. B", start);
        store.AddSkip("espn-f1-9", null, null);

        Assert.Equal(new[] { "espn-esp.1-1", "espn-f1-9" }, new SportsStore(_dir, _clock).Skips().Select(s => s.Key));

        _clock.Now = start + SportsStore.KeepSkip + TimeSpan.FromMinutes(1);
        Assert.Equal(new[] { "espn-f1-9" }, store.Skips().Select(s => s.Key));

        Assert.True(store.RemoveSkip("espn-f1-9"));
        Assert.False(store.RemoveSkip("espn-f1-9"));
        Assert.Empty(store.Skips());
    }
}

public class ResultsSourceTests
{
    private const string Teams = """
        {"sports":[{"leagues":[{"teams":[
          {"team":{"id":"20","displayName":"Zeta FC","shortDisplayName":"Zeta","logos":[{"href":"https://img.example/20.png"}],"color":"112233"}},
          {"team":{"id":"10","displayName":"Alfa FC","shortDisplayName":"Alfa"}},
          {"team":{"displayName":"No id"}}
        ]}]}]}
        """;

    // A match on the 19th at 01:30 UTC (18th, 20:30 at UTC-5), one on the 19th at 23:00 UTC (18:00 at UTC-5), and a race weekend.
    private const string Day19 = """
        {"leagues":[{"logos":[{"href":"https://img.example/league.png"}]}],
         "events":[
          {"id":"1","name":"Alfa at Zeta","date":"2026-12-19T01:30Z","season":{"slug":"regular-season"},
           "competitions":[{"date":"2026-12-19T01:30Z","competitors":[
             {"homeAway":"home","team":{"id":"20","displayName":"Zeta FC","shortDisplayName":"Zeta","logo":"https://img.example/20.png","color":"112233"}},
             {"homeAway":"away","team":{"id":"10","displayName":"Alfa FC","shortDisplayName":"Alfa"}}]}]},
          {"id":"2","name":"Beta at Alfa","date":"2026-12-19T23:00Z","season":{"slug":"playoffs---finals"},
           "competitions":[{"date":"2026-12-19T23:00Z","competitors":[
             {"homeAway":"home","team":{"id":"10","displayName":"Alfa FC"}},
             {"homeAway":"away","team":{"id":"30","displayName":"Beta FC"}}]}]},
          {"id":"3","name":"Sample Grand Prix","date":"2026-12-19T15:00Z",
           "competitions":[
             {"date":"2026-12-19T15:00Z","type":{"abbreviation":"Qual"},"competitors":[{"id":"a"},{"id":"b"},{"id":"c"}]},
             {"date":"2026-12-20T15:00Z","type":{"abbreviation":"Race"},"competitors":[{"id":"a"},{"id":"b"},{"id":"c"}]}]}
         ]}
        """;

    private sealed class Routes(Dictionary<string, string> answers) : HttpMessageHandler
    {
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.PathAndQuery;
            Asked.Add(url);
            return Task.FromResult(answers.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"events\":[]}") });
        }
    }

    [Fact]
    public void Teams_are_read_a_to_z_without_the_ones_missing_an_id()
    {
        using var doc = JsonDocument.Parse(Teams);

        var teams = ResultsSource.ParseTeams(doc.RootElement);

        Assert.Equal(new[] { "Alfa FC", "Zeta FC" }, teams.Select(t => t.Name));
        Assert.Equal(new SportsTeamInfo("20", "Zeta FC", "Zeta", "https://img.example/20.png", "112233"), teams[1]);
    }

    [Fact]
    public void Matches_have_both_sides_and_a_race_weekend_a_row_per_session()
    {
        using var doc = JsonDocument.Parse(Day19);

        var matches = ResultsSource.ParseMatches(doc.RootElement);

        Assert.Equal(4, matches.Count);
        Assert.Equal("Zeta FC", matches[0].Home!.Name);
        Assert.Equal("Alfa FC", matches[0].Away!.Name);
        Assert.Null(matches[0].Session);
        Assert.Equal("https://img.example/league.png", matches[0].LeagueLogo);
        Assert.Equal("playoffs---finals", matches[1].Stage);
        Assert.Equal(new[] { "Qual", "Race" }, matches.Skip(2).Select(m => m.Session));
        Assert.All(matches.Skip(2), m => Assert.Null(m.Home));
    }

    [Fact]
    public async Task A_days_matches_are_those_starting_that_day_in_the_events_time_and_kept_a_while()
    {
        var routes = new Routes(new() { ["/apis/site/v2/sports/soccer/col.1/scoreboard?dates=20261219"] = Day19 });
        var source = new ResultsSource(new HttpClient(routes), new ManualClock(DateTimeOffset.UtcNow));

        var day18 = await source.MatchesAsync("soccer/col.1", new DateOnly(2026, 12, 18), TimeSpan.FromHours(-5), CancellationToken.None);
        var day19 = await source.MatchesAsync("soccer/col.1", new DateOnly(2026, 12, 19), TimeSpan.FromHours(-5), CancellationToken.None);

        Assert.Equal(new[] { "1" }, day18.Select(m => m.Id));
        Assert.Equal(new[] { "Qual", null }, day19.Select(m => m.Session));
        Assert.Equal(new[] { "3", "2" }, day19.Select(m => m.Id));
        Assert.Equal(3, routes.Asked.Count); // the 18th, the 19th (once, kept), the 20th
    }

    [Fact]
    public async Task A_code_that_isnt_one_never_reaches_the_source()
    {
        var routes = new Routes(new());
        var source = new ResultsSource(new HttpClient(routes));

        await Assert.ThrowsAsync<ArgumentException>(() => source.TeamsAsync("soccer/../x", CancellationToken.None));
        Assert.Empty(routes.Asked);
    }
}

public class SportsPageTests
{
    private static readonly Lazy<string> Html = new(() =>
    {
        var page = ((Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin))).GetPages().Single(p => p.Name == "PortalitoDeportes");
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private static Engine Pure()
    {
        var block = Regex.Match(Html.Value, @"// <pure>(.*?)// </pure>", RegexOptions.Singleline);
        Assert.True(block.Success, "the page's script lost its <pure> block");
        return new Engine().Execute(block.Groups[1].Value);
    }

    private static string Eval(string js) => Pure().Evaluate(js).ToString();

    [Fact]
    public void The_family_reads_the_time_in_spanish()
    {
        Assert.Equal("Hoy 3:05 p. m.", Eval("PortalitoSports.whenText(0, 6, 15, 5)"));
        Assert.Equal("Mañana 12:00 p. m.", Eval("PortalitoSports.whenText(1, 0, 12, 0)"));
        Assert.Equal("Miércoles 12:30 a. m.", Eval("PortalitoSports.whenText(3, 3, 0, 30)"));
    }

    [Theory]
    [InlineData("ESPN 2 · HD", "ESPN 2")]
    [InlineData("WIN Sports+ COL HD", "WIN Sports+")]
    [InlineData("LA LIGA TV 4 Solo Eventos · FHD #2", "LA LIGA TV 4 Solo Eventos")]
    [InlineData("LA 1 HD", "LA 1")]
    [InlineData("DAZN F1", "DAZN F1")]
    public void A_channel_reads_without_copy_number_or_quality(string name, string expected)
        => Assert.Equal(expected, Eval($"PortalitoSports.channelLabel('{name}')"));

    [Fact]
    public void A_found_event_is_titled_for_the_family()
    {
        Assert.Equal("Zeta vs. Alfa", Eval("PortalitoSports.matchTitle({ Home: { Name: 'Zeta FC', Short: 'Zeta' }, Away: { Name: 'Alfa FC', Short: 'Alfa ' } }, 'Liga')"));
        Assert.Equal("F1: Sample Grand Prix", Eval("PortalitoSports.matchTitle({ Name: 'Sample Grand Prix', Session: 'Race' }, 'F1')"));
        Assert.Equal("F1 Clasificación: Sample Grand Prix", Eval("PortalitoSports.matchTitle({ Name: 'Sample Grand Prix', Session: 'Qual' }, 'F1')"));
        Assert.Equal("Big Card", Eval("PortalitoSports.matchTitle({ Name: 'Big Card' }, 'UFC')"));
    }

    [Fact]
    public void Leagues_move_up_and_down_and_stay_put_at_the_ends()
    {
        Assert.Equal("b,a,c", Eval("PortalitoSports.move(['a','b','c'], 1, -1).join()"));
        Assert.Equal("a,b,c", Eval("PortalitoSports.move(['a','b','c'], 0, -1).join()"));
        Assert.Equal("a,b,c", Eval("PortalitoSports.move(['a','b','c'], 2, 1).join()"));
    }

    [Fact]
    public void A_new_league_publishes_nothing_until_a_team_is_chosen_and_a_race_has_its_sessions()
    {
        Assert.Equal("mine|0|LaLiga", Eval("var l = PortalitoSports.newLeague('soccer/esp.1'); l.Show + '|' + l.Teams.length + '|' + l.Name"));
        Assert.Equal("Qual,Race", Eval("PortalitoSports.newLeague('racing/f1').Sessions.join()"));
        Assert.Equal("soccer/xyz.9", Eval("PortalitoSports.newLeague('soccer/xyz.9').Name"));
    }

    [Fact]
    public void A_folded_league_says_what_it_publishes()
    {
        Assert.Equal(
            "Matches of A, B; every match from the semi-finals on · ★ A; message for finals.",
            Eval("PortalitoSports.summary({ Code: 'soccer/col.1', On: true, Show: 'mine-and-from', From: 'semifinals', Notify: 'finals', Teams: [{ Name: 'A', Star: true }, { Name: 'B' }] })"));
        Assert.Equal("Qualifying, Race · outside the daily limit.", Eval("PortalitoSports.summary({ Code: 'racing/f1', On: true, Show: 'all', Notify: 'never', Teams: [], Sessions: ['Qual', 'Race'], NoDailyLimit: true })"));
        Assert.Equal("Off.", Eval("PortalitoSports.summary({ Code: 'soccer/esp.1', On: false })"));
    }

    [Fact]
    public void The_catalog_and_the_codes_agree_with_the_server()
    {
        var engine = Pure();
        var codes = engine.Evaluate("PortalitoSports.catalog.map(function (c) { return c[0]; }).join('\\n')").ToString().Split('\n');

        Assert.All(codes, c => Assert.True(SportsRulesJson.IsCode(c), c));
        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.Equal("true|false", Eval("PortalitoSports.isCode('soccer/esp.1') + '|' + PortalitoSports.isCode('soccer/../x')"));
        var rounds = engine.Evaluate("PortalitoSports.rounds.map(function (r) { return r[0]; }).join()").ToString();
        Assert.Equal(string.Join(",", SportsRulesJson.Rounds), rounds);
        var sessions = engine.Evaluate("PortalitoSports.sessions.map(function (r) { return r[0]; }).join()").ToString();
        Assert.Equal(string.Join(",", SportsRulesJson.RacingSessions), sessions);
    }

    [Fact]
    public void Enter_in_an_add_box_never_submits()
    {
        Assert.Contains("ev.key !== 'Enter'", Html.Value, StringComparison.Ordinal);
        Assert.Contains("ev.preventDefault();", Html.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", Html.Value, StringComparison.Ordinal);
    }
}
