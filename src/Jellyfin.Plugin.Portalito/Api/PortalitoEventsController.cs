using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Events;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>What an administrator sends to add or change a featured event (<see cref="FeaturedEvent"/>).</summary>
public sealed record EventRequest
{
    public string Title { get; init; } = string.Empty;

    public string? Subtitle { get; init; }

    /// <summary>Gets the live channel's name as Jellyfin lists it.</summary>
    public string Channel { get; init; } = string.Empty;

    /// <summary>
    /// Gets the channel's item id, when the caller already knows it (an automatic run): a Live TV channel, or a channel of
    /// one of the plugin's "En vivo" libraries (an IPTV channel). Wins over <see cref="Channel"/>.
    /// </summary>
    public Guid? ChannelId { get; init; }

    /// <summary>Gets other names to try, in order, when <see cref="Channel"/> isn't found.</summary>
    public IReadOnlyList<string>? Aliases { get; init; }

    /// <summary>Gets the start: <c>yyyy-MM-dd HH:mm</c> in Colombia's time, or ISO 8601 with an offset.</summary>
    public string Start { get; init; } = string.Empty;

    /// <summary>Gets the end, like <see cref="Start"/>.</summary>
    public string End { get; init; } = string.Empty;

    public int? LeadMinutes { get; init; }

    public IReadOnlyList<string>? Users { get; init; }

    public bool Notify { get; init; }

    public EventArt? Art { get; init; }
}

/// <summary>A channel an event can go on: its item, name, library, and whether it's a Live TV channel (owner-only on most servers).</summary>
public sealed record EventChannel(Guid Id, string Name, string Library, bool LiveTv);

/// <summary>
/// The featured events (<see cref="FeaturedEvents"/>), for administrators: list, add or change (the picture is made and
/// the channel checked right then), remove, send the notice now, and see the picture. Nothing here runs a library sync;
/// "Destacados" shows an event from its time alone (<see cref="PortalitoForYouController"/>).
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Portalito/Events")]
public class PortalitoEventsController : ControllerBase
{
    private readonly FeaturedEvents _events;
    private readonly EventClock _clock;
    private readonly EventPictures _pictures;
    private readonly ILibraryManager _library;
    private readonly MediaBrowser.Common.Configuration.IApplicationPaths _paths;
    private readonly ILogger<PortalitoEventsController> _logger;

    public PortalitoEventsController(FeaturedEvents events, EventClock clock, EventPictures pictures, ILibraryManager library, MediaBrowser.Common.Configuration.IApplicationPaths paths, ILogger<PortalitoEventsController> logger)
    {
        _paths = paths;
        _events = events;
        _clock = clock;
        _pictures = pictures;
        _library = library;
        _logger = logger;
    }

    /// <summary>Every event, soonest first, with whether it shows right now.</summary>
    [HttpGet]
    public ActionResult<IEnumerable<object>> List()
    {
        var now = DateTimeOffset.UtcNow;
        return Ok(_events.All.Select(e => new { Event = e, ShowingNow = e.ShownAt(now) }));
    }

    /// <summary>Adds an event, or replaces the one with the same title and start. 400 with the reason when it can't.</summary>
    [HttpPost]
    public async Task<ActionResult<FeaturedEvent>> Put([FromBody] EventRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            return BadRequest("A title is needed.");
        }

        if (FeaturedEvents.ParseTime(request.Start) is not { } start || FeaturedEvents.ParseTime(request.End) is not { } end || end <= start)
        {
            return BadRequest("Start and end must read as yyyy-MM-dd HH:mm (Colombia) or ISO 8601 with an offset, the end after the start.");
        }

        var names = new[] { request.Channel }.Concat(request.Aliases ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        // An id gone stale (the channel renamed in the IPTV list since) still finds it by name.
        if (((request.ChannelId is { } channelId ? ById(channelId) : null) ?? (names.Count > 0 ? FindChannel(names) : null)) is not { } channel)
        {
            var asked = names.Select(n => "\"" + n + "\"").Concat(request.ChannelId is { } wanted ? new[] { "id " + wanted.ToString("N", System.Globalization.CultureInfo.InvariantCulture) } : Array.Empty<string>());
            return BadRequest($"No live channel {string.Join(" / ", asked)}.");
        }

        // A portal Live TV channel with an "En vivo" copy: the event goes on the copy, which people without Live TV see.
        try
        {
            if (Plugin.Instance?.Configuration is { } settings
                && LiveCopies.Of(_library, Recent.RecentLibraries.LiveRoot(settings, _paths.DataPath), channel) is { } copy)
            {
                _logger.LogInformation("Events: {Title} goes on the \"En vivo\" copy of {Channel}, which everyone sees", request.Title, channel.Name);
                channel = copy;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Saved on the Live TV channel then; the clock moves it to the copy later (EventClock.MoveToCopyAsync).
            _logger.LogWarning("Events: couldn't look for the \"En vivo\" copy of {Channel} ({Reason})", channel.Name, ex.Message);
        }

        var id = FeaturedEvents.MakeId(request.Title, start);
        var (live, soon, source) = await _pictures.MakeAsync(request.Art ?? new EventArt(), channel, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(_events.ImageFolder);

        // New file names each time: clients cache images by tag, and a changed picture must look new.
        var stamp = id + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var image = stamp + ".jpg";
        var imageSoon = stamp + "-proximo.jpg";
        await System.IO.File.WriteAllBytesAsync(Path.Combine(_events.ImageFolder, image), live, cancellationToken).ConfigureAwait(false);
        await System.IO.File.WriteAllBytesAsync(Path.Combine(_events.ImageFolder, imageSoon), soon, cancellationToken).ConfigureAwait(false);

        var featured = new FeaturedEvent
        {
            Id = id,
            Title = request.Title.Trim(),
            Subtitle = string.IsNullOrWhiteSpace(request.Subtitle) ? null : request.Subtitle.Trim(),
            Channel = channel.Name,
            ChannelItemId = channel.Id,
            Start = start,
            End = end,
            LeadMinutes = Math.Clamp(request.LeadMinutes ?? FeaturedEvents.DefaultLeadMinutes, 0, 24 * 60),
            Users = (request.Users ?? Array.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList(),
            Notify = request.Notify,
            Image = image,
            ImageSoon = imageSoon,
            ImageSource = source,
        };
        var day = start.ToOffset(FeaturedEvents.DefaultOffset).Date;
        await _clock.ExclusiveAsync(async () =>
        {
            // Replacing one -- the same id, or the same title the same day with a corrected time: its picture comes off
            // the channel first. A notice already sent isn't sent again for the same start.
            foreach (var previous in _events.All.Where(e => e.Id == id || (string.Equals(e.Title, featured.Title, StringComparison.OrdinalIgnoreCase) && e.Start.ToOffset(FeaturedEvents.DefaultOffset).Date == day)).ToList())
            {
                if (previous.Start == featured.Start && previous.Notified)
                {
                    featured = featured with { Notified = true };
                }

                await _clock.RemoveUnlockedAsync(previous.Id).ConfigureAwait(false);
            }

            _events.Put(featured);
            return true;
        }).ConfigureAwait(false);
        _logger.LogInformation("Events: saved {Event} on {Channel}, {Start} to {End} (picture from {Source})", featured.Title, featured.Channel, start, end, source);
        return Ok(_events.Get(id));
    }

    /// <summary>Removes an event (its picture comes off the channel at once).</summary>
    [HttpDelete("{id}")]
    public async Task<ActionResult> Delete([FromRoute] string id)
        => await _clock.RemoveAsync(id).ConfigureAwait(false) is null ? NotFound() : NoContent();

    /// <summary>Sends the event's notice now: to everyone it is for in the app, or (<paramref name="idleOnly"/>) only to those watching nothing.</summary>
    [HttpPost("{id}/Notify")]
    public async Task<ActionResult<int>> Notify([FromRoute] string id, [FromQuery] bool idleOnly = true)
        => _events.Get(id) is { } featured ? Ok(await _clock.NotifyAsync(featured, idleOnly).ConfigureAwait(false)) : NotFound();

    /// <summary>The event's picture, to check it before it shows.</summary>
    [HttpGet("{id}/Image")]
    [Produces("image/jpeg")]
    public ActionResult Image([FromRoute] string id, [FromQuery] bool soon = false)
        => _events.Get(id) is { } featured && (soon ? _events.ImagePaths(featured).LastOrDefault() : _events.ImagePath(featured)) is { } path && System.IO.File.Exists(path)
            ? PhysicalFile(path, "image/jpeg")
            : NotFound();

    /// <summary>
    /// The channels an event can go on, for the "Sports" page: every channel of an "En vivo" library (everyone sees
    /// those), with its library, then Live TV's channels (only people with Live TV access see those), by name.
    /// </summary>
    [HttpGet("Channels")]
    public ActionResult<IEnumerable<EventChannel>> Channels()
    {
        var libraries = _library.GetVirtualFolders()
            .SelectMany(f => (f.Locations ?? Array.Empty<string>()).Select(l => (Path: l.TrimEnd(Path.DirectorySeparatorChar), f.Name)))
            .Where(l => l.Path.Length > 0)
            .ToList();
        string Library(string? path) => path is { Length: > 0 }
            ? libraries.Where(l => path.StartsWith(l.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal)).OrderByDescending(l => l.Path.Length).Select(l => l.Name).FirstOrDefault() ?? string.Empty
            : string.Empty;

        var copies = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Video } })
            .Where(IsLiveCopy)
            .Select(i => new EventChannel(i.Id, i.Name ?? string.Empty, Library(i.Path), false))
            .OrderBy(c => c.Library, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase);
        var liveTv = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.TvChannel } })
            .Select(i => new EventChannel(i.Id, i.Name ?? string.Empty, "Live TV", true))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase);
        return Ok(copies.Concat(liveTv).Where(c => c.Name.Length > 0).ToList());
    }

    /// <summary>The item <paramref name="id"/>, when it's a live channel: Live TV's, or one in an "En vivo" library.</summary>
    private BaseItem? ById(Guid id)
        => _library.GetItemById(id) is { } item && (item.GetBaseItemKind() == BaseItemKind.TvChannel || IsLiveCopy(item)) ? item : null;

    /// <summary>Whether <paramref name="item"/> is a channel the plugin wrote into one of its "En vivo" libraries (IPTV included).</summary>
    private bool IsLiveCopy(BaseItem item)
        => item.GetBaseItemKind() == BaseItemKind.Video
           && Plugin.Instance?.Configuration is { } config
           && item.Path is { Length: > 0 } path
           && path.StartsWith(Recent.RecentLibraries.LiveRoot(config, _paths.DataPath) + Path.DirectorySeparatorChar, StringComparison.Ordinal)

           // Not an event's card in "Hoy en vivo": a copy of a channel, under the event's title.
           && !path.StartsWith(Recent.RecentLibraries.TodayRoot(config, _paths.DataPath) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>
    /// The first live channel whose name is one of <paramref name="names"/> (in their order, any case): a Live TV channel,
    /// else a channel of an "En vivo" library (an IPTV channel the portal doesn't carry). A Live TV channel found here is
    /// then swapped for its "En vivo" copy when it has one (<see cref="LiveCopies"/>).
    /// </summary>
    private BaseItem? FindChannel(IReadOnlyList<string> names)
    {
        var channels = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.TvChannel } })
            .Concat(_library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Video } }).Where(IsLiveCopy))
            .ToList();
        foreach (var name in names)
        {
            if (channels.FirstOrDefault(c => string.Equals(c.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
