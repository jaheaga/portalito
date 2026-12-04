using Jellyfin.Plugin.Portalito.Web;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public class HomeTitlesTests
{
    [Theory]
    [InlineData("/web/es_419-json.d35ca79fd24dd46990e9.chunk.js", true)]
    [InlineData("/web/en-us-json.45f09214281c189457b1.chunk.js", true)]
    [InlineData("/jellyfin/web/de-json.197d7f9a2769b47d7f9b.chunk.js", true)]
    [InlineData("/web/65126.1932a6d52e2f813f2205.chunk.js", false)]
    [InlineData("/web/main.jellyfin.bundle.js", false)]
    [InlineData("/Items/es-json.0a.chunk.js", false)]
    [InlineData(null, false)]
    public void Only_the_web_clients_language_files_are_touched(string? path, bool expected)
        => Assert.Equal(expected, HomeTitlesMiddleware.IsLanguageFile(path));

    [Fact]
    public void Recently_added_titles_become_the_library_name()
    {
        var script = """(self.webpackChunk=[]).push([[1],{9:function(e){e.exports=JSON.parse('{"Latest":"Lo último","LatestFromLibrary":"Agregado recientemente en {0}","LatestMedia":"x"}')}}]);""";

        var result = HomeTitlesMiddleware.Rewrite(script);

        Assert.Contains("\"LatestFromLibrary\":\"{0}\"", result, StringComparison.Ordinal);
        Assert.Contains("\"Latest\":\"Lo último\"", result, StringComparison.Ordinal);
        Assert.Equal("no strings here", HomeTitlesMiddleware.Rewrite("no strings here"));
    }

    [Fact]
    public void Para_ti_rows_get_bigger_cards_by_their_library_id()
    {
        var id = Guid.Parse("3e835dc6-059e-4667-4241-e2c81119071e");

        var css = HomeTitlesMiddleware.ForYouCss(new[] { id });

        Assert.Contains(".verticalSection:has(.sectionTitleContainer a[href*=\"3e835dc6059e46674241e2c81119071e\"]) .overflowBackdropCard{width:88vw}", css, StringComparison.Ordinal);
        Assert.Contains("@media (min-width:75em)", css, StringComparison.Ordinal);
        Assert.Empty(HomeTitlesMiddleware.ForYouCss(Array.Empty<Guid>()));
    }

    [Fact]
    public void The_css_is_added_after_the_admins_own_custom_css()
    {
        var json = HomeTitlesMiddleware.WithCustomCss("""{"LoginDisclaimer":null,"CustomCss":".mine{}","SplashscreenEnabled":false}""", "/*ptl*/");

        Assert.Contains("\"CustomCss\":\".mine{}/*ptl*/\"", json, StringComparison.Ordinal);
        Assert.Contains("\"SplashscreenEnabled\":false", json, StringComparison.Ordinal);
        Assert.Contains("/*ptl*/", HomeTitlesMiddleware.WithCustomCss("""{"SplashscreenEnabled":false}""", "/*ptl*/"), StringComparison.Ordinal);
        Assert.Equal("[]", HomeTitlesMiddleware.WithCustomCss("[]", "/*ptl*/"));
    }

    [Theory]
    [InlineData("/Branding/Css", true)]
    [InlineData("/Branding/Css.css", true)]
    [InlineData("/jellyfin/Branding/Configuration", false)]
    [InlineData("/Branding/Splashscreen", false)]
    public void Only_the_branding_css_paths_match(string path, bool expected)
        => Assert.Equal(expected, HomeTitlesMiddleware.IsBrandingCss(path));

    [Fact]
    public void Wholphin_view_options_reach_the_app_in_camel_case()
    {
        var served = """{"version":1,"rows":[{"type":"CustomEndpoint","title":"Para ti","viewOptions":{"HeightDp":200,"AspectRatio":"WIDE","ImageType":"THUMB"}},{"type":"NextUp","viewOptions":{"heightDp":128}}]}""";

        var fixedJson = HomeTitlesMiddleware.FixWholphinViewOptions(served);

        Assert.Contains("\"heightDp\":200", fixedJson, StringComparison.Ordinal);
        Assert.Contains("\"aspectRatio\":\"WIDE\"", fixedJson, StringComparison.Ordinal);
        Assert.Contains("\"title\":\"Para ti\"", fixedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("HeightDp", fixedJson, StringComparison.Ordinal);
        Assert.Equal("not json", HomeTitlesMiddleware.FixWholphinViewOptions("not json"));
        Assert.True(HomeTitlesMiddleware.IsWholphinHomeSettings("/wholphin/homesettings"));
        Assert.False(HomeTitlesMiddleware.IsWholphinHomeSettings("/wholphin/config/home"));
    }
}
