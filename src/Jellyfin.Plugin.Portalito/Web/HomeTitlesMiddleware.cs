using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Portalito.Web;

/// <summary>
/// Titles the home screen's library rows by the library's name alone ("Netflix", not "Recently Added in Netflix") when
/// <c>CleanHomeRowTitles</c> is on. jellyfin-web builds that title from one translated string, <c>LatestFromLibrary</c>
/// ("Recently Added in {0}", "Agregado recientemente en {0}"), kept in its per-language files
/// (<c>web/&lt;lang&gt;-json.&lt;hash&gt;.chunk.js</c>); this rewrites that string to <c>{0}</c> as the server sends those
/// files. Nothing on disk changes, so it survives server and container updates and stops the moment it's switched off.
/// It also makes the "Para ti" rows' cards bigger (<see cref="ForYouCss"/>), appended to the server's custom CSS
/// (the <c>CustomCss</c> of <c>/Branding/Configuration</c>, which jellyfin-web puts in a style element on every page;
/// and <c>/Branding/Css</c> for other clients).
/// </summary>
public sealed partial class HomeTitlesMiddleware
{
    private readonly RequestDelegate _next;

    public HomeTitlesMiddleware(RequestDelegate next) => _next = next;

    /// <summary>Whether <paramref name="path"/> is one of jellyfin-web's language files (under any base URL).</summary>
    public static bool IsLanguageFile(string? path)
        => path is not null && path.Contains("/web/", StringComparison.OrdinalIgnoreCase) && LanguageFile().IsMatch(path);

    /// <summary>A language file's text with <c>LatestFromLibrary</c> reduced to the library name; unchanged when it has none.</summary>
    public static string Rewrite(string script) => LatestFromLibrary().Replace(script, "$1{0}$2");

    /// <summary>Whether <paramref name="path"/> is the server's custom CSS (<c>/Branding/Css</c> or <c>/Branding/Css.css</c>, under any base URL).</summary>
    public static bool IsBrandingCss(string? path)
        => path is not null && (path.EndsWith("/Branding/Css", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/Branding/Css.css", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// CSS that makes the cards of the home rows of these libraries (each user's "Para ti") bigger: about three wide cards
    /// across a desktop screen instead of five, one and a bit on a phone. A row is found by its title link, which carries
    /// the library id (CSS <c>:has</c>); the TV layout has no such link and keeps its size. Empty without libraries.
    /// </summary>
    public static string ForYouCss(IEnumerable<Guid> libraries)
    {
        var ids = libraries.Select(id => id.ToString("N", System.Globalization.CultureInfo.InvariantCulture)).ToList();
        if (ids.Count == 0)
        {
            return string.Empty;
        }

        var row = string.Join(',', ids.Select(id => $".verticalSection:has(.sectionTitleContainer a[href*=\"{id}\"]) .overflowBackdropCard"));
        var css = new StringBuilder("\n/* Portalito: bigger cards in the \"Para ti\" rows */\n");
        css.Append(row).Append("{width:88vw}\n");
        foreach (var (media, width) in ForYouWidths)
        {
            css.Append("@media ").Append(media).Append('{').Append(row).Append("{width:").Append(width).Append("}}\n");
        }

        return css.ToString();
    }

    // jellyfin-web's own widths for these cards, in its order (72, 45.5, 30, 23.1, 18.7, 15.6vw), each about 1.4-1.7x.
    private static readonly (string Media, string Width)[] ForYouWidths =
    {
        ("(min-width:35em)", "62vw"),
        ("(min-width:48.125em)", "45vw"),
        ("(orientation:landscape)", "45vw"),
        ("(orientation:landscape) and (min-width:48.125em)", "31vw"),
        ("(min-width:75em)", "31vw"),
        ("(min-width:100em)", "28vw"),
        ("(min-width:156.25em)", "23.4vw"),
    };

    // The "Para ti" library ids, looked up at most once a minute (every page load asks for the CSS).
    private static (DateTime At, IReadOnlyList<Guid> Ids) _forYou = (DateTime.MinValue, Array.Empty<Guid>());

    private static IReadOnlyList<Guid> ForYouLibraries(ILibraryManager library)
    {
        var cached = _forYou;
        if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Ids;
        }

        var ids = library.GetVirtualFolders()
            .Where(f => f.Locations.Any(l => Directory.Exists(l) && Directory.EnumerateFiles(l, "portalito-parati-*.txt").Any()))
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();
        _forYou = (DateTime.UtcNow, ids);
        return ids;
    }

    public async Task InvokeAsync(HttpContext context, ILibraryManager library)
    {
        if (HttpMethods.IsGet(context.Request.Method) && IsBrandingCss(context.Request.Path.Value))
        {
            await RewriteAsync(context, ForYouCss(ForYouLibraries(library))).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) && IsBrandingConfiguration(context.Request.Path.Value))
        {
            await RewriteAsync(context, ForYouCss(ForYouLibraries(library))).ConfigureAwait(false);
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) || Plugin.Instance?.Configuration.CleanHomeRowTitles != true || !IsLanguageFile(context.Request.Path.Value))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // The whole file, uncompressed and never "not modified": the browser may have cached the original (the file
        // name's hash doesn't change), and a compressed body couldn't be rewritten.
        context.Request.Headers.AcceptEncoding = "identity";
        context.Request.Headers.IfNoneMatch = default;
        context.Request.Headers.IfModifiedSince = default;

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK && context.Response.Headers.ContentEncoding.Count == 0)
        {
            var text = Encoding.UTF8.GetString(bytes);
            var rewritten = Rewrite(text);
            if (!ReferenceEquals(text, rewritten) && text != rewritten)
            {
                bytes = Encoding.UTF8.GetBytes(rewritten);
                context.Response.Headers.ETag = default;
                context.Response.Headers.LastModified = default;

                // Short-lived, so switching the setting off reaches browsers soon.
                context.Response.Headers.CacheControl = "no-cache";
            }
        }

        context.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="path"/> is the branding settings jellyfin-web reads its custom CSS from.</summary>
    public static bool IsBrandingConfiguration(string? path)
        => path is not null && path.EndsWith("/Branding/Configuration", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A <c>/Branding/Configuration</c> answer with <paramref name="css"/> added to its <c>CustomCss</c> (after the admin's
    /// own); unchanged when it isn't a JSON object or there's nothing to add.
    /// </summary>
    public static string WithCustomCss(string json, string css)
    {
        if (css.Length == 0 || System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject branding)
        {
            return json;
        }

        var key = branding.ContainsKey("customCss") && !branding.ContainsKey("CustomCss") ? "customCss" : "CustomCss";
        branding[key] = (branding[key]?.GetValue<string>() ?? string.Empty) + css;
        return branding.ToJsonString();
    }

    /// <summary>The response with <paramref name="extra"/> appended (when it's a plain 200; otherwise as it was).</summary>
    private async Task RewriteAsync(HttpContext context, string extra)
    {
        if (extra.Length == 0)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        context.Request.Headers.AcceptEncoding = "identity";
        context.Request.Headers.IfNoneMatch = default;
        context.Request.Headers.IfModifiedSince = default;
        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status204NoContent && context.Response.Headers.ContentEncoding.Count == 0)
        {
            var body = Encoding.UTF8.GetString(bytes);
            var json = IsBrandingConfiguration(context.Request.Path.Value);
            try
            {
                body = json ? WithCustomCss(body, extra) : body + extra;
            }
            catch (System.Text.Json.JsonException)
            {
                // Not the JSON expected: sent as it was.
            }

            bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType ??= json ? "application/json; charset=utf-8" : "text/css; charset=utf-8";
            context.Response.Headers.ETag = default;
            context.Response.Headers.CacheControl = "no-cache";
        }

        context.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    [GeneratedRegex(@"/[a-z]{2,3}(?:[-_][a-z0-9]{2,4})?-json\.[0-9a-f]+\.chunk\.js$", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageFile();

    [GeneratedRegex(@"(""LatestFromLibrary"":"")[^""]*("")")]
    private static partial Regex LatestFromLibrary();
}

/// <summary>Puts <see cref="HomeTitlesMiddleware"/> first in Jellyfin's request pipeline.</summary>
public sealed class HomeTitlesStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<HomeTitlesMiddleware>();
            next(app);
        };
}
