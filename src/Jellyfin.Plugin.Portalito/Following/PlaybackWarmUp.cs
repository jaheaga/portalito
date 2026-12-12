using System.Collections.Concurrent;
using Jellyfin.Plugin.Portalito.Catalog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Asks the portal for a title before anyone presses play, and leaves the answer in the proxy's session cache
/// (<see cref="Proxy.PortalitoProxyService.SeedVod"/>). Starting a title waits on the portal -- a play call, measured at
/// over 20 s on a bad evening (2026-12-06, an LG waited 27 s) -- and people spend 10-25 s on a title's page before they
/// press play, so that wait can happen while they read. The file's first and last megabyte are read too, which gets the
/// CDN ready to serve what ffprobe and ffmpeg ask for first (<see cref="PrefetchBytes"/>). Used for the title (or a series' next episode) whose page is
/// opened and for the episode after the one starting (<see cref="WarmUpFilter"/>).
/// </summary>
/// <remarks>
/// Each title is warmed at most once per <see cref="Debounce"/> (a page loads an item several times, and a cached
/// session lasts longer than that), and at most <see cref="MaxRunning"/> at once, so browsing never floods the portal.
/// It never throws and never delays the request that triggered it.
/// </remarks>
public sealed class PlaybackWarmUp
{
    /// <summary>How long a title just warmed is left alone.</summary>
    internal static readonly TimeSpan Debounce = TimeSpan.FromMinutes(10);

    /// <summary>Warm-ups running at once; more are dropped (they're only a head start).</summary>
    internal const int MaxRunning = 2;

    // One portal resolve (two calls of up to 15 s each) plus the first bytes from the CDN.
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How much of the file's start and of its end is read from the CDN: what ffprobe and ffmpeg read first (the end is
    /// where they estimate a TS file's duration). A part of a file the CDN hadn't served yet took 1.7-5.9 s to start
    /// coming, the same part 0.08 s once it had (measured locally 2026-12-07).
    /// </summary>
    internal const long PrefetchBytes = 1024 * 1024;

    // Past this many remembered titles, those older than the debounce are swept.
    private const int SweepThreshold = 1000;

    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<PlaybackWarmUp> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _running = new(MaxRunning, MaxRunning);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _warmed = new(StringComparer.Ordinal);

    private readonly Cache.VodCacheStore? _vodCache;

    public PlaybackWarmUp(IPortalitoServicesProvider services, ILogger<PlaybackWarmUp> logger, TimeProvider? clock = null, Cache.VodCacheStore? vodCache = null)
    {
        _vodCache = vodCache;
        _services = services;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Starts warming one title in the background: <paramref name="contentId"/> and, for an episode, its series'
    /// <paramref name="seriesId"/> (empty for a movie). Returns the background work (tests), or null when it was skipped:
    /// warmed recently, or <see cref="MaxRunning"/> already running.
    /// </summary>
    public Task? Queue(string contentId, string seriesId)
    {
        // A title kept on disk with what the portal said about it starts from there: nothing to ask ahead.
        if (string.IsNullOrEmpty(contentId) || _vodCache?.Find(contentId) is { Container: not null })
        {
            return null;
        }

        var key = contentId + "|" + seriesId;
        var now = _clock.GetUtcNow();
        if (_warmed.TryGetValue(key, out var at) && now - at < Debounce)
        {
            return null;
        }

        if (!_running.Wait(0))
        {
            return null;
        }

        _warmed[key] = now;
        if (_warmed.Count > SweepThreshold)
        {
            foreach (var pair in _warmed)
            {
                if (now - pair.Value >= Debounce)
                {
                    _warmed.TryRemove(pair);
                }
            }
        }

        return Task.Run(() => WarmAsync(key, contentId, seriesId));
    }

    private async Task WarmAsync(string key, string contentId, string seriesId)
    {
        try
        {
            using var asking = Portal.PortalMeter.As("warm-up");
            using var timeout = new CancellationTokenSource(ResolveTimeout);
            var services = _services.Get();
            var stream = await services.Portal.ResolveVodAsync(contentId, seriesId, timeout.Token).ConfigureAwait(false);
            services.Proxy.SeedVod(contentId, seriesId, stream);

            var size = await PrefetchAsync(services, contentId, seriesId, $"bytes=0-{PrefetchBytes - 1}", timeout.Token).ConfigureAwait(false);
            if (size is > PrefetchBytes * 2)
            {
                await PrefetchAsync(services, contentId, seriesId, $"bytes={size - PrefetchBytes}-{size - 1}", timeout.Token).ConfigureAwait(false);
            }

            _logger.LogDebug("Warm-up: {Content} is ready to start", contentId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Only a head start: playback resolves it itself. Forgotten, so the next page open tries again.
            _warmed.TryRemove(key, out _);
            _logger.LogDebug("Warm-up: couldn't get {Content} ready ahead ({Reason})", contentId, ex.Message);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>
    /// Reads one range of the file through the proxy and drops it; returns the file's full size when the CDN says. Only
    /// a 206 answer is read, and never past <see cref="PrefetchBytes"/>: an edge that ignored the range (a 200 with the
    /// whole film) or an error page isn't downloaded.
    /// </summary>
    private static async Task<long?> PrefetchAsync(PortalitoServices services, string contentId, string seriesId, string range, CancellationToken cancellationToken)
    {
        using var response = await services.Proxy.OpenVodAsync(contentId, seriesId, HttpMethod.Get, range, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
        {
            return null;
        }

        // Only the CDN's cache of it matters.
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while (read < PrefetchBytes && (n = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, PrefetchBytes - read)), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }

            Portal.PortalMeter.AddCdnBytes("warm-up", read);
        }

        return response.Content.Headers.ContentRange?.Length;
    }

    /// <summary>
    /// The portal ids a library item plays: a mirrored .strm's (read from the file), or a Portalito channel movie or
    /// episode's (from its channel item id). Null for anything else -- live channels, IPTV titles, other libraries.
    /// </summary>
    internal static (string ContentId, string SeriesId)? PortalIds(MediaBrowser.Controller.Entities.BaseItem item, bool mirrored)
    {
        if (mirrored)
        {
            if (item.Path is not { } path || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                return FollowFiles.ParseStrm(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        // A channel's item (ChannelId set), checked directly: Video.SourceType asks Live TV whether it's recording.
        if (item.ChannelId.Equals(Guid.Empty)
            || !VodItemId.TryParse(item.ExternalId ?? string.Empty, out var id))
        {
            return null;
        }

        return id.Kind switch
        {
            VodItemKind.Movie => (id.Primary, string.Empty),
            VodItemKind.Episode => (id.Secondary!, id.Primary),
            _ => null,
        };
    }
}
