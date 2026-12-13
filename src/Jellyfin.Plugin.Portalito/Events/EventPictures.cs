using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Collage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Portalito.Events;

/// <summary>What a featured event's picture is made from: any of these may be missing.</summary>
public sealed record EventArt
{
    /// <summary>Gets a picture of the match (a broadcaster's promo photo), used whole.</summary>
    public string? ImageUrl { get; init; }

    /// <summary>Gets a page (a broadcaster's article on the match) whose <c>og:image</c> is that picture.</summary>
    public string? PageUrl { get; init; }

    /// <summary>Gets a team's picture, blurred behind the badges when there's no photo.</summary>
    public string? Background { get; init; }

    /// <summary>Gets the home team's badge.</summary>
    public string? HomeBadge { get; init; }

    /// <summary>Gets the away team's badge.</summary>
    public string? AwayBadge { get; init; }

    /// <summary>Gets the league's logo.</summary>
    public string? League { get; init; }

    /// <summary>Gets the channel's logo (else the channel item's own image, when it's a local file).</summary>
    public string? ChannelLogo { get; init; }

    /// <summary>Gets the home team's color (<c>#rrggbb</c>).</summary>
    public string? HomeColor { get; init; }

    /// <summary>Gets the away team's color.</summary>
    public string? AwayColor { get; init; }

    /// <summary>Gets the line beside "EN VIVO" ("Miércoles 7:30 p. m.").</summary>
    public string? When { get; init; }
}

/// <summary>
/// Makes a featured event's picture (<see cref="CollageRenderer.RenderEvent"/>, 16:9): the match's photo from
/// <see cref="EventArt.ImageUrl"/> or the <c>og:image</c> of <see cref="EventArt.PageUrl"/> when there is one, else a card
/// with the two badges on the clubs' colors; the "EN VIVO" mark, the time and the league and channel logos either way.
/// Images are downloaded once here and kept on the server, so nothing depends on another site at match time.
/// </summary>
public sealed partial class EventPictures
{
    /// <summary>Generic pictures some sites put on every match page: not the match's.</summary>
    private static readonly string[] Placeholders = { "/img/match.png", "/img/home.png", "/img/default", "placeholder" };

    private const int MaxBytes = 15 * 1024 * 1024;

    private readonly HttpClient _http;

    public EventPictures(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
        {
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; media-server)");
        }
    }

    /// <summary>
    /// The picture as JPEG twice -- marked "EN VIVO" for the match, and "PRÓXIMO" for the hours before it -- and where its
    /// main image came from ("photo", "page", "card").
    /// </summary>
    public async Task<(byte[] Live, byte[] Soon, string Source)> MakeAsync(EventArt art, BaseItem? channel, CancellationToken cancellationToken)
    {
        byte[]? photo = null;
        var source = "card";
        if (art.ImageUrl is { Length: > 0 } imageUrl)
        {
            photo = await GetAsync(imageUrl, cancellationToken).ConfigureAwait(false);
            source = photo is null ? source : "photo";
        }

        if (photo is null && art.PageUrl is { Length: > 0 } pageUrl && await OgImageAsync(pageUrl, cancellationToken).ConfigureAwait(false) is { } found)
        {
            photo = await GetAsync(Larger(found), cancellationToken).ConfigureAwait(false) ?? await GetAsync(found, cancellationToken).ConfigureAwait(false);
            source = photo is null ? source : "page";
        }

        var channelLogo = await GetAsync(art.ChannelLogo, cancellationToken).ConfigureAwait(false) ?? LocalImage(channel);
        var background = await GetAsync(art.Background, cancellationToken).ConfigureAwait(false);
        var home = await GetAsync(art.HomeBadge, cancellationToken).ConfigureAwait(false);
        var away = await GetAsync(art.AwayBadge, cancellationToken).ConfigureAwait(false);
        var league = await GetAsync(art.League, cancellationToken).ConfigureAwait(false);
        byte[] Render(bool live) => CollageRenderer.RenderEvent(
            photo, background, home, away, league, channelLogo, art.When, CollageRenderer.ParseColor(art.HomeColor), CollageRenderer.ParseColor(art.AwayColor), live);
        return (Render(true), Render(false), source);
    }

    /// <summary>The <c>og:image</c> (or <c>twitter:image</c>) of a page; null when it has none or only a generic one.</summary>
    public async Task<string?> OgImageAsync(string pageUrl, CancellationToken cancellationToken)
    {
        if (!IsWeb(pageUrl))
        {
            return null;
        }

        try
        {
            var html = await _http.GetStringAsync(new Uri(pageUrl), cancellationToken).ConfigureAwait(false);
            return OgImage(html, new Uri(pageUrl));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A page's main picture from its HTML (<c>og:image</c>, else <c>twitter:image</c>), absolute; null when generic.</summary>
    public static string? OgImage(string html, Uri page)
    {
        foreach (Match meta in MetaTag().Matches(html))
        {
            var tag = meta.Value;
            if (!OgName().IsMatch(tag) || ContentValue().Match(tag) is not { Success: true } content)
            {
                continue;
            }

            var value = System.Net.WebUtility.HtmlDecode(content.Groups[1].Value).Trim();
            if (value.Length == 0 || !Uri.TryCreate(page, value, out var absolute) || Placeholders.Any(p => absolute.AbsolutePath.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            return absolute.ToString();
        }

        return null;
    }

    /// <summary>
    /// A larger copy of a picture when its host resizes on request (<c>?w=1280</c>: asked for 1920 wide, 16:9).
    /// The same URL otherwise.
    /// </summary>
    public static string Larger(string url)
        => WidthParam().IsMatch(url) ? WidthParam().Replace(url, "w=1920") + (url.Contains("r=", StringComparison.Ordinal) ? string.Empty : "&r=16_9") : url;

    private async Task<byte[]?> GetAsync(string? url, CancellationToken cancellationToken)
    {
        if (url is not { Length: > 0 } || !IsWeb(url))
        {
            return null;
        }

        try
        {
            using var response = await _http.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            // Read with a cap and a deadline of its own: a body without a length could be anything.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.Length > 0 ? buffer.ToArray() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or UriFormatException or IOException)
        {
            return null;
        }
    }

    private static byte[]? LocalImage(BaseItem? channel)
    {
        try
        {
            return channel?.GetImagePath(ImageType.Primary, 0) is { } path && File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsWeb(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    [GeneratedRegex("<meta\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaTag();

    [GeneratedRegex("(?:property|name)\\s*=\\s*[\"'](?:og:image(?::url|:secure_url)?|twitter:image)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex OgName();

    [GeneratedRegex("content\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase)]
    private static partial Regex ContentValue();

    [GeneratedRegex("(?<=[?&])w=\\d+")]
    private static partial Regex WidthParam();
}
