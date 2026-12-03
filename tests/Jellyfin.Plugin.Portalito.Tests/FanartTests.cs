using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Metadata;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class FanartTests
{
    private static JsonObject Answer(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void Picks_spanish_then_english_then_text_free_most_liked_first()
    {
        var art = FanartClient.Pick(Answer("""
            {"moviethumb":[{"url":"https://a/en-low.jpg","lang":"en","likes":"1"},{"url":"https://a/en-top.jpg","lang":"en","likes":"9"},{"url":"https://a/pl.jpg","lang":"pl","likes":"20"}],
             "movieposter":[{"url":"https://a/en.jpg","lang":"en","likes":"30"},{"url":"https://a/es.jpg","lang":"es","likes":"2"}],
             "moviebackground":[{"url":"https://a/bg-en.jpg","lang":"en","likes":"9"},{"url":"https://a/bg.jpg","lang":"","likes":"3"}],
             "hdmovielogo":[{"url":"https://a/logo.png","lang":"en","likes":"5"}]}
            """), series: false);

        Assert.Equal("https://a/en-top.jpg", art.ThumbUrl);
        Assert.Equal("https://a/es.jpg", art.PosterUrl);
        Assert.Equal("https://a/bg.jpg", art.BackgroundUrl);
        Assert.Equal("https://a/logo.png", art.LogoUrl);
    }

    [Fact]
    public void Series_read_their_own_lists_and_an_error_answer_picks_nothing()
    {
        var art = FanartClient.Pick(Answer("""{"tvthumb":[{"url":"https://a/t.jpg","lang":"en","likes":"1"}],"moviethumb":[{"url":"https://a/m.jpg","lang":"en","likes":"1"}]}"""), series: true);
        Assert.Equal("https://a/t.jpg", art.ThumbUrl);

        Assert.Equal(FanartArt.None, FanartClient.Pick(Answer("""{"status":"error","error message":"Not found"}"""), series: false));
        Assert.Null(FanartClient.Pick(Answer("""{"moviethumb":[{"url":"http://insecure/x.jpg","lang":"en","likes":"1"}]}"""), series: false).ThumbUrl);
    }

    [Theory]
    [InlineData("https://image.tmdb.org/t/p/w342/abc.jpg", "https://image.tmdb.org/t/p/w780/abc.jpg")]
    [InlineData("https://image.tmdb.org/t/p/w1280/abc.jpg", "https://image.tmdb.org/t/p/original/abc.jpg")]
    [InlineData("https://portal.example/poster.jpg", "https://portal.example/poster.jpg")]
    [InlineData(null, null)]
    public void Tmdb_images_go_up_to_their_larger_sizes(string? url, string? expected)
        => Assert.Equal(expected, TmdbClient.Hd(url));

    [Fact]
    public void Image_widths_are_read_from_jpeg_and_png_headers()
    {
        // A JPEG: SOI, an APP0 segment, then SOF0 with height 562 and width 1000.
        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0x32, 0x03, 0xE8, 0x03, 0x01, 0x22, 0x00 };
        Assert.Equal(1000, ImageProbe.Width(jpeg));

        var png = new byte[24];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }.CopyTo(png, 0);
        png[18] = 0x01; png[19] = 0xF4; // 500
        Assert.Equal(500, ImageProbe.Width(png));

        Assert.Null(ImageProbe.Width(new byte[] { 1, 2, 3, 4 }));
    }
}
