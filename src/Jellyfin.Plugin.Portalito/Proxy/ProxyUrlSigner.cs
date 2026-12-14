using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Creates and verifies the signed URLs of the plugin's anonymous proxy endpoints. ffmpeg cannot send a Jellyfin API
/// key, so the endpoints are <c>[AllowAnonymous]</c> and each URL carries an expiry and an HMAC over its parameters;
/// without this, anyone on the LAN could use Jellyfin as an open relay for the portal account.
/// </summary>
public sealed class ProxyUrlSigner
{
    private readonly byte[] _secret;
    private readonly string _baseUrl;
    private readonly TimeProvider _clock;

    public ProxyUrlSigner(string secret, string baseUrl, TimeProvider clock)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw new ArgumentException("The proxy signing secret is empty.", nameof(secret));
        }

        _secret = Encoding.UTF8.GetBytes(secret);
        _baseUrl = baseUrl.TrimEnd('/');
        _clock = clock;
    }

    /// <summary>Gets the base URL every proxy URL starts with (what ffmpeg must be able to reach).</summary>
    public string BaseUrl => _baseUrl;

    public string LivePlaylistUrl(string channel, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/live/{Uri.EscapeDataString(channel)}.m3u8?e={e}&s={Sign("live", e, channel)}";
    }

    public string SegmentUrl(string channel, string upstreamUrl, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/seg.ts?c={Uri.EscapeDataString(channel)}&u={Uri.EscapeDataString(upstreamUrl)}"
               + $"&e={e}&s={Sign("seg", e, channel, upstreamUrl)}";
    }

    public string VodUrl(string contentId, string seriesId, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        var series = string.IsNullOrEmpty(seriesId) ? string.Empty : $"series={Uri.EscapeDataString(seriesId)}&";
        return $"{_baseUrl}/Portalito/vod/{Uri.EscapeDataString(contentId)}?{series}e={e}&s={Sign("vod", e, contentId, seriesId)}";
    }

    /// <summary>
    /// A signed URL for a stream on the IPTV (Xtream) source. The URL carries only the stream kind, id and container
    /// extension -- never the IPTV username/password, which the proxy adds server-side when it builds the real upstream
    /// URL. <paramref name="kind"/> is <c>movie</c>, <c>series</c> or <c>live</c>.
    /// </summary>
    public string XtreamUrl(string kind, string id, string ext, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/xvod/{Uri.EscapeDataString(id)}.{Uri.EscapeDataString(ext)}?k={Uri.EscapeDataString(kind)}&e={e}&s={Sign("xvod", e, kind, id, ext)}";
    }

    public bool VerifyXtream(string kind, string id, string ext, long expiry, string? signature)
        => Verify(signature, expiry, "xvod", kind, id, ext);

    /// <summary>
    /// A signed URL for an Xtream live channel's HLS playlist (the proxy fetches the account's <c>/live/.../{id}.m3u8</c>,
    /// rewrites its segments to <see cref="XtreamSegmentUrl"/> and serves the result). Like <see cref="LivePlaylistUrl"/>
    /// but for the IPTV source, which has no portal channel code -- only the Xtream stream id.
    /// </summary>
    public string XtreamLivePlaylistUrl(string id, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/xlive/{Uri.EscapeDataString(id)}.m3u8?e={e}&s={Sign("xlive", e, id)}";
    }

    public bool VerifyXtreamLivePlaylist(string id, long expiry, string? signature)
        => Verify(signature, expiry, "xlive", id);

    /// <summary>
    /// A signed URL for one segment of an Xtream live playlist. The real segment URL (from the account's playlist) is
    /// carried in <c>u</c> and signed; the proxy fetches it with the plugin's CDN User-Agent (no portal Content-Auth --
    /// an Xtream segment URL carries its own credentials). The ".ts" path suffix keeps ffmpeg's HLS demuxer happy.
    /// </summary>
    public string XtreamSegmentUrl(string upstreamUrl, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/xseg.ts?u={Uri.EscapeDataString(upstreamUrl)}&e={e}&s={Sign("xseg", e, upstreamUrl)}";
    }

    public bool VerifyXtreamSegment(string upstreamUrl, long expiry, string? signature)
        => Verify(signature, expiry, "xseg", upstreamUrl);

    /// <summary>
    /// A VOD URL that never expires, for the "Siguiendo" library's <c>.strm</c> files: Jellyfin reads a .strm's URL when it
    /// plays the episode, maybe months after the file was written, so it can't carry an expiry. It still carries an HMAC
    /// over its ids (a different kind than <see cref="VodUrl"/>, so neither can stand in for the other), and rotating
    /// the signing secret revokes every one of them -- the next sync rewrites the files.
    /// </summary>
    public string PlayUrl(string contentId, string seriesId)
    {
        var series = string.IsNullOrEmpty(seriesId) ? string.Empty : $"series={Uri.EscapeDataString(seriesId)}&";
        return $"{_baseUrl}/Portalito/play/{Uri.EscapeDataString(contentId)}?{series}s={Sign("play", 0, contentId, seriesId)}";
    }

    public bool VerifyPlay(string contentId, string seriesId, string? signature)
        => VerifyMac(signature, "play", 0, contentId, seriesId);

    /// <summary>
    /// A title's own HLS playlist cut on its keyframes (<see cref="Catalog.TsKeyframeIndex"/>), for an app that plays it
    /// directly: at <paramref name="publicBase"/>, the address the app reaches this server at (not the loopback the rest
    /// uses), which its parts' addresses are built on too, so it is signed with the ids. Never expires (an app may keep
    /// it as long as it plays), like <see cref="PlayUrl"/>.
    /// </summary>
    public string VodHlsUrl(string publicBase, string contentId, string seriesId)
    {
        var series = string.IsNullOrEmpty(seriesId) ? string.Empty : $"series={Uri.EscapeDataString(seriesId)}&";
        return $"{publicBase}/Portalito/vodhls/{Uri.EscapeDataString(contentId)}.m3u8?{series}b={Uri.EscapeDataString(publicBase)}&s={Sign("vodhls", 0, contentId, seriesId, publicBase)}";
    }

    public bool VerifyVodHls(string contentId, string seriesId, string publicBase, string? signature)
        => VerifyMac(signature, "vodhls", 0, contentId, seriesId, publicBase);

    /// <summary>
    /// The title's file for the parts of <see cref="VodHlsUrl"/>'s playlist (byte ranges of it), at
    /// <paramref name="publicBase"/>. The ".ts" in the path is what HLS players expect of a part.
    /// </summary>
    public string VodPartsUrl(string publicBase, string contentId, string seriesId)
    {
        var series = string.IsNullOrEmpty(seriesId) ? string.Empty : $"series={Uri.EscapeDataString(seriesId)}&";
        return $"{publicBase}/Portalito/vodts/{Uri.EscapeDataString(contentId)}.ts?{series}s={Sign("vodts", 0, contentId, seriesId)}";
    }

    public bool VerifyVodParts(string contentId, string seriesId, string? signature)
        => VerifyMac(signature, "vodts", 0, contentId, seriesId);

    /// <summary>
    /// A live channel's playlist URL that never expires, for the "En vivo" libraries' <c>.strm</c> files (see
    /// <see cref="PlayUrl"/> for why a .strm can't carry an expiry). Its own signature kind, so it can't stand in for a
    /// VOD URL or the expiring <see cref="LivePlaylistUrl"/>; rotating the signing secret revokes it and the next sync
    /// rewrites the files.
    /// </summary>
    public string LivePlayUrl(string channel)
        => $"{_baseUrl}/Portalito/tv/{Uri.EscapeDataString(channel)}.m3u8?s={Sign("tv", 0, channel)}";

    public bool VerifyLivePlay(string channel, string? signature)
        => VerifyMac(signature, "tv", 0, channel);

    /// <summary>
    /// An IPTV (Xtream) live channel's playlist URL that never expires, for the .strm files of the "En vivo" libraries
    /// made from the account's categories (<see cref="LivePlayUrl"/> for the portal's). Its own signature kind, so it
    /// can't stand in for a portal channel's URL or the expiring <see cref="XtreamLivePlaylistUrl"/>.
    /// </summary>
    public string XtreamLivePlayUrl(string id)
        => $"{_baseUrl}/Portalito/xtv/{Uri.EscapeDataString(id)}.m3u8?s={Sign("xtv", 0, id)}";

    public bool VerifyXtreamLivePlay(string id, string? signature)
        => VerifyMac(signature, "xtv", 0, id);

    /// <summary>
    /// An IPTV live channel's playlist for an app that plays it itself (<see cref="Following.DirectHlsFilter"/>): at
    /// <paramref name="publicBase"/>, the address the app reaches this server at, which its segments' addresses are on
    /// too, so it is signed with the id (like <see cref="VodHlsUrl"/>). Never expires; its own signature kind.
    /// </summary>
    public string XtreamLiveDirectUrl(string publicBase, string id)
        => $"{publicBase}/Portalito/xtvd/{Uri.EscapeDataString(id)}.m3u8?b={Uri.EscapeDataString(publicBase)}&s={Sign("xtvd", 0, id, publicBase)}";

    public bool VerifyXtreamLiveDirect(string id, string publicBase, string? signature)
        => VerifyMac(signature, "xtvd", 0, id, publicBase);

    /// <summary>
    /// What every address made by <see cref="XtreamSegmentUrl"/> starts with, at <paramref name="baseUrl"/>: a playlist
    /// written with this server's own address is handed to an app outside with its segments at the address the app
    /// reaches the server at (a segment's signature covers its upstream address and expiry, not where it is asked).
    /// </summary>
    public static string XtreamSegmentPrefix(string baseUrl) => $"{baseUrl}/Portalito/xseg.ts?";

    /// <summary>
    /// A poster URL routed through the plugin's own proxy instead of hotlinked straight to Portalito's CDN: the CDN
    /// serves images as <c>Content-Type: image/jpg</c> (non-standard -- confirmed live 2026-09-23), and Jellyfin's
    /// own image cache/converter throws ("Unable to determine image file extension from mime type image/jpg") on
    /// every request for it, so a hotlinked poster silently 400s no matter what a client asks for. The <c>img</c>
    /// endpoint re-serves the same bytes with the extension-recognisable <c>image/jpeg</c> instead.
    /// </summary>
    public string ImageUrl(string upstreamUrl, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/img?u={Uri.EscapeDataString(upstreamUrl)}&e={e}&s={Sign("img", e, upstreamUrl)}";
    }

    /// <summary>
    /// A URL that answers <paramref name="nonce"/> back when it reaches this plugin: the connection test uses it to
    /// prove the proxy base URL leads to THIS server's Portalito endpoints (not a 404, and not some other server).
    /// </summary>
    public string PingUrl(string nonce, TimeSpan validFor)
    {
        var e = ExpiryFor(validFor);
        return $"{_baseUrl}/Portalito/ping?n={Uri.EscapeDataString(nonce)}&e={e}&s={Sign("ping", e, nonce)}";
    }

    public bool VerifyPing(string nonce, long expiry, string? signature)
        => Verify(signature, expiry, "ping", nonce);

    public bool VerifyLivePlaylist(string channel, long expiry, string? signature)
        => Verify(signature, expiry, "live", channel);

    public bool VerifySegment(string channel, string upstreamUrl, long expiry, string? signature)
        => Verify(signature, expiry, "seg", channel, upstreamUrl);

    public bool VerifyVod(string contentId, string seriesId, long expiry, string? signature)
        => Verify(signature, expiry, "vod", contentId, seriesId);

    public bool VerifyImage(string upstreamUrl, long expiry, string? signature)
        => Verify(signature, expiry, "img", upstreamUrl);

    private long ExpiryFor(TimeSpan validFor) => _clock.GetUtcNow().Add(validFor).ToUnixTimeSeconds();

    private bool Verify(string? signature, long expiry, string kind, params string[] parts)
    {
        return expiry >= _clock.GetUtcNow().ToUnixTimeSeconds() && VerifyMac(signature, kind, expiry, parts);
    }

    private bool VerifyMac(string? signature, string kind, long expiry, params string[] parts)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(provided, Mac(kind, expiry, parts));
    }

    private string Sign(string kind, long expiry, params string[] parts)
        => Convert.ToHexString(Mac(kind, expiry, parts)).ToLowerInvariant();

    // Each part is length-prefixed so different splits of the same characters cannot produce the same payload.
    private byte[] Mac(string kind, long expiry, string[] parts)
    {
        var payload = new StringBuilder(kind).Append('\n').Append(expiry.ToString(CultureInfo.InvariantCulture));
        foreach (var part in parts)
        {
            payload.Append('\n').Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
        }

        return HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(payload.ToString()));
    }
}
