using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Metadata;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

public sealed class TmdbCacheFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "ptl-tmdb-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public async Task Answers_and_misses_survive_a_restart_through_the_cache_file()
    {
        var transport = new FakeTmdbTransport
        {
            Results = (_, text) => text == "Coco"
                ? new JsonArray(new JsonObject { ["id"] = 354912, ["title"] = "Coco", ["original_title"] = "Coco", ["release_date"] = "2017-10-27", ["overview"] = "Miguel" })
                : new JsonArray(),
        };
        var first = new TmdbClient(transport, "key", TimeProvider.System);
        var coco = new TitleQuery("Coco", null, 2017, IsSeries: false);
        var unknown = new TitleQuery("Nadie la conoce", null, 2020, IsSeries: false);
        Assert.Equal(354912, (await first.LookupAsync(coco, default))?.Id);
        Assert.Null(await first.LookupAsync(unknown, default));
        first.SaveCache(_path);

        var asked = transport.Requests.Count;
        var restarted = new TmdbClient(transport, "key", TimeProvider.System);
        restarted.LoadCache(_path);

        Assert.Equal("Miguel", (await restarted.LookupAsync(coco, default))?.Overview);
        Assert.Null(await restarted.LookupAsync(unknown, default));
        Assert.Equal(asked, transport.Requests.Count); // nothing asked of TMDB again
    }

    [Fact]
    public void A_missing_or_broken_file_starts_empty()
    {
        var client = new TmdbClient(new FakeTmdbTransport(), "key", TimeProvider.System);
        client.LoadCache(_path);
        File.WriteAllText(_path, "{not json");
        client.LoadCache(_path);
    }

    public void Dispose() => File.Delete(_path);
}
