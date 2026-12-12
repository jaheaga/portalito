using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.Portalito.Catalog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// The keyframe indexes of portal titles (<see cref="TsKeyframeIndex"/>), one file each under
/// <c>portalito/keyframes</c>, built on request in the background. A title is read once, in
/// <see cref="Parts"/> byte ranges at a time through the plugin's own VOD relay (one connection to the CDN gives about
/// 2.5 MB/s; 24 at once read a 350 MB episode in 7 s and a 1.4 GB movie in about 30 s, measured 2026-12-09), keeping
/// only the packet headers. At most <see cref="AtOnce"/> titles are read at a time; a title that failed isn't tried
/// again for <see cref="RetryAfter"/>.
/// </summary>
public sealed class KeyframeIndexes
{
    /// <summary>How many byte ranges of one title are read at once.</summary>
    public const int Parts = 24;

    /// <summary>How many titles are indexed at once.</summary>
    public const int AtOnce = 1;

    /// <summary>How long a title whose index failed waits before it is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    private readonly string _root;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<KeyframeIndexes> _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots = new(AtOnce);
    private readonly ConcurrentDictionary<string, Lazy<Task>> _building = new(StringComparer.Ordinal);

    /// <summary>How many titles may wait for their index at once; more are dropped (asked again on their next open).</summary>
    public const int MaxWaiting = 8;

    /// <summary>How long one title's index may take in all.</summary>
    public static readonly TimeSpan BuildDeadline = TimeSpan.FromMinutes(8);

    /// <summary>How long a range may go without a byte before the index is given up.</summary>
    public static readonly TimeSpan ReadStall = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, DateTime> _failed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TsKeyframeIndex> _loaded = new(StringComparer.Ordinal);

    public KeyframeIndexes(string root, IPortalitoServicesProvider services, ILogger<KeyframeIndexes> logger, HttpClient? http = null)
    {
        _root = root;
        _services = services;
        _logger = logger;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        if (http is null)
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(Portal.PortalMeter.IndexAgent + "/1");
        }
    }

    /// <summary>The title's index when it is built (from memory or its file); null otherwise.</summary>
    public TsKeyframeIndex? Get(string contentId)
    {
        if (!VodItemId.IsSafePart(contentId))
        {
            return null;
        }

        if (_loaded.TryGetValue(contentId, out var held))
        {
            return held;
        }

        var file = FileOf(contentId);
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<TsKeyframeIndex>(File.ReadAllText(file)) is { Usable: true } index)
            {
                return _loaded[contentId] = index;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Keyframes: couldn't read {File} ({Reason})", file, ex.Message);
        }

        return null;
    }

    /// <summary>Starts building the title's index in the background unless it is built, being built, or failed lately.</summary>
    public void Ensure(string contentId, string seriesId)
    {
        if (!VodItemId.IsSafePart(contentId) || Get(contentId) is not null
            || (_failed.TryGetValue(contentId, out var at) && DateTime.UtcNow - at < RetryAfter))
        {
            return;
        }

        if (_building.Count >= MaxWaiting)
        {
            return;
        }

        // Added before it starts (a Lazy runs once), and removed only by itself once done.
        var entry = new Lazy<Task>(() => Task.Run(async () =>
        {
            try
            {
                await BuildAsync(contentId, seriesId).ConfigureAwait(false);
            }
            finally
            {
                _building.TryRemove(contentId, out _);
            }
        }));
        if (_building.TryAdd(contentId, entry))
        {
            _ = entry.Value;
        }
    }

    /// <summary>Forgets the title's index (its file changed): the next <see cref="Ensure"/> builds it again.</summary>
    public void Drop(string contentId)
    {
        _loaded.TryRemove(contentId, out _);
        try
        {
            File.Delete(FileOf(contentId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Keyframes: couldn't delete the index of {Content} ({Reason})", contentId, ex.Message);
        }
    }

    /// <summary>The length of the title's file as the relay serves it now; null when it can't say (within 10 s).</summary>
    public async Task<long?> CurrentSizeAsync(string contentId, string seriesId, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, _services.Get().Signer.PlayUrl(contentId, seriesId)), timeout.Token).ConfigureAwait(false);
            return head.IsSuccessStatusCode ? head.Content.Headers.ContentLength : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or Portal.PortalException)
        {
            return null;
        }
    }

    private async Task BuildAsync(string contentId, string seriesId)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(BuildDeadline);
        try
        {
            if (Get(contentId) is not null)
            {
                return; // built while this one waited its turn
            }

            var url = _services.Get().Signer.PlayUrl(contentId, seriesId);
            using var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), deadline.Token).ConfigureAwait(false);
            if (!head.IsSuccessStatusCode || head.Content.Headers.ContentLength is not { } size || size < 188 * 1000)
            {
                throw new IOException($"the title's file answered {(int)head.StatusCode} with no usable length");
            }

            // Ranges on packet boundaries; the first one (with the tables) is read on its own, before the rest.
            var packets = size / 188;
            var step = ((packets / Parts) + 1) * 188;
            var scanner = new TsKeyframeScanner();
            await ReadAsync(url, 0, Math.Min(size, step) - 1, scanner, deadline.Token).ConfigureAwait(false);
            if (!scanner.HasTables)
            {
                throw new IOException("no PAT/PMT in the file's first part");
            }

            var ranges = Enumerable.Range(1, Parts).Select(i => (Start: i * step, End: Math.Min(size, (i + 1) * step) - 1)).Where(r => r.Start <= r.End).ToList();
            var scanners = ranges.Select(_ => scanner.ForRange()).ToList();
            await Task.WhenAll(ranges.Select((r, i) => ReadAsync(url, r.Start, r.End, scanners[i], deadline.Token))).ConfigureAwait(false);
            var index = scanner.Build(size, scanners);
            if (index is not { Usable: true })
            {
                throw new IOException("no keyframes found");
            }

            Directory.CreateDirectory(_root);
            File.WriteAllText(FileOf(contentId), JsonSerializer.Serialize(index));
            _loaded[contentId] = index;
            _logger.LogInformation(
                "Keyframes: {Content} indexed, {Count} keyframes in {Size:0} MB read in {Seconds:0.0} s",
                contentId,
                index.Offsets.Count,
                size / 1e6,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _failed[contentId] = DateTime.UtcNow;
            _logger.LogWarning("Keyframes: couldn't index {Content} ({Reason}); trying again in {Minutes:0} min", contentId, ex.Message, RetryAfter.TotalMinutes);
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task ReadAsync(string url, long start, long end, TsKeyframeScanner scanner, CancellationToken deadline)
    {
        // Every read must bring a byte within ReadStall, and the whole build ends at its deadline.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        stall.CancelAfter(ReadStall);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
        {
            throw new IOException($"a range of the file answered {(int)response.StatusCode}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        var buffer = new byte[188 * 4096];
        var filled = 0;
        var at = start;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(filled), stall.Token).ConfigureAwait(false)) > 0)
        {
            stall.CancelAfter(ReadStall);
            filled += read;
            var whole = filled - (filled % 188);
            scanner.Feed(buffer.AsSpan(0, whole), at);
            at += whole;
            Array.Copy(buffer, whole, buffer, 0, filled - whole);
            filled -= whole;
        }

        if (at + filled != end + 1)
        {
            throw new IOException($"a range of the file ended at {at + filled} of {end + 1}");
        }
    }

    private string FileOf(string contentId) => Path.Combine(_root, contentId + ".json");
}
