using Jellyfin.Data.Enums;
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
/// and "Continue watching", which Jellyfin lists latest first, the one kept is the one watched last (in "Continue
/// watching" only the same episode or movie counts: two episodes someone is in the middle of both stay); in "More like
/// this" and the suggestions, the portal's. An episode played from the channel's own folders carries no show, so it
/// isn't told from a local copy. A local copy that is alone in the
/// answer stays. Of "Next Up" and "Continue watching", which apps page through, only a whole answer is touched
/// (<see cref="SearchDedupFilter.WholeAnswer"/>); the other two are a handful of titles asked once. Search has its own
/// filter (<see cref="SearchDedupFilter"/>). Does nothing while the setting is empty.
/// </summary>
public sealed class LocalDuplicateFilter : IAsyncActionFilter
{
    private readonly TitleKeys _titles;

    public LocalDuplicateFilter(TitleKeys titles) => _titles = titles;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (IsListed(action)
            && Plugin.Instance?.Configuration is { } config
            && done.Result is ObjectResult { Value: QueryResult<BaseItemDto> { Items.Count: > 1 } result } answer
            && (!IsLatestFirst(action) || SearchDedupFilter.WholeAnswer(context, result))
            && _titles.Scope(config) is { Local: not null } scope)
        {
            var kept = Keep(result.Items.Select(dto => (dto, scope.Of(TitleOf(dto)))).ToList(), IsLatestFirst(action), IsResume(action));
            if (kept.Count < result.Items.Count)
            {
                answer.Value = new QueryResult<BaseItemDto>(result.StartIndex, Math.Max(kept.Count, result.TotalRecordCount - (result.Items.Count - kept.Count)), kept);
            }
        }
    }

    /// <summary>"Next Up", "Continue watching", "More like this" and the suggestions.</summary>
    internal static bool IsListed(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetNextUp" }
            or { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" }
            or { ControllerName: "Library", ActionName: "GetSimilarItems" }
            or { ControllerName: "Suggestions", ActionName: "GetSuggestions" or "GetSuggestionsLegacy" };

    /// <summary>The lists Jellyfin orders by when each title was last played: "Next Up" and "Continue watching".</summary>
    internal static bool IsLatestFirst(ControllerActionDescriptor? action)
        => action is { ControllerName: "TvShows", ActionName: "GetNextUp" } or { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" };

    /// <summary>"Continue watching": every item is something the person is in the middle of.</summary>
    internal static bool IsResume(ControllerActionDescriptor? action)
        => action is { ControllerName: "Items", ActionName: "GetResumeItems" or "GetResumeItemsLegacy" };

    /// <summary>The title an item belongs to: its series for an episode or a season, else itself.</summary>
    internal static Guid TitleOf(BaseItemDto dto)
        => dto.Type is BaseItemKind.Episode or BaseItemKind.Season && dto.SeriesId is { } series ? series : dto.Id;

    /// <summary>
    /// The items with a title that is there as a local copy and as the portal's shown once, in their order. Latest
    /// first: the copy listed first stays (it is the one watched last). Otherwise the portal's stays. Two copies of the
    /// same kind are never touched, and in "Continue watching" (<paramref name="sameEpisodeOnly"/>) neither are two
    /// different episodes of a show: each is something the person is in the middle of.
    /// </summary>
    internal static IReadOnlyList<BaseItemDto> Keep(IReadOnlyList<(BaseItemDto Item, TitleKeys.Title Title)> items, bool latestFirst, bool sameEpisodeOnly = false)
    {
        var kept = new List<(BaseItemDto Item, TitleKeys.Title Title)>(items.Count);
        foreach (var (item, title) in items)
        {
            bool Other((BaseItemDto Item, TitleKeys.Title Title) other)
                => other.Title.Local != title.Local
                   && (title.Local ? TitleKeys.Same(title, other.Title) : TitleKeys.Same(other.Title, title))
                   && (!sameEpisodeOnly || (other.Item.ParentIndexNumber == item.ParentIndexNumber && other.Item.IndexNumber == item.IndexNumber));

            // Latest first: against the ones kept so far only -- a copy already left out doesn't take the kept copy's
            // later episodes with it.
            var dropped = title.Keys.Count > 0 && (latestFirst ? kept.Any(Other) : title.Local && items.Any(Other));
            if (!dropped)
            {
                kept.Add((item, title));
            }
        }

        return kept.Select(k => k.Item).ToList();
    }
}
