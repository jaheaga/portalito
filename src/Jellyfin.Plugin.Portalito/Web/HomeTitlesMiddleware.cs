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

    /// <summary>Whether <paramref name="path"/> is the web client's page (<c>/web/</c> or <c>/web/index.html</c>, under any base URL).</summary>
    public static bool IsWebIndex(string? path)
        => path is not null && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The web client's page with the home script (<c>Portalito/Web/banner.js</c>, relative to the page so any base URL
    /// works: the "Destacados" banner and the "Porque viste X" rows, each when switched on) loaded before
    /// <c>&lt;/body&gt;</c>; unchanged when it has no body or already loads it.
    /// </summary>
    public static string WithBanner(string html, bool featured = true, bool because = true, IEnumerable<Guid>? newLibraries = null, IEnumerable<Guid>? todayLibraries = null)
    {
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if ((!featured && !because) || end < 0 || html.Contains("Portalito/Web/banner.js", StringComparison.Ordinal))
        {
            return html;
        }

        // The new titles' libraries by id: the "Porque viste X" rows go after their home rows, whatever those are titled.
        var ids = string.Join(',', (newLibraries ?? Enumerable.Empty<Guid>()).Select(id => "\"" + id.ToString("N", System.Globalization.CultureInfo.InvariantCulture) + "\""));
        // "Hoy en vivo" by id: the banner shows its events already, so its row is left out here.
        var today = string.Join(',', (todayLibraries ?? Enumerable.Empty<Guid>()).Select(id => "\"" + id.ToString("N", System.Globalization.CultureInfo.InvariantCulture) + "\""));
        var flags = "<script>window.ptlHome={featured:" + (featured ? "true" : "false") + ",because:" + (because ? "true" : "false") + ",newIds:[" + ids + "],todayIds:[" + today + "]};</script>";
        return html.Insert(end, flags + "<script src=\"../Portalito/Web/banner.js\" defer></script>");
    }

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

    // The "Para ti" libraries (id -> folder), looked up at most once a minute (every page load asks for the CSS).
    private static (DateTime At, IReadOnlyDictionary<Guid, string> Folders) _forYou = (DateTime.MinValue, new Dictionary<Guid, string>());

    private static IReadOnlyDictionary<Guid, string> ForYouFolders(ILibraryManager library)
    {
        var cached = _forYou;
        if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Folders;
        }

        var folders = new Dictionary<Guid, string>();
        foreach (var folder in library.GetVirtualFolders())
        {
            if (Guid.TryParse(folder.ItemId, out var id)
                && folder.Locations.FirstOrDefault(l => Directory.Exists(l) && Directory.EnumerateFiles(l, "portalito-parati-*.txt").Any()) is { } location)
            {
                folders[id] = location;
            }
        }

        _forYou = (DateTime.UtcNow, folders);
        return folders;
    }

    private static IReadOnlyList<Guid> ForYouLibraries(ILibraryManager library) => ForYouFolders(library).Keys.ToList();

    private static (DateTime At, IReadOnlyList<Guid> Ids) _new = (DateTime.MinValue, Array.Empty<Guid>());

    /// <summary>The new titles' libraries ("Series nuevas", ...): those holding a Novedades marker.</summary>
    private static (DateTime At, IReadOnlyList<Guid> Ids) _today = (DateTime.MinValue, Array.Empty<Guid>());

    // The "Hoy en vivo" library's id (by its marker), looked for at most once a minute.
    private static IReadOnlyList<Guid> TodayLibraries(ILibraryManager library)
    {
        var cached = _today;
        if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Ids;
        }

        var ids = library.GetVirtualFolders()
            .Where(f => f.Locations.Any(l => File.Exists(Path.Combine(l, Recent.RecentLibraries.Today.MarkerFile))))
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();
        _today = (DateTime.UtcNow, ids);
        return ids;
    }

    private static IReadOnlyList<Guid> NewLibraries(ILibraryManager library)
    {
        var cached = _new;
        if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Ids;
        }

        var ids = library.GetVirtualFolders()
            .Where(f => f.Locations.Any(l => Directory.Exists(l) && Directory.EnumerateFiles(l, "portalito-novedades-*.txt").Any()))
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();
        _new = (DateTime.UtcNow, ids);
        return ids;
    }

    /// <summary>Whether <paramref name="path"/> lists a user's libraries (<c>/UserViews</c>, or the older <c>/Users/{id}/Views</c>).</summary>
    public static bool IsUserViews(string? path)
        => path is not null && (path.EndsWith("/UserViews", StringComparison.OrdinalIgnoreCase)
                                || (path.EndsWith("/Views", StringComparison.OrdinalIgnoreCase) && path.Contains("/Users/", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// A library list with each "Para ti" library named by its title (<paramref name="titles"/>: "Para ti", or "Populares
    /// para empezar" while it holds only trending titles) instead of "Para ti · Ana" -- the name the web client puts on
    /// its home row and Wholphin on its library. Anything else, or an answer that isn't JSON, is left as it was.
    /// </summary>
    public static string RenameForYou(string json, IReadOnlyDictionary<Guid, string> titles)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }

        var changed = false;
        var items = root?["Items"] as System.Text.Json.Nodes.JsonArray ?? root?["items"] as System.Text.Json.Nodes.JsonArray;
        foreach (var item in items?.OfType<System.Text.Json.Nodes.JsonObject>() ?? Enumerable.Empty<System.Text.Json.Nodes.JsonObject>())
        {
            var key = item.ContainsKey("Id") ? "Id" : "id";
            var nameKey = item.ContainsKey("Name") ? "Name" : "name";
            if (item[key]?.GetValue<string>() is { } text && Guid.TryParse(text, out var id) && titles.TryGetValue(id, out var title))
            {
                item[nameKey] = title;
                changed = true;
            }
        }

        return changed ? root!.ToJsonString() : json;
    }

    public async Task InvokeAsync(HttpContext context, ILibraryManager library, IUserManager users, IUserViewManager views, Recent.BecauseYouWatched because)
    {
        if (HttpMethods.IsGet(context.Request.Method) && IsUserViews(context.Request.Path.Value) && Plugin.Instance?.Configuration.LibrariesEnabled == true)
        {
            var titles = ForYouFolders(library).ToDictionary(f => f.Key, f => Recent.ForYou.TitleFor(f.Value));
            if (titles.Count > 0)
            {
                await RewriteBodyAsync(context, json => RenameForYou(json, titles)).ConfigureAwait(false);
                return;
            }
        }

        // Always through here, even with both switched off: the page is then sent unchanged but fresh, never a 304 that
        // would let a browser keep an earlier copy that still loads the script.
        if (HttpMethods.IsGet(context.Request.Method) && IsWebIndex(context.Request.Path.Value) && Plugin.Instance?.Configuration is { } home)
        {
            var on = home.LibrariesEnabled;
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-cache";
                return Task.CompletedTask;
            });
            await RewriteBodyAsync(context, html => WithBanner(html, on && home.FeaturedRow, on && home.BecauseYouWatchedRows, NewLibraries(library), TodayLibraries(library))).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) && IsBrandingCss(context.Request.Path.Value))
        {
            await RewriteAsync(context, ForYouCss(ForYouLibraries(library))).ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsGet(context.Request.Method) && IsWholphinHomeSettings(context.Request.Path.Value))
        {
            // Companion answers first (it signs the person in); its rows are then replaced by the person's own home.
            await RewriteBodyAsync(context, json =>
            {
                if (Plugin.Instance?.Configuration is not { WholphinHome: true } config || Caller(context, users) is not { } user)
                {
                    return Task.FromResult(FixWholphinViewOptions(json));
                }

                // Only rows already worked out: the home answers at once, new ones show the next time it's opened.
                var titles = config.BecauseYouWatchedRows ? because.RowsIfReady(user).Select(r => r.Title).ToList() : new List<string>();
                return Task.FromResult(WholphinHome.Build(WholphinHome.Libraries(user, views), config.FeaturedRow, titles, config.HideWatchedInRows));
            }).ConfigureAwait(false);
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

    /// <summary>Whether <paramref name="path"/> is the Wholphin Companion plugin's home settings, which the Wholphin app reads.</summary>
    public static bool IsWholphinHomeSettings(string? path)
        => path is not null && path.EndsWith("/wholphin/homesettings", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Wholphin Companion plugin (0.1.1.0) serves each row's <c>viewOptions</c> with PascalCase keys (<c>HeightDp</c>),
    /// while the Wholphin app reads only camelCase (<c>heightDp</c>) and ignores the rest -- so a row's size, shape and image
    /// type set on the server never reached the app. This lowers the first letter of those keys; anything else, or an answer
    /// that isn't JSON, is left as it was.
    /// </summary>
    public static string FixWholphinViewOptions(string json)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return json;
        }

        var changed = false;
        void Walk(System.Text.Json.Nodes.JsonNode? node)
        {
            switch (node)
            {
                case System.Text.Json.Nodes.JsonObject obj:
                    foreach (var (key, value) in obj.ToList())
                    {
                        if (string.Equals(key, "viewOptions", StringComparison.OrdinalIgnoreCase) && value is System.Text.Json.Nodes.JsonObject options)
                        {
                            foreach (var (name, setting) in options.ToList())
                            {
                                if (name.Length > 0 && char.IsUpper(name[0]))
                                {
                                    var camel = char.ToLowerInvariant(name[0]) + name[1..];
                                    options.Remove(name);
                                    options[camel] = setting?.DeepClone();
                                    changed = true;
                                }
                            }
                        }
                        else
                        {
                            Walk(value);
                        }
                    }

                    break;
                case System.Text.Json.Nodes.JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item);
                    }

                    break;
            }
        }

        Walk(root);
        return changed ? root!.ToJsonString() : json;
    }

    /// <summary>The signed-in user of a request Jellyfin has authenticated (its <c>Jellyfin-UserId</c> claim); null otherwise.</summary>
    private static Jellyfin.Database.Implementations.Entities.User? Caller(HttpContext context, IUserManager users)
        => Guid.TryParse(context.User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? users.GetUserById(id) : null;

    /// <summary>The response passed through <paramref name="rewrite"/> when it's a plain, uncompressed 200.</summary>
    private Task RewriteBodyAsync(HttpContext context, Func<string, string> rewrite)
        => RewriteBodyAsync(context, body => Task.FromResult(rewrite(body)));

    /// <summary>The response passed through <paramref name="rewrite"/> when it's a plain, uncompressed 200.</summary>
    private async Task RewriteBodyAsync(HttpContext context, Func<string, Task<string>> rewrite)
    {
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
            bytes = Encoding.UTF8.GetBytes(await rewrite(Encoding.UTF8.GetString(bytes)).ConfigureAwait(false));
            context.Response.Headers.ETag = default;
            context.Response.Headers.LastModified = default;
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
