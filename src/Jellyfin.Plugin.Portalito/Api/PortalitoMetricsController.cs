using System.Text;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Metrics;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// <c>GET /Portalito/Metrics</c>: the plugin's state in Prometheus' text format, for an administrator's API key (a
/// Prometheus scrape sends it as <c>Authorization: MediaBrowser Token="…"</c>). The counters come from
/// <see cref="PortalitoMetrics"/>; the gauges are read here from what the plugin already keeps -- the live channels'
/// checks (<see cref="LiveCheckStore"/>, as <c>Portalito/Live/Checks</c> shows them) and the portal identities in use.
/// Nothing is asked of the portal.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Portalito/Metrics")]
public class PortalitoMetricsController : ControllerBase
{
    private readonly LiveCheckStore _checks;
    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;

    public PortalitoMetricsController(LiveCheckStore checks, IApplicationPaths paths, IPortalitoServicesProvider services)
    {
        _checks = checks;
        _paths = paths;
        _services = services;
    }

    [HttpGet]
    [Produces("text/plain")]
    public ContentResult Get()
    {
        var text = new StringBuilder();
        PortalitoMetrics.WriteGauge(text, "portalito_info", new[] { (1.0, new[] { ("version", typeof(Plugin).Assembly.GetName().Version?.ToString() ?? string.Empty) }) });

        var config = Plugin.Instance?.Configuration;
        var checks = _checks.All;
        var mains = new HashSet<string>(StringComparer.Ordinal);
        if (config is not null)
        {
            try
            {
                var listed = PortalitoLiveController.CachedChannels(Recent.RecentLibraries.LiveRoot(config, _paths.DataPath));
                mains = LiveThumbs.MainFeeds(listed, config.LiveThumbChannels, checks).Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // No libraries to read: no channel is marked as a main feed.
            }
        }

        (string, string)[] Channel(string code, LiveCheckEntry e)
            => new[] { ("code", code), ("name", e.Name), ("folder", e.Folder), ("main", mains.Contains(code) ? "true" : "false") };

        PortalitoMetrics.WriteGauge(text, "portalito_live_channel_failures", checks.Select(p => ((double)p.Value.Failures, Channel(p.Key, p.Value))));
        PortalitoMetrics.WriteGauge(text, "portalito_live_channel_hidden", checks.Select(p => (p.Value.Hidden ? 1.0 : 0.0, Channel(p.Key, p.Value))));
        PortalitoMetrics.WriteGauge(text, "portalito_live_channel_checked_timestamp_seconds", checks.Where(p => p.Value.Checked is not null).Select(p => ((double)p.Value.Checked!.Value.ToUnixTimeSeconds(), Channel(p.Key, p.Value))));
        PortalitoMetrics.WriteGauge(text, "portalito_live_channels", new[]
        {
            ((double)checks.Count(p => !p.Value.Hidden && p.Value.Failures == 0), new[] { ("state", "works") }),
            ((double)checks.Count(p => !p.Value.Hidden && p.Value.Failures > 0), new[] { ("state", "failing") }),
            ((double)checks.Count(p => p.Value.Hidden), new[] { ("state", "hidden") }),
        });
        if (_checks.PortalRound is { } round)
        {
            PortalitoMetrics.WriteGauge(text, "portalito_live_portal_round_timestamp_seconds", round.ToUnixTimeSeconds());
        }

        try
        {
            var proxy = _services.Get().Proxy;
            PortalitoMetrics.WriteGauge(text, "portalito_live_identities", new[]
            {
                ((double)proxy.LiveIdentityCount, new[] { ("state", "total") }),
                ((double)proxy.LiveHolders().Count, new[] { ("state", "in_use") }),
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Not configured (PortalException) or anything else: no identities, but the rest of the scrape still answers.
        }

        PortalitoMetrics.WriteCounters(text);
        return Content(text.ToString(), "text/plain; version=0.0.4; charset=utf-8", Encoding.UTF8);
    }
}
