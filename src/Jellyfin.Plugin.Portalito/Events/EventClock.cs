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
    private readonly MediaBrowser.Common.Configuration.IApplicationPaths _paths;
    private readonly SemaphoreSlim _running = new(1, 1);

    // Events on a Live TV channel looked at for an "En vivo" copy, and when: one folder listing per event every
    // CopyLookEvery, not every step.
    private static readonly TimeSpan CopyLookEvery = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _copyLooked = new(StringComparer.Ordinal);
    private Timer? _timer;

    private readonly TodayRow? _today;
    private readonly MediaBrowser.Model.Tasks.ITaskManager? _tasks;

    /// <summary>How long before an event its channel is checked (<see cref="Live.LiveCheckTask.CheckOneAsync"/>).</summary>
    public static readonly TimeSpan CheckBefore = TimeSpan.FromMinutes(60);

    // The events whose channel was checked before the start, so it's done once.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _checked = new(StringComparer.Ordinal);

    public EventClock(FeaturedEvents events, ILibraryManager library, ISessionManager sessions, IUserManager users, ILogger<EventClock> logger, MediaBrowser.Common.Configuration.IApplicationPaths paths, TodayRow? today = null, MediaBrowser.Model.Tasks.ITaskManager? tasks = null)
    {
        _today = today;
        _tasks = tasks;
        _paths = paths;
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
            // Events saved on a Live TV channel before it went on its copy (or before the copy existed) move first.
            foreach (var featured in _events.All)
            {
                try
                {
                    await MoveToCopyAsync(featured).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Events: {Event} couldn't be moved to its \"En vivo\" channel", featured.Title);
                }
            }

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

            // An hour before each event, its channel is checked (in the background: a check takes seconds). Events gone
            // are forgotten, so a long-running server doesn't keep them.
            foreach (var gone in _checked.Keys.Where(id => all.All(e => e.Id != id)).ToList())
            {
                _checked.TryRemove(gone, out _);
            }

            foreach (var featured in all.Where(e => now >= e.Start - CheckBefore && now < e.Start - CheckBefore + TimeSpan.FromMinutes(15)))
            {
                if (_checked.TryAdd(featured.Id, 0))
                {
                    _ = CheckChannelAsync(featured);
                }
            }

            // The "Hoy en vivo" row follows the same look (it never throws).
            if (_today is not null)
            {
                await _today.SyncAsync(now, _paths.DataPath, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task StepAsync(FeaturedEvent featured, DateTimeOffset now, bool shown)
    {
        // Put on when it starts showing, swapped from "PRÓXIMO" to "EN VIVO" at its start, and put back if something took
        // it off the channel meanwhile (a guide refresh).
        if (shown && (!featured.Applied || !HasPicture(featured, now)))
        {
            var first = !featured.Applied;
            if (await PutPictureAsync(featured, true, now).ConfigureAwait(false) && first)
            {
                _events.Update(featured.Id, e => e with { Applied = true });
                _logger.LogInformation("Events: {Event} is in Destacados now (until {End})", featured.Title, featured.End.ToOffset(FeaturedEvents.DefaultOffset).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        else if (!shown && featured.Applied)
        {
            await PutPictureAsync(featured, false, now).ConfigureAwait(false);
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

    /// <summary>
    /// Checks an event's channel before its start (<see cref="Live.LiveCheckTask"/>); a channel that fails is said in the
    /// log, and its result is in the checks the automatic events read, so they can move it. Never throws.
    /// </summary>
    private async Task CheckChannelAsync(FeaturedEvent featured)
    {
        try
        {
            if (_tasks?.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "PortalitoLiveCheck")?.ScheduledTask is not Live.LiveCheckTask checks
                || _library.GetItemById(featured.ChannelItemId) is not { } channel
                || await checks.CheckOneAsync(channel, CancellationToken.None).ConfigureAwait(false) is not { } result)
            {
                return;
            }

            if (result.Outcome == Live.LiveCheckOutcome.Works)
            {
                _logger.LogInformation("Events: the channel of {Event} ({Channel}) works, an hour before the start", featured.Title, channel.Name);
            }
            else
            {
                _logger.LogWarning("Events: the channel of {Event} ({Channel}) didn't pass its check an hour before the start: {Problem}", featured.Title, channel.Name, result.Problem);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Events: couldn't check the channel of {Event}", featured.Title);
        }
    }

    /// <summary>
    /// Moves an event on a portal Live TV channel to the channel's "En vivo" copy (<see cref="LiveCopies"/>), its picture
    /// off the Live TV channel first; the next step puts it on the copy. Nothing for any other event.
    /// </summary>
    private async Task MoveToCopyAsync(FeaturedEvent featured)
    {
        var now = DateTime.UtcNow;
        if (_library.GetItemById(featured.ChannelItemId) is not MediaBrowser.Controller.LiveTv.LiveTvChannel channel
            || (_copyLooked.TryGetValue(featured.Id, out var at) && now - at < CopyLookEvery)
            || Plugin.Instance?.Configuration is not { } config)
        {
            return;
        }

        _copyLooked[featured.Id] = now;
        if (LiveCopies.Of(_library, Recent.RecentLibraries.LiveRoot(config, _paths.DataPath), channel) is not { } copy)
        {
            return;
        }

        await PutPictureAsync(featured, false, DateTimeOffset.UtcNow).ConfigureAwait(false);
        _events.Update(featured.Id, e => e with { ChannelItemId = copy.Id, Channel = copy.Name, Applied = false });
        _copyLooked.TryRemove(featured.Id, out _);
        _logger.LogInformation("Events: {Event} moved from Live TV to the \"En vivo\" copy of {Channel}, which everyone sees", featured.Title, channel.Name);
    }

    // The events whose channel item is gone, already said in the log.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _gone = new(StringComparer.Ordinal);

    /// <summary>Whether the event's picture for <paramref name="now"/> is the channel item's backdrop (and, on an "En vivo" copy, its thumb: a scan puts the copy's own back).</summary>
    private bool HasPicture(FeaturedEvent featured, DateTimeOffset now)
        => (_events.ImagePathAt(featured, now) is { } at && File.Exists(at) ? at : _events.ImagePath(featured)) is { } path
           && _library.GetItemById(featured.ChannelItemId) is BaseItem item
           && item.GetImages(ImageType.Backdrop).Any(i => string.Equals(i.Path, path, StringComparison.Ordinal))
           && (!IsLiveCopy(item) || item.GetImages(ImageType.Thumb).FirstOrDefault() is { } thumb && string.Equals(thumb.Path, path, StringComparison.Ordinal));

    /// <summary>
    /// Whether the event's channel is a channel of an "En vivo" library (a video the plugin wrote; the API accepts no
    /// other video): its card in Wholphin's "Destacados" is its thumb, which is always its own logo card.
    /// </summary>
    private static bool IsLiveCopy(BaseItem item) => item.GetBaseItemKind() == Jellyfin.Data.Enums.BaseItemKind.Video;

    /// <summary>Removes an event, taking its picture off the channel and deleting it (for an administrator: see <see cref="ExclusiveAsync"/>).</summary>
    public Task<FeaturedEvent?> RemoveAsync(string id) => ExclusiveAsync(() => RemoveUnlockedAsync(id));

    /// <summary>Removes an event; the caller holds the clock (<see cref="ExclusiveAsync"/>, or a look).</summary>
    public async Task<FeaturedEvent?> RemoveUnlockedAsync(string id)
    {
        if (_events.Get(id) is not { } featured)
        {
            return null;
        }

        await PutPictureAsync(featured, false, DateTimeOffset.UtcNow).ConfigureAwait(false);
        _events.Remove(id);
        var kept = _events.All.SelectMany(_events.ImagePaths).ToHashSet(StringComparer.Ordinal);
        foreach (var path in _events.ImagePaths(featured).Where(p => !kept.Contains(p) && File.Exists(p)))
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
                || _users.GetUserById(session.UserId) is not { } user || !SafeCanSee(user, featured))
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
    /// Whether <paramref name="user"/> gets an event on <paramref name="channel"/> (in Destacados, and its notice): a
    /// channel they can see, its library included (IsVisible alone only checks tags and ratings, not enabled libraries). Live TV access is asked only of a Live TV channel: an event's channel is most often one of
    /// the "En vivo" libraries (videos), which people without Live TV see -- gating on it hid every event from everyone
    /// but the owner (production, 2026-12-16).
    /// </summary>
    public static bool CanSee(Jellyfin.Database.Implementations.Entities.User user, BaseItem? channel)
        => channel is not null && LiveTvAllows(user, channel) && channel.IsVisibleStandalone(user);

    // One person's check failing must not stop the round: the event would never be marked notified and the others would get
    // the notice again every step.
    private bool SafeCanSee(Jellyfin.Database.Implementations.Entities.User user, FeaturedEvent featured)
    {
        try
        {
            return CanSee(user, _library.GetItemById(featured.ChannelItemId));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Events: couldn't tell whether {User} sees {Event}", user.Username, featured.Id);
            return false;
        }
    }

    /// <summary>Whether Live TV access lets <paramref name="user"/> have <paramref name="channel"/>: asked of a Live TV channel only.</summary>
    internal static bool LiveTvAllows(Jellyfin.Database.Implementations.Entities.User user, BaseItem channel)
        => channel is not MediaBrowser.Controller.LiveTv.LiveTvChannel || user.HasPermission(PermissionKind.EnableLiveTvAccess);

    /// <summary>
    /// The notice's text: "En vivo: Final: Santa Fe vs. Bucaramanga · Win Sports+ · está en Destacados" (the web shows the
    /// text alone, without the header).
    /// </summary>
    public static string Notice(FeaturedEvent featured)
        => "En vivo: " + featured.Title + (string.IsNullOrWhiteSpace(featured.Subtitle) ? string.Empty : " · " + featured.Subtitle) + " · está en Destacados";

    /// <summary>
    /// Puts the event's picture for <paramref name="now"/> ("PRÓXIMO" before its start, "EN VIVO" after) on its channel
    /// item as its first backdrop, and as its thumb when the channel has none of its own (<paramref name="on"/>); or takes
    /// the event's pictures off. Any other image of the channel stays. Returns whether the item was found.
    /// </summary>
    public async Task<bool> PutPictureAsync(FeaturedEvent featured, bool on, DateTimeOffset now)
    {
        if (_library.GetItemById(featured.ChannelItemId) is not BaseItem item)
        {
            // Said once per event, not every 30 s while it lasts.
            if (_gone.TryAdd(featured.Id, 0))
            {
                _logger.LogWarning("Events: the channel of {Event} ({Channel}) is gone; save the event again on the channel it moved to", featured.Title, featured.Channel);
            }

            return false;
        }

        _gone.TryRemove(featured.Id, out _);

        var mine = _events.ImagePaths(featured).ToHashSet(StringComparer.Ordinal);
        var path = on ? _events.ImagePathAt(featured, now) : null;
        if (on && path is not null && !File.Exists(path))
        {
            path = _events.ImagePath(featured); // the "PRÓXIMO" file gone: the "EN VIVO" one meanwhile
        }

        if (on && (path is null || !File.Exists(path)))
        {
            return true;
        }

        var changed = false;
        foreach (var type in new[] { ImageType.Backdrop, ImageType.Thumb })
        {
            var images = item.GetImages(type).ToList();
            var ours = images.Where(i => mine.Contains(i.Path)).ToList();
            var others = images.Where(i => !mine.Contains(i.Path)).ToList();
            // An "En vivo" copy's own thumb is its logo card: the event's picture goes before it, and it is back on its own
            // when the event's is taken off.
            var keepOnly = !on || (type == ImageType.Thumb && others.Count > 0 && !IsLiveCopy(item));
            if (keepOnly)
            {
                // Off, or a thumb of the channel's own: none of the event's pictures here.
                foreach (var old in ours)
                {
                    item.RemoveImage(old);
                    changed = true;
                }

                continue;
            }

            if (images.Count > 0 && string.Equals(images[0].Path, path, StringComparison.Ordinal) && ours.Count == 1)
            {
                continue; // already the one
            }

            // Its picture first: a backdrop the channel already had moves after it.
            foreach (var image in images)
            {
                item.RemoveImage(image);
            }

            item.SetImagePath(type, 0, new MediaBrowser.Model.IO.FileSystemMetadata { FullName = path!, LastWriteTimeUtc = File.GetLastWriteTimeUtc(path!), Exists = true });
            foreach (var other in others)
            {
                item.AddImage(other);
            }

            changed = true;
        }

        if (changed)
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
        }

        return true;
    }
}
