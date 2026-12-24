using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Recent;
using Jellyfin.Plugin.Portalito.Tv;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// What the family's Android TV app shows, for the person asking (their session says who, never a parameter): the coming
/// events, the main channels with their live pictures, and the administrator's notice. Read from what the plugin already
/// keeps (<see cref="FeaturedEvents"/>, the cards of <c>LiveThumbChannels</c>, the live checks).
/// </summary>
[ApiController]
[Authorize]
[Route("Portalito/Tv")]
public class PortalitoTvController : ControllerBase
{
    /// <summary>The claim Jellyfin's auth handler puts the caller's user id in (<c>Jellyfin.Api InternalClaimTypes.UserId</c>).</summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    /// <summary>How long the main channels are kept: every TV asks for the same ones, and finding them reads the libraries' folders.</summary>
    private static readonly TimeSpan MainsKept = TimeSpan.FromMinutes(1);

    private static (DateTimeOffset At, string Key, IReadOnlyList<Main> Mains) _mains = (DateTimeOffset.MinValue, string.Empty, Array.Empty<Main>());

    private readonly FeaturedEvents _events;
    private readonly LiveCheckStore _checks;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IDtoService _dto;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<PortalitoTvController> _logger;

    public PortalitoTvController(FeaturedEvents events, LiveCheckStore checks, ILibraryManager library, IUserManager users, IDtoService dto, IApplicationPaths paths, ILogger<PortalitoTvController> logger)
    {
        _events = events;
        _checks = checks;
        _library = library;
        _users = users;
        _dto = dto;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>A main channel: its file, the name to show, and the programme on now.</summary>
    private sealed record Main(string File, string Name, string? Program);

    /// <summary>The caller's TV home. Only channels they can see (<see cref="EventClock.CanSee"/>).</summary>
    [HttpGet("Home")]
    public ActionResult<TvHomeAnswer> Home()
    {
        if (!Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var userId) || _users.GetUserById(userId) is not { } user)
        {
            return StatusCode(StatusCodes.Status401Unauthorized);
        }

        if (Plugin.Instance?.Configuration is not { } config)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var now = DateTimeOffset.UtcNow;
        var events = TvHome.Upcoming(_events.All, now, user.Username)
            .Select(e => Seen(user, () => _library.GetItemById(e.ChannelItemId)) is { } channel
                ? new TvEvent(e.Title, e.Subtitle, e.Start, e.End, channel.Id, channel.ImageType, channel.ImageTag)
                : null)
            .OfType<TvEvent>()
            .Take(TvHome.MaxEvents)
            .ToList();
        var live = Mains(config, now)
            .Select(m => Seen(user, () => _library.FindByPath(m.File, false)) is { } channel
                ? new TvLiveChannel(channel.Id, m.Name, m.Program, channel.ImageType, channel.ImageTag)
                : null)
            .OfType<TvLiveChannel>()
            .ToList();
        return new TvHomeAnswer(TvHome.Version, now, TvHome.Notice(config.TvNotice), events, live);
    }

    private IReadOnlyList<Main> Mains(Configuration.PluginConfiguration config, DateTimeOffset now)
    {
        try
        {
            var root = RecentLibraries.LiveRoot(config, _paths.DataPath);
            var key = root + '\u001f' + config.LiveThumbChannels;
            var kept = _mains;
            if (kept.Key == key && now - kept.At < MainsKept)
            {
                return kept.Mains;
            }

            var checks = _checks.All;
            var guide = Path.Combine(_paths.DataPath, "portalito", LiveThumbs.PublicGuideFile);
            var files = LiveThumbs.AllFiles(root);
            var mains = TvHome.Working(LiveThumbs.MainFeeds(PortalitoLiveController.CachedChannels(root), config.LiveThumbChannels, checks), checks)
                .Select(m => files.FirstOrDefault(f => f.Code == m.Code && f.Folder == m.Folder) is { } file
                    ? new Main(file.Stem + ".strm", LiveThumbs.DisplayName(m.Name), LiveThumbs.OnNow(LiveThumbs.PublicGuide(guide, m.Name), now))
                    : null)
                .OfType<Main>()
                .ToList();
            _mains = (now, key, mains);
            return mains;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The events still show.
            _logger.LogWarning("TV home: couldn't read the live channels ({Reason})", ex.Message);
            return Array.Empty<Main>();
        }
    }

    /// <summary>The item, when <paramref name="user"/> can see it, with its wide picture (else its primary one). One item failing costs only itself.</summary>
    private (Guid Id, string? ImageType, string? ImageTag)? Seen(User user, Func<BaseItem?> find)
    {
        try
        {
            if (find() is not { } item || !EventClock.CanSee(user, item))
            {
                return null;
            }

            var tags = _dto.GetBaseItemDto(item, new DtoOptions(false) { EnableImages = true, EnableUserData = false }, user).ImageTags;
            foreach (var type in new[] { ImageType.Thumb, ImageType.Primary })
            {
                if (tags is not null && tags.TryGetValue(type, out var tag))
                {
                    return (item.Id, type.ToString(), tag);
                }
            }

            return (item.Id, null, null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TV home: couldn't read a channel for {User}", user.Username);
            return null;
        }
    }
}
