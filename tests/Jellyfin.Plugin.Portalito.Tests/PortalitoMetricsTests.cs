using System.Net;
using System.Text;
using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Metrics;
using Jellyfin.Plugin.Portalito.Portal;
using Xunit;

namespace Jellyfin.Plugin.Portalito.Tests;

// The counters are shared by the whole process and other tests count too: each test uses its own names or keys and
// compares before and after, never clears.
public sealed class PortalitoMetricsTests
{

    [Fact]
    public void Label_values_are_escaped_as_the_text_format_asks()
    {
        Assert.Equal("{name=\"a \\\"b\\\" \\\\ c\\nd\"}", PortalitoMetrics.Labels(new[] { ("name", "a \"b\" \\ c\nd") }));
        Assert.Equal(string.Empty, PortalitoMetrics.Labels(Array.Empty<(string, string)>()));
    }

    [Fact]
    public void Counters_add_up_and_are_written_once_per_name_with_their_type()
    {
        PortalitoMetrics.Count("portalito_test_total", ("to", "backup"));
        PortalitoMetrics.Count("portalito_test_total", ("to", "backup"));
        PortalitoMetrics.Add("portalito_test_total", 0.5, ("to", "own"));
        var text = new StringBuilder();
        PortalitoMetrics.WriteCounters(text);
        Assert.Contains("# TYPE portalito_test_total counter\nportalito_test_total{to=\"backup\"} 2\nportalito_test_total{to=\"own\"} 0.5\n", text.ToString(), StringComparison.Ordinal);
        Assert.Single(text.ToString().Split('\n'), l => l == "# TYPE portalito_test_total counter");
    }

    [Fact]
    public void The_portal_meter_keeps_a_total_that_its_hourly_log_line_does_not_reset()
    {
        // Take() isn't called here (it would steal the counts PortalMeterTests reads): the hourly reset can't touch a
        // total that lives elsewhere, which is what's checked.
        const string Key = "metrics-test-feature";
        PortalMeter.Add(PortalMeter.Permit, Key);
        PortalMeter.Add(PortalMeter.Permit, Key);
        PortalMeter.AddCdnBytes(Key, 2048);
        Assert.Equal(2, PortalitoMetrics.Get("portalito_portal_use_total", ("kind", PortalMeter.Permit), ("key", Key)));
        Assert.Equal(2048, PortalitoMetrics.Get("portalito_portal_use_bytes_total", ("kind", "cdn"), ("key", Key)));
    }

    [Fact]
    public void Every_live_activity_entry_is_counted_by_kind()
    {
        var problems = PortalitoMetrics.Get("portalito_live_activity_total", ("kind", "problem"));
        LiveActivity.Add(LiveActivityKind.Problem, "x1", "segmento fallido");
        LiveActivity.Add(LiveActivityKind.Problem, "x2", "segmento fallido");
        Assert.True(PortalitoMetrics.Get("portalito_live_activity_total", ("kind", "problem")) >= problems + 2);
    }
}

public sealed class SubtitleWaitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "portalito-subwait-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private sealed class Slow(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n\n00:00.000 --> 00:01.000\nhola\n") };
        }
    }

    [Fact]
    public async Task A_slow_subtitle_is_left_out_of_this_start_and_saved_for_the_next()
    {
        var cache = new SubtitleFileCache(_dir, new HttpClient(new Slow(TimeSpan.FromMilliseconds(1500))));
        var files = new[] { new SubtitleFile("spa", "https://subs.example/es.vtt", "vtt") };

        var started = System.Diagnostics.Stopwatch.StartNew();
        var now = await cache.LocalCopiesWithinAsync(files, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.Empty(now);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1), $"waited {started.Elapsed}");

        // The download carried on in the background: a moment later the file is on disk and the next start has it at once.
        for (var i = 0; i < 50 && !(Directory.Exists(_dir) && Directory.EnumerateFiles(_dir, "*.vtt").Any()); i++)
        {
            await Task.Delay(100);
        }

        var next = await cache.LocalCopiesWithinAsync(files, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.Single(next);
        Assert.StartsWith(_dir, next[0].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_quick_subtitle_is_waited_for()
    {
        var cache = new SubtitleFileCache(_dir, new HttpClient(new Slow(TimeSpan.FromMilliseconds(20))));
        var files = new[] { new SubtitleFile("eng", "https://subs.example/en.vtt", "vtt") };
        Assert.Single(await cache.LocalCopiesWithinAsync(files, TimeSpan.FromSeconds(3), CancellationToken.None));
    }
}
