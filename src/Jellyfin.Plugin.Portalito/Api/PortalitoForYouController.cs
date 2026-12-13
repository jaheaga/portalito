using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// The calling user's own "Para ti" titles, best first, as Jellyfin's ordinary item list -- what a client home row
/// defined once for everyone reads (Wholphin's "CustomEndpoint" row: it calls a server path with the user's session).
/// Each person gets theirs: the library is looked up from who is asking, never from a parameter.
/// </summary>
[ApiController]
[Authorize]
[Route("Portalito/ForYou")]
public class PortalitoForYouController : ControllerBase
{
    /// <summary>The claim Jellyfin's auth handler puts the caller's user id in (<c>Jellyfin.Api InternalClaimTypes.UserId</c>).</summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IDtoService _dto;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<PortalitoForYouController> _logger;
    private readonly BecauseYouWatched _because;
    private readonly Events.FeaturedEvents _events;

    public PortalitoForYouController(ILibraryManager library, IUserManager users, IDtoService dto, IApplicationPaths paths, ILogger<PortalitoForYouController> logger, BecauseYouWatched because, Events.FeaturedEvents events)
    {
        _events = events;
        _because = because;
        _library = library;
        _users = users;
        _dto = dto;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Up to <paramref name="limit"/> titles of the caller's "Para ti" library, in the row's order (the place each was
    /// given, kept as its date added), leaving out what they already watched (a movie, or a series with every episode
    /// watched) -- as the web client's home rows do -- from <paramref name="startIndex"/> on ("Destacados" shows the first
    /// ones, the "Para ti" row the rest). Empty when they have none yet. Extra query parameters a client sends are ignored.
    /// With <paramref name="events"/> ("Destacados" asks for them), the featured events showing now for the caller
    /// (<see cref="Events.FeaturedEvents"/>) come first, each its live channel under the event's title, on top of the
    /// <paramref name="limit"/> titles -- so "Para ti", which starts after them, skips none.
    /// </summary>
    [HttpGet]
    public ActionResult<QueryResult<BaseItemDto>> Get([FromQuery] int limit = ForYou.Cap, [FromQuery] int startIndex = 0, [FromQuery] bool events = false)
    {
        if (!Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var userId) || _users.GetUserById(userId) is not { } user)
        {
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        if (Plugin.Instance?.Configuration is not { } config)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var spec = RecentLibraries.ForYou(new ForYouUser(user.Id, user.Username));
        var root = Path.Combine(RecentLibraries.ForYouRoot(config, _paths.DataPath), user.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        var live = events && startIndex <= 0 ? SafeEventItems(user) : new List<BaseItemDto>();
        if (new FollowLibrary(_library, _users, _logger, spec).Find(root) is not { } library)
        {
            return new QueryResult<BaseItemDto>(0, live.Count, live);
        }

        var items = _library.GetItemList(new InternalItemsQuery(user)
        {
            AncestorIds = new[] { library.Id },
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series },
            Recursive = true,
            OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
        });
        var options = new DtoOptions
        {
            Fields = new[] { ItemFields.PrimaryImageAspectRatio, ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated },
            EnableImages = true,
            EnableUserData = true,
        };

        // Watched is judged on the DTO: a series' "played" is worked out from its episodes there.
        var unwatched = _dto.GetBaseItemDtos(items, options, user)
            .Where(d => d.UserData?.Played != true)
            .ToList();
        var start = Math.Max(startIndex, 0);
        var dtos = unwatched
            .Skip(start)
            .Take(Math.Clamp(limit, 1, 100))
            .ToList();
        // QueryResult is (startIndex, totalRecordCount, items): the total is the full filtered count, not the page
        // length, so a client can page past the first window.
        return new QueryResult<BaseItemDto>(start, unwatched.Count + live.Count, live.Concat(dtos).ToList());
    }

    /// <summary>
    /// The featured events showing now for <paramref name="user"/>, as their channels' items under the events' titles and
    /// lines (the picture is on the channel item while the event shows, <see cref="Events.EventClock"/>). None for someone
    /// without live TV, or for a channel they can't see.
    /// </summary>
    private List<BaseItemDto> SafeEventItems(Jellyfin.Database.Implementations.Entities.User user)
    {
        // An event must never cost anyone their home.
        try
        {
            return EventItems(user);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Events: couldn't list the events for {User}", user.Username);
            return new List<BaseItemDto>();
        }
    }

    private List<BaseItemDto> EventItems(Jellyfin.Database.Implementations.Entities.User user)
    {
        var list = new List<BaseItemDto>();
        if (!Jellyfin.Data.UserEntityExtensions.HasPermission(user, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableLiveTvAccess))
        {
            return list;
        }

        var options = new DtoOptions
        {
            Fields = new[] { ItemFields.PrimaryImageAspectRatio, ItemFields.Overview },
            EnableImages = true,
            EnableUserData = true,
        };
        foreach (var featured in _events.Shown(DateTimeOffset.UtcNow, user.Username))
        {
            if (_library.GetItemById(featured.ChannelItemId) is not { } channel || !channel.IsVisible(user))
            {
                continue;
            }

            var dto = _dto.GetBaseItemDto(channel, options, user);
            dto.Name = featured.Title;

            // When it starts: the web banner says "EN VIVO" from then, the time before. Marked live, so a channel from
            // an "En vivo" library (a video) reads as one too.
            dto.StartDate = featured.Start.UtcDateTime;
            dto.IsLive = true;
            dto.Overview = string.IsNullOrWhiteSpace(featured.Subtitle) ? "En vivo por " + featured.Channel : featured.Subtitle;
            list.Add(dto);
        }

        return list;
    }

    /// <summary>
    /// One of the caller's "Porque viste X" rows (<see cref="BecauseYouWatched"/>), by place: what a Wholphin row reads
    /// (its title comes with the home, <see cref="Web.WholphinHome"/>). Read from the same kept rows the home was built
    /// from (<see cref="BecauseYouWatched.RowsIfReady"/>), by slot and title so a row's titles always match its title;
    /// old or missing rows are worked out again in the background.
    /// Empty when there's no such row.
    /// </summary>
    [HttpGet("~/Portalito/BecauseYouWatched")]
    public ActionResult<QueryResult<BaseItemDto>> Because([FromQuery] int slot, [FromQuery] string? title = null)
    {
        if (Caller() is not { } user)
        {
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        var row = Plugin.Instance?.Configuration.BecauseYouWatchedRows == true ? _because.Row(user, slot, title) : null;
        var dtos = row is null ? new List<BaseItemDto>() : Dtos(row.Items, user);
        return new QueryResult<BaseItemDto>(0, dtos.Count, dtos);
    }

    /// <summary>How long the web home waits for a person's first rows to be worked out.</summary>
    private static readonly TimeSpan RowsWait = TimeSpan.FromSeconds(3);

    /// <summary>All the caller's "Porque viste X" rows with their titles: what the web client's home adds.</summary>
    [HttpGet("~/Portalito/BecauseYouWatched/Rows")]
    public async Task<ActionResult<IReadOnlyList<BecauseRowDto>>> BecauseRows(CancellationToken cancellationToken)
    {
        if (Caller() is not { } user)
        {
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        // Never waits on a whole build: the rows known, refreshed in the background, or what a first build brings in a few seconds.
        var rows = Plugin.Instance?.Configuration.BecauseYouWatchedRows == true ? await _because.RowsWithinAsync(user, RowsWait, cancellationToken).ConfigureAwait(false) : Array.Empty<BecauseRow>();
        return rows.Select(r => new BecauseRowDto(r.Title, Dtos(r.Items, user))).ToList();
    }

    private Jellyfin.Database.Implementations.Entities.User? Caller()
        => Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var userId) ? _users.GetUserById(userId) : null;

    private List<BaseItemDto> Dtos(IEnumerable<Guid> ids, Jellyfin.Database.Implementations.Entities.User user)
    {
        // Only what this person may open: their libraries, blocked tags and parental limit. A query by ids skips the library
        // check, so each title is checked on its own too (IsVisibleStandalone walks up to its library).
        var wanted = ids.ToList();
        if (wanted.Count == 0)
        {
            return new List<BaseItemDto>();
        }

        var allowed = _library.GetItemList(new InternalItemsQuery(user) { ItemIds = wanted.ToArray(), Recursive = true })
            .Where(i => i.IsVisibleStandalone(user))
            .ToDictionary(i => i.Id);
        var items = wanted.Select(id => allowed.GetValueOrDefault(id)).OfType<BaseItem>().ToList();
        var options = new DtoOptions
        {
            Fields = new[] { ItemFields.PrimaryImageAspectRatio, ItemFields.Overview, ItemFields.Genres },
            EnableImages = true,
            EnableUserData = true,
        };
        return _dto.GetBaseItemDtos(items, options, user).ToList();
    }
}

/// <summary>A "Porque viste X" row as the web client's home reads it.</summary>
public sealed record BecauseRowDto(string Title, IReadOnlyList<BaseItemDto> Items);
