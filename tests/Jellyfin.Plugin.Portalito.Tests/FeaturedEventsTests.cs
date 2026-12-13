using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Web;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class FeaturedEventsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ptl-events-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private static FeaturedEvent Final(string users = "") => new()
    {
        Id = "final",
        Title = "Final: Santa Fe vs. Bucaramanga",
        Channel = "Canal Deportes HD",
        Start = new DateTimeOffset(2026, 12, 16, 19, 30, 0, FeaturedEvents.DefaultOffset),
        End = new DateTimeOffset(2026, 12, 16, 21, 45, 0, FeaturedEvents.DefaultOffset),
        Users = users.Split(',', StringSplitOptions.RemoveEmptyEntries),
    };

    // ---- times ----

    [Fact]
    public void A_time_without_an_offset_is_colombias_and_one_with_an_offset_keeps_it()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 19, 30, 0, TimeSpan.FromHours(-5)), FeaturedEvents.ParseTime("2026-12-16 19:30"));
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 30, 0, TimeSpan.Zero), FeaturedEvents.ParseTime("2026-12-17T00:30:00Z"));
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 19, 30, 0, TimeSpan.FromHours(-5)), FeaturedEvents.ParseTime("2026-12-16T19:30:00-05:00"));
        Assert.Null(FeaturedEvents.ParseTime("mañana"));
        Assert.Null(FeaturedEvents.ParseTime("2026-12-16")); // a day alone is no time
        Assert.Null(FeaturedEvents.ParseTime(null));
    }

    [Fact]
    public void An_event_shows_from_its_lead_before_the_start_until_the_end()
    {
        Assert.Equal(12 * 60, FeaturedEvents.DefaultLeadMinutes); // from the morning of an evening match
        var final = Final() with { LeadMinutes = 30 };

        Assert.False(final.ShownAt(final.Start.AddMinutes(-31)));
        Assert.True(final.ShownAt(final.Start.AddMinutes(-30)));
        Assert.True(final.ShownAt(final.End.AddSeconds(-1)));
        Assert.False(final.ShownAt(final.End));
        Assert.True((final with { LeadMinutes = 0 }).ShownAt(final.Start));
        Assert.False((final with { LeadMinutes = 0 }).ShownAt(final.Start.AddSeconds(-1)));
    }

    [Fact]
    public void An_event_is_for_everyone_or_only_the_users_it_names()
    {
        Assert.True(Final().IsFor("cualquiera"));
        Assert.True(Final("ana, beto").IsFor("BETO"));
        Assert.False(Final("ana,beto").IsFor("carla"));
    }

    [Fact]
    public void An_event_without_a_user_list_is_for_everyone()
        => Assert.True((Final() with { Users = null! }).IsFor("ana"));

    [Fact]
    public void Two_events_showing_on_one_channel_count_as_the_one_on_now_else_the_soonest()
    {
        var channel = Guid.NewGuid();
        var ida = Final() with { Id = "ida", ChannelItemId = channel };
        var vuelta = Final() with { Id = "vuelta", ChannelItemId = channel, Start = ida.End.AddMinutes(-10), End = ida.End.AddHours(2) };
        var other = Final() with { Id = "otro", ChannelItemId = Guid.NewGuid() };

        // The next one's lead has begun while the first is still on: the first counts, once.
        Assert.Equal(new[] { "ida", "otro" }, FeaturedEvents.OnePerChannel(new[] { vuelta, ida, other }, ida.End.AddMinutes(-20)).Select(e => e.Id));

        // Both started: the latest to start.
        Assert.Equal(new[] { "vuelta" }, FeaturedEvents.OnePerChannel(new[] { vuelta, ida }, ida.End.AddMinutes(-5)).Select(e => e.Id));

        // Neither started: the soonest.
        Assert.Equal(new[] { "ida" }, FeaturedEvents.OnePerChannel(new[] { vuelta, ida }, ida.Start.AddMinutes(-20)).Select(e => e.Id));
    }

    [Fact]
    public void An_events_id_is_its_titles_slug_and_its_local_start()
        => Assert.Equal("final-santa-fe-vs-bucaramanga-20261216-1930", FeaturedEvents.MakeId("Final: Santa Fe vs. Bucaramanga", Final().Start.ToUniversalTime()));

    // ---- the store ----

    [Fact]
    public void Events_survive_their_file_and_a_bad_file_reads_as_none()
    {
        var store = new FeaturedEvents(_dir);
        store.Put(Final() with { Subtitle = "Vuelta" });
        store.Put(Final() with { Id = "otro", Start = Final().Start.AddDays(-1) });

        var again = new FeaturedEvents(_dir);
        Assert.Equal(new[] { "otro", "final" }, again.All.Select(e => e.Id)); // soonest first
        Assert.Equal("Vuelta", again.Get("final")!.Subtitle);
        Assert.Equal(Final().Start, again.Get("final")!.Start);

        File.WriteAllText(Path.Combine(_dir, "eventos.json"), "{ not json");
        Assert.Empty(new FeaturedEvents(_dir).All);
    }

    [Fact]
    public void Putting_an_event_with_the_same_id_replaces_it_and_removing_returns_it()
    {
        var store = new FeaturedEvents(_dir);
        store.Put(Final());
        store.Put(Final() with { Title = "Otra" });
        Assert.Equal("Otra", Assert.Single(store.All).Title);

        Assert.True(store.Update("final", e => e with { Applied = true })!.Applied);
        Assert.Null(store.Update("nada", e => e));
        Assert.NotNull(store.Remove("final"));
        Assert.Null(store.Remove("final"));
        Assert.Empty(store.All);
    }

    [Fact]
    public void Shown_keeps_the_events_of_the_moment_for_that_user()
    {
        var store = new FeaturedEvents(_dir);
        store.Put(Final() with { ChannelItemId = Guid.NewGuid() });
        store.Put(Final("ana") with { Id = "solo-ana", ChannelItemId = Guid.NewGuid() });
        store.Put(Final() with { Id = "manana", Start = Final().Start.AddDays(1), End = Final().End.AddDays(1), ChannelItemId = Guid.NewGuid() });

        var during = Final().Start.AddMinutes(10);
        Assert.Equal(new[] { "final", "solo-ana" }, store.Shown(during, "ana").Select(e => e.Id).OrderBy(i => i));
        Assert.Equal(new[] { "final" }, store.Shown(during, "beto").Select(e => e.Id));
        Assert.Empty(store.Shown(Final().End, "ana"));
    }

    [Fact]
    public void Before_its_start_an_event_shows_its_upcoming_picture_and_from_then_the_live_one()
    {
        var store = new FeaturedEvents(_dir);
        var final = Final() with { Image = "vivo.jpg", ImageSoon = "proximo.jpg" };

        Assert.Equal(Path.Combine(store.ImageFolder, "proximo.jpg"), store.ImagePathAt(final, final.Start.AddMinutes(-1)));
        Assert.Equal(Path.Combine(store.ImageFolder, "vivo.jpg"), store.ImagePathAt(final, final.Start));
        Assert.Equal(Path.Combine(store.ImageFolder, "vivo.jpg"), store.ImagePathAt(final with { ImageSoon = null }, final.Start.AddHours(-2)));
        Assert.Equal(2, store.ImagePaths(final).Count);
        Assert.False(final.LiveAt(final.Start.AddSeconds(-1)));
        Assert.True(final.LiveAt(final.Start));
    }

    [Fact]
    public void An_events_picture_path_stays_inside_its_folder()
    {
        var store = new FeaturedEvents(_dir);

        Assert.Equal(Path.Combine(store.ImageFolder, "x.jpg"), store.ImagePath(Final() with { Image = "../../x.jpg" }));
        Assert.Null(store.ImagePath(Final()));
    }

    // ---- the picture ----

    [Fact]
    public void A_pages_picture_is_its_og_image_made_absolute_and_generic_ones_are_skipped()
    {
        var page = new Uri("https://example.com/noticias/final-123");

        Assert.Equal(
            "https://cdn.example.com/cms/final.jpg?w=1280",
            EventPictures.OgImage("<head><meta property=\"og:image\" content=\"https://cdn.example.com/cms/final.jpg?w=1280\"/></head>", page));
        Assert.Equal("https://example.com/img/foto.jpg", EventPictures.OgImage("<meta content='/img/foto.jpg' name='twitter:image'>", page));
        Assert.Null(EventPictures.OgImage("<meta property=\"og:image\" content=\"https://files.example.com/img/match.png?w=1280\">", page));
        Assert.Null(EventPictures.OgImage("<meta property=\"og:title\" content=\"Final\">", page));
    }

    [Theory]
    [InlineData("https://cdn.example.com/a.jpg?w=1280", "https://cdn.example.com/a.jpg?w=1920&r=16_9")]
    [InlineData("https://cdn.example.com/a.jpg?w=1280&r=4_3", "https://cdn.example.com/a.jpg?w=1920&r=4_3")]
    [InlineData("https://cdn.example.com/a.jpg", "https://cdn.example.com/a.jpg")]
    public void A_resizable_picture_is_asked_for_larger(string url, string larger)
        => Assert.Equal(larger, EventPictures.Larger(url));

    [Fact]
    public void An_event_card_is_a_full_hd_picture_with_or_without_art()
    {
        static byte[] Square(SKColor color)
        {
            using var bitmap = new SKBitmap(64, 64);
            bitmap.Erase(color);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        foreach (var jpeg in new[]
                 {
                     CollageRenderer.RenderEvent(null, null, Square(SKColors.Red), Square(SKColors.Green), Square(SKColors.Blue), Square(SKColors.White), "Miércoles 7:30 p. m.", CollageRenderer.ParseColor("#cc0000"), CollageRenderer.ParseColor("ffd700")),
                     CollageRenderer.RenderEvent(Square(SKColors.Gray), null, null, null, null, null, null),
                     CollageRenderer.RenderEvent(null, null, null, null, null, null, null),
                     CollageRenderer.RenderEvent(new byte[] { 1, 2, 3 }, new byte[] { 4 }, null, null, null, null, "x"), // undecodable art is left out
                     CollageRenderer.RenderEvent(Square(SKColors.Gray), null, null, null, null, null, "Hoy 6:30 p. m.", live: false), // before it starts
                 })
        {
            using var decoded = SKBitmap.Decode(jpeg);
            Assert.Equal(1920, decoded.Width);
            Assert.Equal(1080, decoded.Height);
        }

        Assert.Null(CollageRenderer.ParseColor("not a color"));
    }

    [Fact]
    public void The_notice_names_the_event_and_where_to_find_it()
        => Assert.Equal("En vivo: Final: Santa Fe vs. Bucaramanga · Vuelta · está en Destacados", EventClock.Notice(Final() with { Subtitle = "Vuelta" }));

    // ---- where it shows ----

    [Fact]
    public void Wholphins_destacados_asks_for_the_events_and_para_ti_doesnt()
    {
        var rows = JsonNode.Parse(WholphinHome.Build(new[] { new HomeLibrary(Guid.NewGuid(), HomeRowKind.ForYou) }, featured: true))!["rows"]!.AsArray();

        string? Events(JsonNode row) => row["query"]?.AsArray().FirstOrDefault(q => q!["key"]!.GetValue<string>() == "events")?["value"]?.GetValue<string>();
        Assert.Equal("true", Events(rows[0]!));
        Assert.Null(Events(rows.First(r => r!["title"]?.GetValue<string>() != "Destacados" && r!["endpoint"]?.GetValue<string>() == "Portalito/ForYou")!));
    }
}
