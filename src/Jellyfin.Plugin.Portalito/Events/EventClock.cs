using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Events;

/// <summary>
/// Keeps the featured events (<see cref="FeaturedEvents"/>) in step with the clock, every <see cref="Every"/>:
/// <list type="bullet">
/// <item>while an event shows, its picture is the channel item's backdrop and thumb, so the web banner and Wholphin's
/// header show the match, not just the channel's logo; when it ends the picture comes off;</item>
/// <item>at its start, an event marked to notify sends a short notice to everyone in the app it is for who isn't
/// watching anything (a toast in Wholphin and the Android TV app, a notification on the web);</item>
/// <item>a week after its end, it is dropped with its picture.</item>
/// </list>
/// Which events show is decided by the "Destacados" endpoint from the time itself; this only does the side effects.
/// </summary>
public sealed class EventClock : IHostedService, IDisposable
{
    /// <summary>How often the clock looks.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    /// <summary>How long a notice stays on a web client (the TV apps show theirs for a few seconds whatever this says).</summary>
    public const int NoticeMs = 20000;

    private readonly FeaturedEvents _events;
    private readonly ILibraryManager _library;
    private readonly ISessionManager _sessions;
    private readonly IUserManager _users;
    private readonly ILogger<EventClock> _logger;
    private readonly SemaphoreSlim _running = new(1, 1);
    private Timer? _timer;

    public EventClock(FeaturedEvents events, ILibraryManager library, ISessionManager sessions, IUserManager users, ILogger<EventClock> logger)
    {
        _events = events;
        _library = library;
        _sessions = sessions;
        _users = users;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(20), Every);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _running.Dispose();
    }

    /// <summary>The timer's look at every event: skipped when one is already running. Never throws.</summary>
    public async Task TickAsync()
    {
        if (!await _running.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await StepAllAsync().ConfigureAwait(false);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="change"/> (an administrator's save or removal) and then a look at every event, with the timer
    /// kept out meanwhile: a look can't put back a picture a removal just took off.
    /// </summary>
    public async Task<T> ExclusiveAsync<T>(Func<Task<T>> change)
    {
        await _running.WaitAsync().ConfigureAwait(false);
        try
        {
            var result = await change().ConfigureAwait(false);
            await StepAllAsync().ConfigureAwait(false);
            return result;
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task StepAllAsync()
    {
        {
            var now = DateTimeOffset.UtcNow;
            var all = _events.All;
            var counting = FeaturedEvents.OnePerChannel(all.Where(e => e.ShownAt(now)), now).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

            // Off first, then on: on a shared channel the ending event's picture comes off before the next one's goes on.
            foreach (var featured in all.OrderBy(e => counting.Contains(e.Id)))
            {
                try
                {
                    await StepAsync(featured, now, counting.Contains(featured.Id)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Events: {Event} couldn't be updated; trying again shortly", featured.Title);
                }
            }
        }
    }

    private async Task StepAsync(FeaturedEvent featured, DateTimeOffset now, bool shown)
    {
        // Put on when it starts showing, and again if something took it off the channel meanwhile (a guide refresh).
        if (shown && (!featured.Applied || !HasPicture(featured)))
        {
            var first = !featured.Applied;
            if (await PutPictureAsync(featured, true).ConfigureAwait(false) && first)
            {
                _events.Update(featured.Id, e => e with { Applied = true });
                _logger.LogInformation("Events: {Event} is in Destacados now (until {End})", featured.Title, featured.End.ToOffset(FeaturedEvents.DefaultOffset).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        else if (!shown && featured.Applied)
        {
            await PutPictureAsync(featured, false).ConfigureAwait(false);
            _events.Update(featured.Id, e => e with { Applied = false });
            _logger.LogInformation("Events: {Event} left Destacados", featured.Title);
        }

        if (featured.Notify && !featured.Notified && now >= featured.Start && now < featured.End)
        {
            var sent = await NotifyAsync(featured, onlyIdle: true).ConfigureAwait(false);
            _events.Update(featured.Id, e => e with { Notified = true });
            _logger.LogInformation("Events: {Event} started; notice sent to {Sessions} sessions", featured.Title, sent);
        }

        if (now - featured.End > FeaturedEvents.KeepAfterEnd)
        {
            await RemoveUnlockedAsync(featured.Id).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the event's picture is the channel item's backdrop right now.</summary>
    private bool HasPicture(FeaturedEvent featured)
        => _events.ImagePath(featured) is { } path
           && _library.GetItemById(featured.ChannelItemId) is BaseItem item
           && item.GetImages(ImageType.Backdrop).Any(i => string.Equals(i.Path, path, StringComparison.Ordinal));

    /// <summary>Removes an event, taking its picture off the channel and deleting it (for an administrator: see <see cref="ExclusiveAsync"/>).</summary>
    public Task<FeaturedEvent?> RemoveAsync(string id) => ExclusiveAsync(() => RemoveUnlockedAsync(id));

    /// <summary>Removes an event; the caller holds the clock (<see cref="ExclusiveAsync"/>, or a look).</summary>
    public async Task<FeaturedEvent?> RemoveUnlockedAsync(string id)
    {
        if (_events.Get(id) is not { } featured)
        {
            return null;
        }

        await PutPictureAsync(featured, false).ConfigureAwait(false);
        _events.Remove(id);
        if (_events.ImagePath(featured) is { } path && File.Exists(path) && !_events.All.Any(e => e.Image == featured.Image))
        {
            File.Delete(path);
        }

        return featured;
    }

    /// <summary>
    /// Sends the event's notice to the sessions of the people it is for (with <paramref name="onlyIdle"/>, only those
    /// not watching anything), active in the last 10 minutes. Returns how many got it.
    /// </summary>
    public async Task<int> NotifyAsync(FeaturedEvent featured, bool onlyIdle)
    {
        var sent = 0;
        var since = DateTime.UtcNow.AddMinutes(-10);
        foreach (var session in _sessions.Sessions.ToList())
        {
            // Only a client with a live connection can show it (a web client without its socket can't).
            if (session.UserId == Guid.Empty || !session.SupportsRemoteControl || session.LastActivityDate < since || (onlyIdle && session.NowPlayingItem is not null)
                || !featured.IsFor(session.UserName ?? string.Empty)
                || _users.GetUserById(session.UserId) is not { } user || !user.HasPermission(PermissionKind.EnableLiveTvAccess))
            {
                continue;
            }

            try
            {
                await _sessions.SendMessageCommand(
                    null,
                    session.Id,
                    new MessageCommand { Header = "En vivo", Text = Notice(featured), TimeoutMs = NoticeMs },
                    CancellationToken.None).ConfigureAwait(false);
                sent++;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Events: no notice for session {Session}", session.Id);
            }
        }

        return sent;
    }

    /// <summary>
    /// The notice's text: "En vivo: Final: Santa Fe vs. Bucaramanga · Win Sports+ · está en Destacados" (the web shows the
    /// text alone, without the header).
    /// </summary>
    public static string Notice(FeaturedEvent featured)
        => "En vivo: " + featured.Title + (string.IsNullOrWhiteSpace(featured.Subtitle) ? string.Empty : " · " + featured.Subtitle) + " · está en Destacados";

    /// <summary>
    /// Puts the event's picture on its channel item as backdrop and thumb (<paramref name="on"/>), or takes it off (only
    /// that picture: any other image of the channel stays). Returns whether the item was found.
    /// </summary>
    public async Task<bool> PutPictureAsync(FeaturedEvent featured, bool on)
    {
        if (_library.GetItemById(featured.ChannelItemId) is not BaseItem item)
        {
            _logger.LogWarning("Events: the channel of {Event} ({Channel}) is gone", featured.Title, featured.Channel);
            return false;
        }

        var path = _events.ImagePath(featured);
        var changed = false;
        foreach (var type in new[] { ImageType.Backdrop, ImageType.Thumb })
        {
            var ours = item.GetImages(type).Where(i => path is not null && string.Equals(i.Path, path, StringComparison.Ordinal)).ToList();
            // A thumb of the channel's own stays: the event's goes on only where there is none.
            if (on && type == ImageType.Thumb && item.GetImages(type).Any(i => !string.Equals(i.Path, path, StringComparison.Ordinal)))
            {
                continue;
            }

            if (on && path is not null && File.Exists(path))
            {
                // Its own picture first: a backdrop the channel already had moves after it.
                foreach (var old in ours)
                {
                    item.RemoveImage(old);
                }

                var others = item.GetImages(type).ToList();
                foreach (var other in others)
                {
                    item.RemoveImage(other);
                }

                item.SetImagePath(type, 0, new MediaBrowser.Model.IO.FileSystemMetadata { FullName = path, LastWriteTimeUtc = File.GetLastWriteTimeUtc(path), Exists = true });
                for (var i = 0; i < others.Count && type == ImageType.Backdrop; i++)
                {
                    item.AddImage(others[i]);
                }

                changed = true;
            }
            else if (!on && ours.Count > 0)
            {
                foreach (var old in ours)
                {
                    item.RemoveImage(old);
                }

                changed = true;
            }
        }

        if (changed)
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }
}
