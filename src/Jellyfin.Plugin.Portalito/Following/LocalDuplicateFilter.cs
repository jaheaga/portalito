using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Shows a title once where Jellyfin lists a person's next episodes, what they are in the middle of and what is similar
/// to a title: when an answer holds a local copy (<c>LocalDuplicateLibraries</c>) and the portal's copy of the same
/// title, one is left out -- someone who watched a show in both would otherwise get it twice in "Next Up". In "Next Up"
/// the portal's stays when both copies are at the same episode, else the one watched last (Jellyfin lists it first);
/// in "Continue watching" only the same episode or movie counts and the one watched last stays (two episodes someone
/// is in the middle of both stay); in "More like this" and the suggestions, the portal's. An episode played from the channel's own folders carries no show, so it
/// isn't told from a local copy. A local copy that is alone in the
/// answer stays. A page is cut from the list without its copies (the list is asked for from its start), so pages
/// stay full and don't repeat. Search has its own
/// filter (<see cref="SearchDedupFilter"/>). Does nothing while the setting is empty.
/// With watched marks shared between copies, "Next Up" asked without what the person is in the middle of (as apps that
/// show "Continue watching" next to it, or mixed into one row, ask) also leaves out an episode that is in progress on
/// another copy: the resume point stays on the copy it was made on, so the show's copy in another library offered the
/// same episode as not started, and it was listed twice.
/// </summary>
public sealed class LocalDuplicateFilter : IAsyncActionFilter
{
    private readonly TitleKeys _titles;
    private readonly CopyIndex _copies;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;

    public LocalDuplicateFilter(TitleKeys titles, CopyIndex copies, ILibraryManager library, IUserManager users)
    {
        _titles = titles;
        _copies = copies;
        _library = library;
        _users = users;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        // With local libraries named: every list. With watched marks shared between copies (<c>ShareWatchState</c>):
        // "Next Up", where a show someone is partway through would otherwise come up once per library that holds it.
        var scope = IsListed(action) && Plugin.Instance?.Configuration is { } config && !OneSeries(context.ActionArguments)
                    && (LocalFillTask.Names(config.LocalDuplicateLibraries).Count > 0 || (config.ShareWatchState && IsNextUp(action)))
            ? _titles.Scope(config)
            : null;
        if (scope is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // A page is cut from the list without its copies, not from Jellyfin's: the list is asked for from its start,
        // past the page and with room to spare, the copies are taken out, and the page is what is left at its place.
        // (A home row asks for 24 of someone's 70 next episodes: touched as it came it would be short, which reads as
        // the whole list; and a second page would repeat what the first one pulled up.) A page too far down to ask
        // the whole way for is left as it is.
        // Not every page can be cut that way: one too far down to ask the whole way for, and a later page of a list
        // that isn't latest first (which copy stays there depends on how much of the list is seen). Those are left as
        // they come unless they are the whole answer (<see cref="SearchDedupFilter.WholeAnswer"/>), as before.
        var page = Page(context.ActionArguments);
        var window = 0;
        if (page is { } asked && (asked.Start + (long)asked.Limit > MaxWindow || (asked.Start > 0 && !IsLatestFirst(action))))
        {
            page = null;
        }
        else if (page is { } cutFrom)
        {
            window = cutFrom.Start + cutFrom.Limit + Spare(cutFrom.Start + cutFrom.Limit);
            context.ActionArguments["startIndex"] = 0;
            context.ActionArguments["limit"] = window;
        }

        var done = await next().ConfigureAwait(false);
        if (done.Result is not ObjectResult { Value: QueryResult<BaseItemDto> result } answer
            || (page is null && !SearchDedupFilter.WholeAnswer(context, result)))
        {
            return;
        }

        var items = result.Items;
        // Before the copies of a title are told apart, so the copy kept is one that is really next.
        var candidates = items;
        if (IsNextUp(action) && Plugin.Instance?.Configuration is { ShareWatchState: true } && WithoutResumable(context.ActionArguments)
            && FollowPlaybackFilter.Caller(context, _users) is { } user)
        {
            var inProgress = InProgressCopies(user, items, scope.Of);
            candidates = WithoutInProgress(items, dto => inProgress.Contains(dto.Id));
        }

        var kept = candidates.Count > 1
            ? Keep(candidates.Select(dto => (dto, scope.Of(TitleOf(dto)))).ToList(), IsLatestFirst(action), IsResume(action), portalOnce: Plugin.Instance?.Configuration is { ShareWatchState: true })
            : candidates;
        var dropped = items.Count - kept.Count;
        if (page is { } cut)
        {
            kept = kept.Skip(cut.Start).Take(cut.Limit).ToList();
        }

        if (page is not null || dropped > 0)
        {
            var start = page?.Start ?? result.StartIndex;
            var uncounted = page is not null && items.Count >= window && result.TotalRecordCount == items.Count;
            answer.Value = new QueryResult<BaseItemDto>(start, Total(result.TotalRecordCount, dropped, start, kept.Count, uncounted), kept);
        }
    }

    /// <summary>Whether "Next Up" was asked without what the person is in the middle of (<c>enableResumable=false</c>).</summary>
    internal static bool WithoutResumable(IDictionary<string, object?> arguments)
        => arguments.TryGetValue("enableResumable", out var resumable) && resumable is false;

    /// <summary>The items, less the episodes <paramref name="inProgressOnACopy"/> says the person is in the middle of on another copy.</summary>
    internal static IReadOnlyList<BaseItemDto> WithoutInProgress(IReadOnlyList<BaseItemDto> items, Func<BaseItemDto, bool> inProgressOnACopy)
        => items.Where(dto => dto.Type is not BaseItemKind.Episode || !inProgressOnACopy(dto)).ToList();

    /// <summary>
    /// The other copies of the episodes the person is in the middle of -- the ones their "Continue watching" lists (a
    /// copy they can open, started and not finished). Asked once per request: that list is short, "Next Up" is not.
    /// </summary>
    /// <remarks>
    /// Only for the episodes in progress that could be one of <paramref name="listed"/>: numbered like it, and of a
    /// show that may be the same title (<see cref="MayBeSameShow"/>); a channel's own item by its portal id. Finding
    /// an episode's copies reads its show's whole layout and every copy's (seconds for a long show; a home screen
    /// waited 6-18 s on this row, measured 2026-12-12). Usually none qualifies.
    /// </remarks>
    private HashSet<Guid> InProgressCopies(Jellyfin.Database.Implementations.Entities.User user, IReadOnlyList<BaseItemDto> listed, Func<Guid, TitleKeys.Title> titleOf)
    {
        var numbers = Numbers(listed);

        var started = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            IsResumable = true,
            Recursive = true,
            OrderBy = new[] { (ItemSortBy.DatePlayed, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
            Limit = InProgressLooked,
        });
        // Latest first. The ones that can't be told by number are few in a "Continue watching" row; older ones aren't
        // worth a lookup each.
        // Numbered like an episode listed AND of a show that may be that episode's: many shows have a season 1
        // episode 5, and reading a show's copies for each of them is what made this row slow. A show's title is
        // looked up once per request, and only for the numbers an episode in progress really has.
        var titles = new Dictionary<Guid, TitleKeys.Title>();
        TitleKeys.Title Title(Guid series) => titles.TryGetValue(series, out var known) ? known : titles[series] = titleOf(series);
        var listedShows = listed.Where(dto => dto.Type is BaseItemKind.Episode && dto.ParentIndexNumber is not null && dto.IndexNumber is not null)
            .ToLookup(dto => (dto.ParentIndexNumber!.Value, dto.IndexNumber!.Value), TitleOf);
        var byNumber = started.Where(item => IsNumbered(item))
            .Where(item => item is MediaBrowser.Controller.Entities.TV.Episode episode
                && listedShows[(episode.ParentIndexNumber!.Value, episode.IndexNumber!.Value)].ToList() is { Count: > 0 } shows
                && (episode.SeriesId.Equals(Guid.Empty) || MayBeSameShow(Title(episode.SeriesId), shows.Distinct().Select(Title).ToList())));

        // A channel's own item: its library copies carry its portal id (one query). They are copies in progress
        // themselves, and only one numbered like an episode listed is worth reading its show's other copies for.
        var found = new HashSet<Guid>();
        var deeper = new List<BaseItem>();
        foreach (var item in started.Where(item => !IsNumbered(item)).Take(UnnumberedLooked))
        {
            if (item.ChannelId.Equals(Guid.Empty))
            {
                deeper.Add(item);
                continue;
            }

            foreach (var copy in _copies.DirectOf(item))
            {
                found.Add(copy.Id);
                if (MayBeListed(copy, numbers))
                {
                    deeper.Add(copy);
                }
            }
        }

        found.UnionWith(byNumber.Concat(deeper).SelectMany(_copies.Of).Select(copy => copy.Id));
        return found;
    }

    /// <summary>
    /// Whether an episode in progress could be a copy of one listed: a library episode with a show and numbers only
    /// when one listed has them too; anything found some other way (the channel's own item, by its portal id; an
    /// episode with no number, or a file of two) always.
    /// </summary>
    internal static bool MayBeListed(BaseItem item, IReadOnlySet<(int Season, int Number)> numbers)
        => !IsNumbered(item)
            || (item is MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber: { } season, IndexNumber: { } number } && numbers.Contains((season, number)));

    /// <summary>
    /// Whether a show may be one of <paramref name="listed"/>: they share a key, or one of the two has none (a
    /// library the title keys don't cover: it can't be told here, and finding the copies decides).
    /// </summary>
    internal static bool MayBeSameShow(TitleKeys.Title show, IReadOnlyList<TitleKeys.Title> listed)
        => show.Keys.Count == 0 || listed.Any(other => other.Keys.Count == 0 || show.Keys.Any(other.Keys.Contains));

    /// <summary>A library episode with a season and a single number: its copies are found by them.</summary>
    internal static bool IsNumbered(BaseItem item)
        => item is MediaBrowser.Controller.Entities.TV.Episode { ParentIndexNumber: not null, IndexNumber: not null, IndexNumberEnd: null } episode
            && episode.ChannelId.Equals(Guid.Empty);

    /// <summary>How many of the latest episodes in progress that can't be told by number are looked up.</summary>
    internal const int UnnumberedLooked = 5;

    /// <summary>The season and number of each episode listed.</summary>
    internal static HashSet<(int Season, int Number)> Numbers(IReadOnlyList<BaseItemDto> listed)
        => listed.Where(dto => dto.Type is BaseItemKind.Episode && dto.ParentIndexNumber is not null && dto.IndexNumber is not null)
            .Select(dto => (dto.ParentIndexNumber!.Value, dto.IndexNumber!.Value))
            .ToHashSet();

    /// <summary>How many of the person's latest episodes in progress are looked at (more than any "Continue watching" row shows).</summary>
    internal const int InProgressLooked = 100;

    /// <summary>
    /// The total to report: Jellyfin's less the copies taken out. None when Jellyfin gave none (the app asked not to
    /// count); and where its "total" is just how many it returned -- a full stretch that says it is all there is
    /// (<paramref name="uncounted"/>: "More like this") -- how many are returned now.
    /// </summary>
    internal static int Total(int reported, int dropped, int start, int returned, bool uncounted)
        => reported == 0 ? 0
            : uncounted ? start + returned
            : Math.Max(start + returned, reported - dropped);

    /// <summary>The longest stretch of a list (page start + page size) that is asked for whole to cut a page from.</summary>
    internal const int MaxWindow = 500;

    /// <summary>The page a request asks for, or null when it has no limit (the whole list).</summary>
    internal static (int Start, int Limit)? Page(IDictionary<string, object?> arguments)
        => arguments.TryGetValue("limit", out var l) && l is int limit and > 0
            ? (arguments.TryGetValue("startIndex", out var s) && s is int start and > 0 ? start : 0, limit)
            : null;

    /// <summary>Whether the request is about one series (the next episode of the show someone is watching): nothing to tell apart.</summary>
    internal static bool OneSeries(IDictionary<string, object?> arguments)
        => arguments.TryGetValue("seriesId", out var series) && series is Guid id && id != Guid.Empty;

    /// <summary>How many more items than the page a list is asked for: as many again (every one could have a copy), at least ten.</summary>
    internal static int Spare(int size) => Math.Max(10, size);

    /// <summary>"Next Up", "Continue watching", "More like this" and the suggestions.</summary>
    internal static bool IsListed(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetNextUp" }
            or { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" }
            or { ControllerName: "Library", ActionName: "GetSimilarItems" }
            or { ControllerName: "Suggestions", ActionName: "GetSuggestions" or "GetSuggestionsLegacy" };

    /// <summary>The lists Jellyfin orders by when each title was last played: "Next Up" and "Continue watching".</summary>
    internal static bool IsLatestFirst(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetNextUp" } or { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" };

    /// <summary>"Next Up".</summary>
    internal static bool IsNextUp(ControllerActionDescriptor? action) => action is { ControllerName: "TvShows", ActionName: "GetNextUp" };

    /// <summary>"Continue watching": every item is something the person is in the middle of.</summary>
    internal static bool IsResume(ControllerActionDescriptor? action)
        => action is { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" };

    /// <summary>
    /// Whether two of the portal's copies are one title: they share its portal id or its name and year. Not the TMDB
    /// id alone: two portal entries with one TMDB id (a show and its dubbed twin) are two titles.
    /// </summary>
    internal static bool SamePortalTitle(TitleKeys.Title one, TitleKeys.Title other)
    {
        // Both known by a portal id: that alone says it (in a library both carry TMDB's name, the same for a show and
        // its twin). Else the name and year.
        static List<string> Ids(TitleKeys.Title title) => title.Keys.Where(k => k.StartsWith("id:", StringComparison.Ordinal)).ToList();
        var mine = Ids(one);
        var theirs = Ids(other);
        return mine.Count > 0 && theirs.Count > 0
            ? mine.Any(theirs.Contains)
            : one.Keys.Any(k => !k.StartsWith("tmdb:", StringComparison.Ordinal) && other.Keys.Contains(k));
    }

    /// <summary>The title an item belongs to: its series for an episode or a season, else itself.</summary>
    internal static Guid TitleOf(BaseItemDto dto)
        => dto.Type is BaseItemKind.Episode or BaseItemKind.Season && dto.SeriesId is { } series ? series : dto.Id;

    /// <summary>
    /// The items with a title that is there as a local copy and as the portal's shown once, in their order.
    /// "More like this" and the suggestions: the portal's stays. "Next Up" (latest first): the two copies at the same
    /// episode are the same place in the show, and the portal's stays, where the local one was; at different episodes
    /// the one listed first stays (it is the one watched last). "Continue watching" (<paramref name="sameEpisodeOnly"/>):
    /// only the same episode or movie counts, the one listed first stays, and two different episodes of a show both
    /// stay: each is something the person is in the middle of. Two local copies are never touched; two of the portal's
    /// copies of one title are shown once in "Next Up" only (the first listed), and only with
    /// <paramref name="portalOnce"/> (watched marks shared between copies: without that each copy has its own place).
    /// </summary>
    internal static IReadOnlyList<BaseItemDto> Keep(IReadOnlyList<(BaseItemDto Item, TitleKeys.Title Title)> items, bool latestFirst, bool sameEpisodeOnly = false, bool portalOnce = false)
    {
        // The same episode: both numbered alike (two unnumbered specials aren't known to be the same one). Two movies
        // of one title are the same movie.
        static bool SameNumbers(BaseItemDto a, BaseItemDto b)
            => a.Type is not BaseItemKind.Episode && b.Type is not BaseItemKind.Episode
                ? a.IndexNumber == b.IndexNumber && a.ParentIndexNumber == b.ParentIndexNumber
                : a.IndexNumber is not null && a.IndexNumber == b.IndexNumber && a.ParentIndexNumber == b.ParentIndexNumber;
        var kept = new List<(BaseItemDto Item, TitleKeys.Title Title)>(items.Count);
        foreach (var (item, title) in items)
        {
            bool Other((BaseItemDto Item, TitleKeys.Title Title) other)
                => other.Title.Local != title.Local
                   && (title.Local ? TitleKeys.Same(title, other.Title) : TitleKeys.Same(other.Title, title))
                   && (!sameEpisodeOnly || SameNumbers(other.Item, item));

            if (title.Keys.Count == 0)
            {
                kept.Add((item, title));
            }
            else if (!latestFirst)
            {
                if (!(title.Local && items.Any(Other)))
                {
                    kept.Add((item, title));
                }
            }
            else if (portalOnce && !sameEpisodeOnly && !title.Local && kept.Any(k => !k.Title.Local && SamePortalTitle(k.Title, title)))
            {
                // "Next Up": the portal's show is a series in every library that holds it, and what someone watched is
                // marked on all of them (WatchShare): one of them is enough, the first listed.
            }
            else
            {
                // Against the ones kept so far only: a copy already left out doesn't take the kept copy's later
                // episodes with it.
                var twin = kept.FindIndex(Other);
                if (twin < 0)
                {
                    kept.Add((item, title));
                }
                else if (!sameEpisodeOnly && !title.Local && SameNumbers(kept[twin].Item, item))
                {
                    kept[twin] = (item, title); // Next Up, both at the same episode: the portal's, in the local one's place
                }
            }
        }

        return kept.Select(k => k.Item).ToList();
    }
}
