using System.Net;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>How a live channel's check came out.</summary>
public enum LiveCheckOutcome
{
    /// <summary>Its playlist lists segments and its newest segment carries video.</summary>
    Works,

    /// <summary>It answered, but not with a picture: no segment, a finished list, no video, a server error.</summary>
    Fails,

    /// <summary>Its own playlist is missing (404/410). Counted like a failure: two in a row hide it.</summary>
    Gone,

    /// <summary>
    /// Nothing can be said about the channel: a time-out, a network error, every portal identity busy, a refusal (401,
    /// 403, 429). Trouble on this side looks like this, so it never counts against the channel.
    /// </summary>
    Unknown,
}

/// <summary>A live channel's check: how it came out, why, and its audio-video skew when a segment was read.</summary>
public sealed record LiveCheckResult(LiveCheckOutcome Outcome, string? Problem = null, double? Skew = null)
{
    /// <summary>Gets the start of the newest segment a working check read (for the live pictures); never stored.</summary>
    public byte[]? Segment { get; init; }

    /// <summary>A check that found the channel working.</summary>
    public static LiveCheckResult Working(double? skew) => new(LiveCheckOutcome.Works, null, skew);
}

/// <summary>What the start of a live segment holds: its tables, and whether video and audio packets follow.</summary>
public sealed record TsContent(bool HasTables, bool HasVideo, bool HasAudio);

/// <summary>
/// Checks one live channel as a player would (borrowed from the Pluto TV plugin's stream check): its playlist from the
/// address its "En vivo" file holds -- this server's own proxy, so the portal identities, signing and the IPTV account are
/// all used exactly as for a viewer -- then the media playlist, then the first part of the newest segment, whose MPEG-TS
/// tables must list a video stream with packets. Only what's needed is read (<see cref="SegmentBytes"/>).
/// </summary>
public sealed class LiveChecker
{
    /// <summary>How much of the newest segment is read.</summary>
    public const int SegmentBytes = 512 * 1024;

    // An IPTV panel starts a channel nobody watches when its playlist is asked for: ~20 s measured (2026-12-17).
    private static readonly TimeSpan PlaylistTimeout = TimeSpan.FromSeconds(40);

    private static readonly TimeSpan SegmentTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How many times an empty or ended list is asked for again.</summary>
    public const int Retries = 2;

    /// <summary>Gets or sets the wait before asking again (shorter in tests).</summary>
    public static TimeSpan RetryWait { get; set; } = TimeSpan.FromSeconds(3);

    private static bool Ended(string playlist) => playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);

    private readonly HttpClient _http;

    public LiveChecker(HttpClient http) => _http = http;

    /// <summary>Checks the channel whose playlist is <paramref name="playlist"/>. Never throws (but on cancellation).</summary>
    /// <param name="segmentBytes">How much of the newest segment to read: more for a feed whose picture is drawn from it.</param>
    public async Task<LiveCheckResult> CheckAsync(Uri playlist, CancellationToken cancellationToken, int segmentBytes = SegmentBytes)
    {
        try
        {
            var (first, firstFailure) = await GetTextAsync(playlist, cancellationToken, definite: true).ConfigureAwait(false);
            if (first is null)
            {
                return firstFailure!;
            }

            var media = first.Value;
            if (Variants(media.Text, media.Url).FirstOrDefault() is { } variant)
            {
                var (list, failure) = await GetTextAsync(variant, cancellationToken).ConfigureAwait(false);
                if (list is null)
                {
                    return failure!;
                }

                media = list.Value;
            }

            // An IPTV panel starting a channel answers first with a one-segment list marked as ended, then with the live
            // one (measured on production 2026-12-17): such a list, or an empty one, is asked for again before it counts.
            var segments = Segments(media.Text, media.Url);
            for (var again = 0; again < Retries && (segments.Count == 0 || Ended(media.Text)); again++)
            {
                await Task.Delay(RetryWait, cancellationToken).ConfigureAwait(false);
                var (list, failure) = await GetTextAsync(media.Url, cancellationToken).ConfigureAwait(false);
                if (list is null)
                {
                    return failure!;
                }

                media = list.Value;
                segments = Segments(media.Text, media.Url);
            }

            if (segments.Count == 0)
            {
                return new LiveCheckResult(LiveCheckOutcome.Fails, "la lista no tiene segmentos");
            }

            if (Ended(media.Text))
            {
                return new LiveCheckResult(LiveCheckOutcome.Fails, "la lista terminó (no es en vivo)");
            }

            var (bytes, segmentFailure) = await GetStartAsync(segments[^1], segmentBytes, cancellationToken).ConfigureAwait(false);
            if (bytes is null)
            {
                return segmentFailure!;
            }

            var content = Inspect(bytes);
            return !content.HasTables ? new LiveCheckResult(LiveCheckOutcome.Fails, "el segmento no es MPEG-TS")
                : !content.HasVideo ? new LiveCheckResult(LiveCheckOutcome.Fails, "el segmento no trae video")
                : LiveCheckResult.Working(TsAvSkew.Measure(bytes)) with { Segment = bytes };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new LiveCheckResult(LiveCheckOutcome.Unknown, ex is TaskCanceledException ? "no contestó a tiempo" : "error de red: " + ex.Message);
        }
    }

    /// <summary>
    /// How an HTTP status reads for the channel: refusals and busy say nothing, the rest fail; 404 and 410 are gone only
    /// for the channel's own playlist (<paramref name="definite"/>) -- a variant or a segment missing once is a lagging edge.
    /// </summary>
    public static LiveCheckResult FromStatus(HttpStatusCode status, bool definite = false)
        => status switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new LiveCheckResult(definite ? LiveCheckOutcome.Gone : LiveCheckOutcome.Fails, "no existe (" + (int)status + ")"),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                => new LiveCheckResult(LiveCheckOutcome.Unknown, "rechazado u ocupado (" + (int)status + ")"),
            HttpStatusCode.Conflict => new LiveCheckResult(LiveCheckOutcome.Unknown, "licencia en uso en otro lado (409)"),
            _ => new LiveCheckResult(LiveCheckOutcome.Fails, "respondió " + (int)status),
        };

    /// <summary>The variant playlists a master playlist lists, in its order; empty for a media playlist.</summary>
    public static IReadOnlyList<Uri> Variants(string text, Uri baseUrl)
    {
        var list = new List<Uri>();
        var next = false;
        foreach (var raw in Lines(text))
        {
            if (raw.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                next = true;
            }
            else if (next && !raw.StartsWith('#'))
            {
                if (Uri.TryCreate(baseUrl, raw, out var uri))
                {
                    list.Add(uri);
                }

                next = false;
            }
        }

        return list;
    }

    /// <summary>The segments a media playlist lists, oldest first.</summary>
    public static IReadOnlyList<Uri> Segments(string text, Uri baseUrl)
        => text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal)
            ? Array.Empty<Uri>()
            : Lines(text).Where(l => !l.StartsWith('#')).Select(l => Uri.TryCreate(baseUrl, l, out var uri) ? uri : null).OfType<Uri>().ToList();

    /// <summary>What the start of a segment holds: its PAT and PMT, and packets of the video and audio streams they name.</summary>
    public static TsContent Inspect(ReadOnlySpan<byte> segment)
    {
        const int size = 188;
        int pmt = -1, video = -1, audio = -1;
        bool hasVideo = false, hasAudio = false;
        for (var at = 0; at + size <= segment.Length; at += size)
        {
            var p = segment.Slice(at, size);
            if (p[0] != 0x47)
            {
                continue;
            }

            var pid = ((p[1] & 0x1f) << 8) | p[2];
            var start = (p[1] & 0x40) != 0;
            var adaptation = (p[3] >> 4) & 3;
            var payload = (adaptation & 2) != 0 ? 5 + p[4] : 4;
            if ((adaptation & 1) == 0 || payload >= size)
            {
                continue;
            }

            if (pid == 0 && start && pmt < 0)
            {
                pmt = TsTables.PmtPid(p, payload);
            }
            else if (pid == pmt && start && video < 0 && audio < 0)
            {
                (video, audio) = TsTables.Streams(p, payload);
            }
            else if (pid == video && video >= 0)
            {
                hasVideo = true;
            }
            else if (pid == audio && audio >= 0)
            {
                hasAudio = true;
            }

            if (hasVideo && hasAudio)
            {
                break;
            }
        }

        return new TsContent(pmt >= 0 && (video >= 0 || audio >= 0), hasVideo, hasAudio);
    }

    private static IEnumerable<string> Lines(string text)
        => text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    private async Task<((string Text, Uri Url)? Body, LiveCheckResult? Failure)> GetTextAsync(Uri url, CancellationToken cancellationToken, bool definite = false)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(PlaylistTimeout);
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, step.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, FromStatus(response.StatusCode, definite));
        }

        var text = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);
        return ((text, response.RequestMessage?.RequestUri ?? url), null);
    }

    private async Task<(byte[]? Bytes, LiveCheckResult? Failure)> GetStartAsync(Uri url, int size, CancellationToken cancellationToken)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(SegmentTimeout);
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, step.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, FromStatus(response.StatusCode));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(step.Token).ConfigureAwait(false);
        var buffer = new byte[size];
        var read = 0;
        int got;
        while (read < buffer.Length && (got = await stream.ReadAsync(buffer.AsMemory(read), step.Token).ConfigureAwait(false)) > 0)
        {
            read += got;
        }

        return read == 0 ? (null, new LiveCheckResult(LiveCheckOutcome.Fails, "el segmento llegó vacío")) : (buffer[..read], null);
    }
}
