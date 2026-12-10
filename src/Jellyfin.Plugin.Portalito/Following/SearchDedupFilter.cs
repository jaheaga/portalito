using System.Globalization;
using System.Text;
using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Controller.Entities;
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
    private readonly TitleKeys _titles;

    public SearchDedupFilter(TitleKeys titles) => _titles = titles;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy" }
            && context.ActionArguments.TryGetValue("searchTerm", out var term) && term is string { Length: > 0 }
            && Plugin.Instance?.Configuration is { } config
            && done.Result is ObjectResult { Value: QueryResult<BaseItemDto> { Items.Count: > 1 } result } answer
            && WholeAnswer(context, result))
        {
            var scope = _titles.Scope(config);
            var entries = result.Items.Select(dto => ToEntry(dto, scope.Of(dto.Id))).ToList();
            var kept = WithoutHiddenEpisodes(Keep(entries), scope);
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
    internal static bool WholeAnswer(ActionExecutingContext context, QueryResult<BaseItemDto> result)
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

        /// <summary>Whether it is a copy in a local library (<c>LocalDuplicateLibraries</c>): shown only when it is the only one.</summary>
        public bool Local { get; init; }
    }

    private static Entry ToEntry(BaseItemDto dto, TitleKeys.Title title) => new(dto, title.Keys) { InLibrary = title.InLibrary, Local = title.Local };

    /// <summary>
    /// The kept results without a local episode whose portal twin (the same show, season and episode number) is in the
    /// answer. An episode the person played or is in the middle of always stays, and so does one the portal's show may
    /// lack: a local series left out for the portal's doesn't take its episodes with it.
    /// </summary>
    private static IReadOnlyList<BaseItemDto> WithoutHiddenEpisodes(IReadOnlyList<BaseItemDto> kept, TitleKeys.TitleScope scope)
        => scope.Local is null
            ? kept
            : WithoutHiddenEpisodes(kept, kept
                .Where(dto => dto.Type is Jellyfin.Data.Enums.BaseItemKind.Episode && dto.SeriesId is not null)
                .Select(dto => (Item: dto, Show: scope.Of(dto.SeriesId!.Value)))
                .ToList());

    internal static IReadOnlyList<BaseItemDto> WithoutHiddenEpisodes(IReadOnlyList<BaseItemDto> kept, IReadOnlyList<(BaseItemDto Item, TitleKeys.Title Show)> episodes)
    {
        static bool Numbered(BaseItemDto item) => item is { ParentIndexNumber: not null, IndexNumber: not null };
        var portal = episodes.Where(e => !e.Show.Local && e.Show.Keys.Count > 0 && Numbered(e.Item)).ToList();
        var twins = episodes
            .Where(e => e.Show.Local && Numbered(e.Item)
                        && !(e.Item.UserData is { } data && (data.Played || data.PlaybackPositionTicks > 0))
                        && portal.Any(p => p.Item.ParentIndexNumber == e.Item.ParentIndexNumber && p.Item.IndexNumber == e.Item.IndexNumber && TitleKeys.Same(e.Show, p.Show)))
            .Select(e => e.Item.Id)
            .ToHashSet();
        return twins.Count == 0 ? kept : kept.Where(dto => !twins.Contains(dto.Id)).ToList();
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
    /// The results with each title once, in their order (a title where its first copy was): the portal's copies share a
    /// key, directly or through another copy. A local copy joins the portal title it shares a key with, and nothing
    /// else: two local copies of a title the portal lacks both stay, and a local copy's many names never make one title
    /// of two of the portal's. The copy kept is the one with the person's progress, else a library copy, else the
    /// channel's, else the first.
    /// </summary>
    internal static IReadOnlyList<BaseItemDto> Keep(IReadOnlyList<Entry> entries)
    {
        // Union-find over the portal's results, joined by any key they share.
        var parent = Enumerable.Range(0, entries.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        var owner = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            // A TMDB key only tells a local copy from the portal's: two portal entries with one TMDB id (a show and its
            // dubbed twin, a wrong guess) stay two titles, as they were before local copies were told apart.
            foreach (var key in entries[i].Local ? Enumerable.Empty<string>() : entries[i].Keys.Where(k => !k.StartsWith("tmdb:", StringComparison.Ordinal)))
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

        for (var i = 0; i < entries.Count; i++)
        {
            if (!entries[i].Local)
            {
                continue;
            }

            var local = new TitleKeys.Title(entries[i].Keys, Local: true);
            for (var j = 0; j < entries.Count; j++)
            {
                if (!entries[j].Local && TitleKeys.Same(local, new TitleKeys.Title(entries[j].Keys)))
                {
                    parent[i] = Find(j);
                    break;
                }
            }
        }

        // Progress first; then the portal's copy in a library, the channel's item, and a local copy last.
        static int Score(Entry e) => (HasProgress(e.Item) ? 4 : 0) + (e.InLibrary ? 2 : e.Local ? 0 : 1);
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
    internal static bool HasProgress(BaseItemDto item)
        => item.UserData is { } data && (item.IsFolder == true ? data.PlayedPercentage > 0 : data.PlaybackPositionTicks > 0 || data.Played);
}
