using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Portal;

/// <summary>
/// Counts what the plugin asks of the portal and its CDN, by who asked, and writes the totals to the log once an hour
/// (<see cref="PortalMeterLog"/>). Before this nothing recorded it: how many play permissions a day, which feature
/// asks for them, how much each reads from the CDN -- so what to trim was decided by reading code. Counting never
/// throws and costs a dictionary update.
/// </summary>
public static class PortalMeter
{
    /// <summary>A call of the portal's API, by its path.</summary>
    public const string Api = "api";

    /// <summary>A play permission for a title (a VOD resolve), by the feature that asked.</summary>
    public const string Permit = "permit";

    /// <summary>Kilobytes of title files really read from the CDN (not the size of the range asked for), by reader.</summary>
    public const string CdnKb = "cdnKb";

    /// <summary>Requests to the CDN for title files, by reader.</summary>
    public const string CdnRequests = "cdnRequests";

    /// <summary>Title-file requests answered from the server's own disk (the video cache), by reader.</summary>
    public const string DiskRequests = "diskRequests";

    /// <summary>Library images, <c>disk</c> or <c>downloaded</c>.</summary>
    public const string Images = "images";

    private static readonly ConcurrentDictionary<(string Kind, string Key), long> Counts = new();
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>Who is asking, for the calls made from here on in this flow; null when nobody said.</summary>
    public static string? Feature => Current.Value;

    /// <summary>Names the feature asking, until the returned scope is disposed.</summary>
    public static IDisposable As(string feature)
    {
        var before = Current.Value;
        Current.Value = feature;
        return new Scope(before);
    }

    public static void Add(string kind, string? key, long amount = 1)
    {
        var name = string.IsNullOrEmpty(key) ? "other" : key;
        Counts.AddOrUpdate((kind, name), amount, (_, n) => n + amount);

        // The same, never reset, for /Portalito/Metrics (the hourly log line above starts over each hour).
        Metrics.PortalitoMetrics.Add(kind == CdnKb ? "portalito_portal_use_bytes_total" : "portalito_portal_use_total", amount, ("kind", kind == CdnKb ? "cdn" : kind), ("key", name));
    }

    /// <summary>Bytes of a title's file read from the CDN by <paramref name="reader"/> (kept as bytes, written as KB).</summary>
    public static void AddCdnBytes(string? reader, long bytes)
    {
        if (bytes > 0)
        {
            Add(CdnKb, reader, bytes);
        }
    }

    /// <summary>The reader a request for a title's file is, by what asks: a feature in this flow, else the caller's User-Agent.</summary>
    public static string Reader(string? userAgent)
        => Feature
            ?? (string.IsNullOrEmpty(userAgent) ? "other"
                : userAgent.StartsWith(IndexAgent, StringComparison.Ordinal) ? "index"
                : userAgent.StartsWith("Lavf", StringComparison.OrdinalIgnoreCase) ? "ffmpeg"
                : "app");

    /// <summary>The User-Agent the keyframe index reads a title's file with, so its reading is told from an app's.</summary>
    public const string IndexAgent = "Portalito-Index";

    /// <summary>The counts since the last call, by kind then key, and starts over. Bytes of <see cref="CdnKb"/> become KB.</summary>
    public static SortedDictionary<string, SortedDictionary<string, long>> Take()
    {
        var result = new SortedDictionary<string, SortedDictionary<string, long>>(StringComparer.Ordinal);
        foreach (var key in Counts.Keys.ToList())
        {
            if (Counts.TryRemove(key, out var count))
            {
                if (!result.TryGetValue(key.Kind, out var kind))
                {
                    result[key.Kind] = kind = new SortedDictionary<string, long>(StringComparer.Ordinal);
                }

                kind[key.Key] = key.Kind == CdnKb ? (count + 512) / 1024 : count;
            }
        }

        return result;
    }

    private sealed class Scope : IDisposable
    {
        private readonly string? _before;

        public Scope(string? before) => _before = before;

        public void Dispose() => Current.Value = _before;
    }
}

/// <summary>
/// Writes <see cref="PortalMeter"/>'s totals to the log every hour, and once more when the server stops: one line,
/// "Portal use: " and then JSON (kind, then key, then count).
/// </summary>
public sealed class PortalMeterLog : IHostedService, IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    private readonly ILogger<PortalMeterLog> _logger;
    private Timer? _timer;

    public PortalMeterLog(ILogger<PortalMeterLog> logger) => _logger = logger;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => Write(), null, Every, Every);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        Write();
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private void Write()
    {
        try
        {
            var counts = PortalMeter.Take();
            if (counts.Count > 0)
            {
                // ":l": written as it is, without the quotes the log puts around a text value (the daily check reads it as JSON).
                _logger.LogInformation("Portal use: {Counts:l}", JsonSerializer.Serialize(counts));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Portal use couldn't be written ({Reason})", ex.Message);
        }
    }
}
