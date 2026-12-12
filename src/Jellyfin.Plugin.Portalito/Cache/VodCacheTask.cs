using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Cache;

/// <summary>
/// Keeps on disk (<see cref="VodCacheStore"/>, setting <c>VodCache</c>) the portal titles people are about to play:
/// what each person active lately is part-way through, the episode after it, and their next episodes. One download at
/// a time, most pressing first, and the list is read again after each one, so an episode somebody just started comes
/// before older ones. A kept title nobody has a use for any more is deleted after
/// <see cref="VodCachePlan.KeepUnwanted"/>, or sooner when a wanted one needs its room.
/// </summary>
public sealed class VodCacheTask : IScheduledTask
{
    /// <summary>How many titles in progress count per person, most recent first.</summary>
    internal const int InProgressPerUser = 10;

    /// <summary>How many next episodes count per person.</summary>
    internal const int NextPerUser = 10;

    // Read per person before the limits above: titles that aren't the portal's (local files) don't use them up.
    private const int Looked = 60;

    /// <summary>A run ends after this many titles in a row failed: the portal or the CDN is down.</summary>
    internal const int GiveUpAfter = 3;

    /// <summary>
    /// How long one reading of what people are watching serves a run. Reading it costs seconds of the database for
    /// each person (measured on a 130 000-title server: about 2 s a person), so it is not read again for every title
    /// saved; a long run still picks up an episode somebody just started within this long.
    /// </summary>
    internal static readonly TimeSpan WantedFor = TimeSpan.FromMinutes(5);

    /// <summary>A run asks the portal for at most this many titles that then didn't fit.</summary>
    internal const int NoRoomPerRun = 5;

    /// <summary>A title that failed is left alone this long, so the same few don't hold up every run.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    // A title that didn't fit, with how full the cache was and its limit then: left alone until either changes (room
    // freed, the limit raised), so the runs after go on to the titles behind it, which may fit.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Used, long Max)> NoRoomAt = new(StringComparer.Ordinal);

    // Since the server started: content id to when it may be tried again.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> NotBefore = new(StringComparer.Ordinal);

    private readonly VodCacheStore _store;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ITVSeriesManager _tvSeries;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<VodCacheTask> _logger;
    private readonly MediaBrowser.Controller.Session.ISessionManager _sessions;
    private readonly Channels.SubtitleFileCache _subtitles;

    public VodCacheTask(VodCacheStore store, ILibraryManager library, IUserManager users, ITVSeriesManager tvSeries, IPortalitoServicesProvider services, MediaBrowser.Controller.Session.ISessionManager sessions, Channels.SubtitleFileCache subtitles, ILogger<VodCacheTask> logger)
    {
        _subtitles = subtitles;
        _sessions = sessions;
        _store = store;
        _library = library;
        _users = users;
        _tvSeries = tvSeries;
        _services = services;
        _logger = logger;
    }

    public string Name => "Guardar títulos Portalito en disco";

    public string Key => "PortalitoVideoCache";

    public string Description => "Guarda en el disco del servidor lo que cada persona tiene a medias y su siguiente episodio, para que empiece al instante.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromMinutes(30).Ticks },
    };

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!_store.Enabled)
        {
            return;
        }

        var failed = new HashSet<string>(StringComparer.Ordinal);
        var saved = 0;
        var dropped = _store.Prune();
        var misses = 0;
        var noRoom = 0;
        IReadOnlyList<WantedVod>? read = null;
        var readAt = DateTimeOffset.MinValue;
        foreach (var lapsed in NotBefore.Where(pair => pair.Value <= DateTimeOffset.UtcNow).ToList())
        {
            NotBefore.TryRemove(lapsed);
        }

        while (misses < GiveUpAfter && noRoom < NoRoomPerRun)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only a list just read may delete anything: one from minutes ago doesn't know what somebody started since.
            var fresh = read is null || DateTimeOffset.UtcNow - readAt >= WantedFor;
            if (fresh)
            {
                read = Wanted(DateTimeOffset.UtcNow);
                readAt = DateTimeOffset.UtcNow;
            }

            if (read is not { } all)
            {
                // Not known is not "nobody wants anything": nothing is deleted or left to age on a run that can't tell.
                break;
            }

            // What is playing is wanted -- never deleted under the player -- but not fetched for being played.
            var ids = all.Select(w => w.ContentId).ToHashSet(StringComparer.Ordinal);
            _store.MarkWanted(all.ToDictionary(w => w.ContentId, w => w.Reason, StringComparer.Ordinal));
            var wanted = all.Where(w => w.Reason != VodCachePlan.Playing).ToList();
            foreach (var old in fresh ? VodCachePlan.Expired(_store.Entries(), ids, DateTimeOffset.UtcNow) : [])
            {
                dropped += _store.Remove(old.ContentId) ? 1 : 0;
            }

            // A download left half-way of a title nobody has a use for any more.
            foreach (var part in fresh ? _store.Parts().Where(part => !ids.Contains(part.ContentId) && DateTimeOffset.UtcNow - part.At >= VodCachePlan.KeepUnwanted) : [])
            {
                _store.Remove(part.ContentId);
            }

            var kept = _store.Entries().Select(e => e.ContentId).ToHashSet(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            var used = _store.UsedBytes();
            var max = _store.MaxBytes;
            foreach (var stale in NoRoomAt.Where(pair => !ids.Contains(pair.Key) || used < pair.Value.Used || max != pair.Value.Max).ToList())
            {
                NoRoomAt.TryRemove(stale);
            }

            if (wanted.FirstOrDefault(w => !kept.Contains(w.ContentId) && !failed.Contains(w.ContentId) && !NoRoomAt.ContainsKey(w.ContentId)
                    && !(NotBefore.TryGetValue(w.ContentId, out var at) && now < at)) is not { } next)
            {
                break;
            }

            var result = await SaveAsync(next, cancellationToken).ConfigureAwait(false);
            if (result == VodSaveResult.NoRoom && !fresh)
            {
                // Making room deletes: read the list again first, and come back to this title with it.
                read = null;
                continue;
            }

            if (result == VodSaveResult.NoRoom && _store.Parts().Where(part => !ids.Contains(part.ContentId)).Count(part => _store.Remove(part.ContentId)) > 0)
            {
                result = await SaveAsync(next, cancellationToken).ConfigureAwait(false);
            }

            while (result == VodSaveResult.NoRoom && VodCachePlan.Victim(_store.Entries(), ids) is { } victim && _store.Remove(victim.ContentId))
            {
                dropped++;
                result = await SaveAsync(next, cancellationToken).ConfigureAwait(false);
            }

            if (result == VodSaveResult.Off)
            {
                break;
            }

            if (result == VodSaveResult.Saved)
            {
                saved++;
                misses = 0;
                NotBefore.TryRemove(next.ContentId, out _);
            }
            else
            {
                // Not again this run (a part file carries on from where it stopped). One that doesn't fit doesn't stop
                // the rest -- a smaller title after it may -- up to a few per run, and waits for room to appear.
                // A stopped run isn't a failure of the title.
                cancellationToken.ThrowIfCancellationRequested();
                failed.Add(next.ContentId);
                if (result == VodSaveResult.NoRoom)
                {
                    NoRoomAt[next.ContentId] = (_store.UsedBytes(), _store.MaxBytes);
                    noRoom++;
                }
                else
                {
                    NotBefore[next.ContentId] = DateTimeOffset.UtcNow + RetryAfter;
                    misses++;
                }
            }

            progress.Report(100.0 * (wanted.Count(w => kept.Contains(w.ContentId)) + (result == VodSaveResult.Saved ? 1 : 0)) / Math.Max(1, wanted.Count));
        }

        if (saved > 0 || dropped > 0 || failed.Count > 0)
        {
            _logger.LogInformation(
                "Video cache: {Saved} saved, {Dropped} deleted, {Failed} not saved this time; {Kept} kept, {Gb:0.0} GB",
                saved,
                dropped,
                failed.Count,
                _store.Entries().Count,
                _store.UsedBytes() / (1024.0 * 1024 * 1024));
        }
    }

    private Task<VodSaveResult> SaveAsync(WantedVod wanted, CancellationToken cancellationToken)
        => SaveAsync(_store, _services.Get(), _subtitles, wanted, cancellationToken);

    /// <summary>
    /// Saves one title through the proxy, with what the portal says about it (container, subtitles) and its subtitle
    /// files stored locally, so a later start needs nothing from the portal.
    /// </summary>
    internal static Task<VodSaveResult> SaveAsync(VodCacheStore store, PortalitoServices services, Channels.SubtitleFileCache? subtitles, WantedVod wanted, CancellationToken cancellationToken)
        => store.SaveAsync(
            wanted.ContentId,
            wanted.SeriesId,
            wanted.Reason,
            async (range, ct) =>
            {
                using var asking = Portal.PortalMeter.As("cache");
                return await services.Proxy.OpenVodAsync(wanted.ContentId, wanted.SeriesId, HttpMethod.Get, range, null, ct).ConfigureAwait(false);
            },
            cancellationToken,
            () =>
            {
                var session = services.Proxy.FreshVod(wanted.ContentId, wanted.SeriesId);
                if (subtitles is not null && session?.Subtitles is { Count: > 0 } files)
                {
                    // In the background, and a failure only means that file is fetched at the first start.
                    _ = Task.Run(() => subtitles.LocalCopiesAsync(files, CancellationToken.None), CancellationToken.None);
                }

                return session;
            });

    /// <summary>What is worth keeping right now, most pressing first; null when it can't be read.</summary>
    private IReadOnlyList<WantedVod>? Wanted(DateTimeOffset now)
    {
        try
        {
            var since = now.UtcDateTime - TimeSpan.FromDays(Math.Max(1, Plugin.Instance?.Configuration.VodCacheActiveDays ?? 30));
            // The episode after what is playing this minute goes first: it should be on disk before this one ends, and
            // an episode just started has no resume point yet. The one playing isn't fetched for being played -- it
            // is already coming from the portal.
            var playing = _sessions.Sessions
                .Select(session => session.NowPlayingItem?.Id)
                .OfType<Guid>()
                .Distinct()
                .Select(id => _library.GetItemById(id))
                .Where(item => Want(item, VodCachePlan.Playing) is not null)
                .Select(item => item!)
                .ToList();
            var afterPlaying = playing.OfType<Episode>().Select(EpisodeAfter).ToList();
            var inProgress = new List<(BaseItem Item, DateTime Played)>();
            var next = new List<BaseItem>();
            foreach (var user in FollowLibrary.AllUsers(_users).Where(user => IsActive(user.LastActivityDate, since)))
            {
                var resumable = _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                    IsResumable = true,
                    Recursive = true,
                    OrderBy = new[] { (ItemSortBy.DatePlayed, Jellyfin.Database.Implementations.Enums.SortOrder.Descending) },
                    Limit = Looked,
                });
                inProgress.AddRange(resumable
                    .Where(item => Want(item, VodCachePlan.InProgress) is not null)
                    .Take(InProgressPerUser)
                    .Select(item => (item, user.LastActivityDate ?? since)));
                next.AddRange(_tvSeries.GetNextUp(
                    new NextUpQuery { User = user, Limit = Looked, NextUpDateCutoff = since, EnableTotalRecordCount = false },
                    new DtoOptions(false)).Items
                    .Where(item => Want(item, VodCachePlan.Next) is not null)
                    .Take(NextPerUser));
            }

            // Whoever was here last comes first.
            var progress = inProgress.OrderByDescending(p => p.Played).Select(p => p.Item).ToList();
            return VodCachePlan.Order(
                afterPlaying.Select(item => Want(item, VodCachePlan.After)).OfType<WantedVod>(),
                progress.Select(item => Want(item, VodCachePlan.InProgress)).OfType<WantedVod>(),
                progress.OfType<Episode>().Select(EpisodeAfter).Select(item => Want(item, VodCachePlan.After)).OfType<WantedVod>(),
                next.Select(item => Want(item, VodCachePlan.Next)).OfType<WantedVod>(),
                playing.Select(item => Want(item, VodCachePlan.Playing)).OfType<WantedVod>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Video cache: couldn't read what people are watching");
            return null;
        }
    }

    /// <summary>Whether a person last seen at <paramref name="lastActivity"/> counts (never seen doesn't).</summary>
    internal static bool IsActive(DateTime? lastActivity, DateTime since) => lastActivity is { } at && at >= since;

    private static WantedVod? Want(BaseItem? item, string reason)
        => item is not null && (PlaybackWarmUp.PortalIds(item, mirrored: true) ?? PlaybackWarmUp.PortalIds(item, mirrored: false)) is { } ids
            && VodCacheStore.IsSafeId(ids.ContentId)
            ? new WantedVod(ids.ContentId, ids.SeriesId, reason)
            : null;

    /// <summary>The episode after <paramref name="episode"/> in its own copy of the series (same folder or channel); null for the last one.</summary>
    private Episode? EpisodeAfter(Episode episode)
    {
        if (episode.SeriesId.Equals(Guid.Empty))
        {
            return null;
        }

        var at = (episode.ParentIndexNumber ?? 0, episode.IndexNumber ?? 0);
        return _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { episode.SeriesId } })
            .OfType<Episode>()
            .Where(e => (e.ParentIndexNumber ?? 0, e.IndexNumber ?? 0).CompareTo(at) > 0)
            .MinBy(e => (e.ParentIndexNumber ?? 0, e.IndexNumber ?? 0));
    }
}
