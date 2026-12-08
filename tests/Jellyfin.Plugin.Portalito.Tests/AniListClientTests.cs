using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Recent;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class AniListClientTests
{
    // A clock ten seconds further on at every reading: the client never has to wait between calls.
    private sealed class TickingClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now = _now.AddSeconds(10);
    }

    private sealed class FakeAniList : IAniListTransport
    {
        public List<string> Searches { get; } = new();

        public Func<string, string> Body { get; set; } = _ => "{}";

        public Task<string> PostAsync(string query, IReadOnlyDictionary<string, object?> variables, CancellationToken cancellationToken)
        {
            var search = (string)variables["search"]!;
            Searches.Add(search);
            return Task.FromResult(Body(search));
        }
    }

    private static JsonObject Rec(string english, string format, int year, string country = "JP", int rating = 10, bool adult = false)
        => new()
        {
            ["rating"] = rating,
            ["mediaRecommendation"] = new JsonObject
            {
                ["title"] = new JsonObject { ["english"] = english, ["romaji"] = english + " (romaji)", ["native"] = "N" },
                ["format"] = format,
                ["startDate"] = new JsonObject { ["year"] = year },
                ["countryOfOrigin"] = country,
                ["isAdult"] = adult,
            },
        };

    private static JsonObject Media(string english, string romaji, string format, int year, params JsonObject[] recs)
        => new()
        {
            ["title"] = new JsonObject { ["english"] = english, ["romaji"] = romaji, ["native"] = "進撃の巨人" },
            ["synonyms"] = new JsonArray("AoT"),
            ["format"] = format,
            ["startDate"] = new JsonObject { ["year"] = year },
            ["recommendations"] = new JsonObject { ["nodes"] = new JsonArray(recs.Select(r => (JsonNode)r).ToArray()) },
        };

    private static string Answer(params JsonObject[] media)
        => new JsonObject { ["data"] = new JsonObject { ["Page"] = new JsonObject { ["media"] = new JsonArray(media.Select(m => (JsonNode)m).ToArray()) } } }.ToJsonString();

    [Fact]
    public void The_title_is_picked_by_an_exact_name_of_the_same_kind_near_the_year()
    {
        var media = AniListClient.Media(Answer(
            Media("Attack on Titan", "Shingeki no Kyojin", "MOVIE", 2013),     // a film: wrong kind
            Media("Attack on Titan", "Shingeki no Kyojin", "TV", 2003),        // too early
            Media("Attack on Titan", "Shingeki no Kyojin", "TV", 2013)));

        Assert.Same(media[2], AniListClient.Pick(media, new[] { "Shingeki no Kyojin" }, 2014, isSeries: true));
        Assert.Same(media[2], AniListClient.Pick(media, new[] { "進撃の巨人" }, 2013, isSeries: true));
        Assert.Same(media[2], AniListClient.Pick(media, new[] { "aot" }, 2013, isSeries: true)); // a synonym
        Assert.Null(AniListClient.Pick(media, new[] { "Ataque a los titanes" }, 2013, isSeries: true));
    }

    [Fact]
    public void Recommendations_keep_japanese_safe_upvoted_ones_in_order()
    {
        var media = Media("A", "A", "TV", 2020,
            Rec("Frieren", "TV", 2023),
            Rec("Donghua", "ONA", 2021, country: "CN"),
            Rec("Adult", "TV", 2010, adult: true),
            Rec("Disliked", "TV", 2015, rating: 0),
            Rec("Your Name", "MOVIE", 2016),
            Rec("A music video", "MUSIC", 2018));

        var titles = AniListClient.Recommendations(media);

        Assert.Equal(new[] { "Frieren", "Your Name" }, titles.Select(t => t.English));
        Assert.False(titles[0].IsMovie);
        Assert.True(titles[1].IsMovie);
        Assert.Equal(2016, titles[1].Year);
    }

    [Fact]
    public async Task Answers_are_cached_a_no_match_too_and_a_failure_is_not()
    {
        var transport = new FakeAniList { Body = s => s == "Shingeki no Kyojin" ? Answer(Media("Attack on Titan", "Shingeki no Kyojin", "TV", 2013, Rec("Vinland Saga", "TV", 2019))) : Answer() };
        var client = new AniListClient(transport, new TickingClock());

        var first = await client.RecommendationsAsync(new[] { "Ataque a los titanes", "Shingeki no Kyojin" }, 2013, isSeries: true, CancellationToken.None);
        var again = await client.RecommendationsAsync(new[] { "Ataque a los titanes", "Shingeki no Kyojin" }, 2013, isSeries: true, CancellationToken.None);
        Assert.Equal("Vinland Saga", Assert.Single(first!).English);
        Assert.Same(first, again);
        Assert.Equal(new[] { "Ataque a los titanes", "Shingeki no Kyojin" }, transport.Searches);

        Assert.Empty((await client.RecommendationsAsync(new[] { "Nada" }, null, isSeries: true, CancellationToken.None))!);
        Assert.Empty((await client.RecommendationsAsync(new[] { "Nada" }, null, isSeries: true, CancellationToken.None))!);
        Assert.Equal(3, transport.Searches.Count);

        // A failure isn't cached, and pauses AniList: the next titles give up at once instead of failing one by one.
        transport.Body = _ => throw new HttpRequestException("503");
        Assert.Null(await client.RecommendationsAsync(new[] { "Otra" }, null, isSeries: true, CancellationToken.None));
        Assert.Null(await client.RecommendationsAsync(new[] { "Otra" }, null, isSeries: true, CancellationToken.None));
        Assert.Null(await client.RecommendationsAsync(new[] { "Una más" }, null, isSeries: true, CancellationToken.None));
        Assert.Equal(4, transport.Searches.Count);
    }

    [Fact]
    public async Task Only_the_first_two_names_are_searched()
    {
        var transport = new FakeAniList { Body = _ => Answer() };
        var client = new AniListClient(transport, new TickingClock());

        await client.RecommendationsAsync(new[] { "One", "one", "Two", "Three" }, null, isSeries: true, CancellationToken.None);

        Assert.Equal(new[] { "One", "Two" }, transport.Searches);
    }

    [Theory]
    [InlineData("Animation|Action", "JP", true)]
    [InlineData("Animation", "US", false)]   // western animation
    [InlineData("Drama", "JP", false)]       // live-action Japanese
    [InlineData("Animation", "CN|JP", true)]
    public void A_seed_is_anime_when_tmdb_says_japanese_animation(string genres, string countries, bool anime)
        => Assert.Equal(anime, RecentPlanner.IsAnime(genres.Split('|'), countries.Split('|')));
}
