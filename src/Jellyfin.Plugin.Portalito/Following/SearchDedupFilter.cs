using System.Globalization;
using System.Text;
using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Shows each Portalito title once in search. A title of the portal is an item of the channel (so the whole catalog can
/// be found) and a copy in every home-screen library that holds it ("Terror", "Prime Video", "Siguiendo"...), and
/// Jellyfin's search lists them all: "El aro" came up twice, "Vikingos" three times (measured 2026-12-09). The copies of
/// one title are told by its portal id, or by its name and year (a channel show and a library copy don't share an id; a
/// library copy is also known by the portal's name its folder keeps);
/// the one kept is the copy the person has progress on, else a library copy (it has the art and feeds "Continue
/// watching"), else the first listed. The family's apps search through <c>/Items</c> with a <c>searchTerm</c> (Traefik
/// log, 2026-12-09); <c>/Search/Hints</c> is left alone.
/// </summary>
public sealed class SearchDedupFilter : IAsyncActionFilter
{
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;

    public SearchDedupFilter(ILibraryManager library, IApplicationPaths paths)
    {
        _library = library;
        _paths = paths;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" }
            && context.ActionArguments.TryGetValue("searchTerm", out var term) && term is string { Length: > 0 }
            && Plugin.Instance?.Configuration is { } config
            && done.Result is ObjectResult { Value: QueryResult<BaseItemDto> { Items.Count: > 1 } result } answer
            && WholeAnswer(context, result))
        {
            var channel = Channels.FeaturedSortFilter.ChannelId(_library);
            var entries = result.Items.Select(dto => ToEntry(dto, Keys(dto, channel, config))).ToList();
            var kept = Keep(entries);
            if (kept.Count < result.Items.Count)
            {
                answer.Value = new QueryResult<BaseItemDto>(result.StartIndex, Math.Max(kept.Count, result.TotalRecordCount - (result.Items.Count - kept.Count)), kept);
            }
        }
    }

    /// <summary>
    /// Whether the page holds the whole answer: the first page, shorter than the limit asked. A page that is cut by the
    /// limit is left as it is: dropping copies there would make it shorter than asked, which an app takes for the last
    /// page (and one that pages by what it got would see results twice).
    /// </summary>
    private static bool WholeAnswer(ActionExecutingContext context, QueryResult<BaseItemDto> result)
    {
        var start = context.ActionArguments.TryGetValue("startIndex", out var s) && s is int index ? index : 0;
        var limit = context.ActionArguments.TryGetValue("limit", out var l) && l is int max ? max : (int?)null;
        return start == 0 && (limit is null || result.Items.Count < limit);
    }

    /// <summary>One search result with the keys that name its title (none for anything not Portalito's).</summary>
    internal sealed record Entry(BaseItemDto Item, IReadOnlyList<string> Keys)
    {
        /// <summary>Whether it is a copy in one of the plugin's libraries (not the channel's item).</summary>
        public bool InLibrary { get; init; }
    }

    private static Entry ToEntry(BaseItemDto dto, (IReadOnlyList<string> Keys, bool InLibrary) keys) => new(dto, keys.Keys) { InLibrary = keys.InLibrary };

    private (IReadOnlyList<string> Keys, bool InLibrary) Keys(BaseItemDto dto, Guid channel, Configuration.PluginConfiguration config)
    {
        // Movies and series only: episodes and seasons share names ("Piloto", "Temporada 1") across shows.
        if (_library.GetItemById(dto.Id) is not { } item || item.GetBaseItemKind() is not (Jellyfin.Data.Enums.BaseItemKind.Movie or Jellyfin.Data.Enums.BaseItemKind.Series))
        {
            return (Array.Empty<string>(), false);
        }

        string? portalId = null;
        string? portalName = null;
        bool inLibrary;
        if (item.ChannelId.Equals(channel) && !channel.Equals(Guid.Empty))
        {
            inLibrary = false;
            if (VodItemId.TryParse(item.ExternalId, out var id) && id.Kind is VodItemKind.Movie or VodItemKind.Show)
            {
                portalId = id.Primary;
            }
        }
        else if (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path))
        {
            inLibrary = true;
            var folder = item is Folder ? Path.GetFileName(item.Path) : Path.GetFileName(Path.GetDirectoryName(item.Path));
            portalId = item.GetProviderId("portalito") ?? FollowFiles.ShowIdOfFolder(folder);

            // The folder keeps the portal's own name ("Jack Ryan de Tom Clancy [portalito-…]"), which is what the channel
            // shows, while the library shows TMDB's ("Jack Ryan").
            var tag = folder?.LastIndexOf(" [portalito-", StringComparison.Ordinal) ?? -1;
            portalName = tag > 0 ? folder![..tag] : null;
        }
        else
        {
            return (Array.Empty<string>(), false);
        }

        var keys = new List<string>();
        if (portalId is { Length: > 0 })
        {
            keys.Add("id:" + portalId);
        }

        foreach (var named in new[] { item.Name, portalName })
        {
            if (NameKey(item.GetBaseItemKind().ToString(), named, item.ProductionYear) is { } name && !keys.Contains(name))
            {
                keys.Add(name);
            }
        }

        return (keys, inLibrary);
    }

    /// <summary>
    /// A title's name key: its kind, its name without a trailing "(year)" in plain lowercase letters and digits, and its
    /// year (the one in the name when it has none of its own). Null without a name or a year: a name alone is too loose.
    /// </summary>
    internal static string? NameKey(string kind, string? name, int? year)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = name.Trim();
        if (text.Length > 7 && text[^1] == ')' && text[^6] == '(' && int.TryParse(text.AsSpan(text.Length - 5, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var named))
        {
            year ??= named;
            text = text[..^6];
        }

        var plain = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(ch))
            {
                plain.Append(char.ToLowerInvariant(ch));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && plain.Length > 0 && plain[^1] != ' ')
            {
                plain.Append(' ');
            }
        }

        var key = plain.ToString().Trim();
        return key.Length == 0 || year is not > 0 ? null : $"nm:{kind}|{key}|{year.Value.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// The results with each title once, in their order (a title where its first copy was): copies share a key, directly
    /// or through another copy. The copy kept is the one with the person's progress, else a library copy, else the first.
    /// </summary>
    internal static IReadOnlyList<BaseItemDto> Keep(IReadOnlyList<Entry> entries)
    {
        // Union-find over the results, joined by any key they share.
        var parent = Enumerable.Range(0, entries.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        var owner = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            foreach (var key in entries[i].Keys)
            {
                if (owner.TryGetValue(key, out var other))
                {
                    parent[Find(i)] = Find(other);
                }
                else
                {
                    owner[key] = i;
                }
            }
        }

        static int Score(Entry e) => (HasProgress(e.Item) ? 2 : 0) + (e.InLibrary ? 1 : 0);
        var best = new Dictionary<int, int>();
        for (var i = 0; i < entries.Count; i++)
        {
            var group = Find(i);
            if (!best.TryGetValue(group, out var held) || Score(entries[i]) > Score(entries[held]))
            {
                best[group] = i;
            }
        }

        var shown = new HashSet<int>();
        var kept = new List<BaseItemDto>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            if (shown.Add(Find(i)))
            {
                kept.Add(entries[best[Find(i)]].Item);
            }
        }

        return kept;
    }

    // A series counts by its share played (a channel show, with no episodes stored, would read as "played"); a movie by
    // its resume point or being played.
    private static bool HasProgress(BaseItemDto item)
        => item.UserData is { } data && (item.IsFolder == true ? data.PlayedPercentage > 0 : data.PlaybackPositionTicks > 0 || data.Played);
}
