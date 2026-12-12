using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// One title of the libraries (a portal content id) and its copies still without tracks; for an episode, the series
/// and season each copy belongs to (<paramref name="Shows"/>, one per copy: the same episode sits in a series of its
/// own in each library that holds it, and libraries may number its season differently).
/// </summary>
public sealed record TrackScanTitle(string ContentId, string SeriesId, int Season, int Number, IReadOnlyList<Guid> Copies, IReadOnlyList<(Guid Show, int Season)>? Shows = null);

/// <summary>
/// Reads the audio and subtitle tracks of library titles nobody has opened yet (setting <c>TrackScan</c>), a few a
/// night, so a movie's or a season's page shows its languages before anyone plays it. A title's tracks are otherwise
/// only read when its page is opened or it is about to be someone's next episode (<see cref="EpisodePreparer"/>).
/// Each reading is a portal call plus seconds of its CDN, so this is kept small and slow on purpose: only the movies
/// and ONE episode of each season that has none read yet (a season's episodes nearly always carry the same tracks;
/// the others are read when opened), with a pause between titles, for a short while each night. It waits while
/// anybody is watching and while the video cache is downloading, and stops for the night when several movies or
/// series in a row can't be read (the portal is down or refusing).
/// </summary>
public sealed class TrackScanTask : IScheduledTask
{
    /// <summary>A run stops after this many movies or series in a row couldn't be read: the portal is down or refusing.</summary>
    internal const int GiveUpAfter = 5;

    /// <summary>A run never lasts longer than this, waiting included: from 1:30 it ends before the 4:00 library sync.</summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromMinutes(140);

    /// <summary>The rest between two titles, so the portal sees a slow trickle and not a crawl.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromSeconds(20);

    /// <summary>How long one copy's reading is waited for (a silent CDN must not hold the night up).</summary>
    internal static readonly TimeSpan ReadAtMost = TimeSpan.FromSeconds(90);

    /// <summary>A title that couldn't be read is left alone this long.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromDays(30);

    /// <summary>
    /// A season one of whose episodes couldn't be read is left alone this long; then another of its episodes is tried
    /// (the one that failed still waits its <see cref="RetryAfter"/>).
    /// </summary>
    internal static readonly TimeSpan SeasonRetryAfter = TimeSpan.FromDays(7);

    /// <summary>The key a season is noted under in the failed list.</summary>
    internal static string SeasonKey(string seriesId, int season) => "s|" + seriesId + "|" + season.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly TimeSpan QuietCheck = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _library;
    private readonly EpisodePreparer _preparer;
    private readonly ISessionManager _sessions;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<TrackScanTask> _logger;
    private readonly ITaskManager _tasks;
    private readonly Cache.VodCacheStore? _vodCache;

    public TrackScanTask(ILibraryManager library, EpisodePreparer preparer, ISessionManager sessions, IApplicationPaths paths, ITaskManager tasks, ILogger<TrackScanTask> logger, Cache.VodCacheStore? vodCache = null)
    {
        _vodCache = vodCache;
        _tasks = tasks;
        _library = library;
        _preparer = preparer;
        _sessions = sessions;
        _paths = paths;
        _logger = logger;
    }

    public string Name => "Leer pistas de Portalito";

    public string Key => "PortalitoTrackScan";

    public string Description => "Lee los idiomas de audio y los subtítulos de las películas y de un episodio por temporada que nadie ha abierto todavía, unos pocos cada noche.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(1, 30, 0).Ticks },
    };

    /// <summary>The titles that couldn't be read, with when (content id to UTC date).</summary>
    internal static string FailedPath(string dataPath) => Path.Combine(dataPath, "portalito", "track-scan-failed.json");

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is not { TrackScan: true })
        {
            return;
        }

        var started = DateTimeOffset.UtcNow;

        // Listing what is left reads the whole library: not while somebody is watching either.
        if (!await WaitUntilQuietAsync(started, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Track scan: somebody was watching all night; nothing read");
            return;
        }

        var failed = ReadFailed(FailedPath(_paths.DataPath));
        var (unread, seasonsRead) = Pending(cancellationToken);
        // A title that failed lately isn't chosen (another episode stands in for its season), and a season with a
        // failure lately waits its week: one broken show must not be tried every night through its next episode.
        bool Lately(string key, TimeSpan wait) => failed.TryGetValue(key, out var at) && started - at < wait;
        var pending = Chosen(unread.Where(title => !Lately(title.ContentId, RetryAfter)), seasonsRead)
            .Where(title => title.SeriesId.Length == 0 || !Lately(SeasonKey(title.SeriesId, title.Season), SeasonRetryAfter))
            .ToList();
        var limit = Math.Max(1, config.TrackScanPerRun);
        int read = 0, missed = 0, inARow = 0, done = 0;

        // A series with an episode that can't be read is left for another night, and counts once: one bad series
        // must not end the night for the others.
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var title in pending)
            {
                if (done >= limit)
                {
                    break;
                }

                if (done > 0)
                {
                    await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
                }

                if (!await WaitUntilQuietAsync(started, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                if (title.SeriesId.Length > 0 && skipped.Contains(title.SeriesId))
                {
                    continue;
                }

                var (outcome, silent) = await ReadAsync(title, cancellationToken).ConfigureAwait(false);
                if (outcome is null && !silent)
                {
                    // Its copies left the library meanwhile: nothing to read, nothing failed.
                    continue;
                }

                done++;
                if (outcome == true)
                {
                    read++;
                    inARow = 0;
                    failed.Remove(title.ContentId);
                }
                else
                {
                    missed++;
                    failed[title.ContentId] = DateTimeOffset.UtcNow;
                    if (title.SeriesId.Length > 0)
                    {
                        failed[SeasonKey(title.SeriesId, title.Season)] = DateTimeOffset.UtcNow;
                        skipped.Add(title.SeriesId);
                    }
                }

                if (silent)
                {
                    // A reading that never came back: the CDN isn't answering, and another title would only add to
                    // it. Noted above when none of its copies was read, so tomorrow starts elsewhere.
                    _logger.LogWarning("Track scan: a reading went unanswered; stopping for tonight");
                    break;
                }

                if (outcome != true)
                {
                    if (++inARow >= GiveUpAfter)
                    {
                        _logger.LogWarning("Track scan: {Count} movies or series in a row couldn't be read; stopping for tonight", inARow);
                        break;
                    }
                }

                progress.Report(100.0 * done / Math.Min(limit, Math.Max(1, pending.Count)));
            }
        }
        finally
        {
            WriteFailed(FailedPath(_paths.DataPath), failed, started);
            _logger.LogInformation(
                "Track scan: {Read} titles read, {Missed} couldn't be, {Left} still to read ({Minutes:0} min)",
                read,
                missed,
                Math.Max(0, pending.Count - read - missed),
                (DateTimeOffset.UtcNow - started).TotalMinutes);
        }
    }

    /// <summary>
    /// Reads one title's copies, one after another (the first asks the portal, the rest reuse its answer). Ready: true
    /// when a copy has its tracks now, false when none could be read, null when no copy is in the library any more.
    /// Silent: a reading was given up on unanswered.
    /// </summary>
    private async Task<(bool? Ready, bool Silent)> ReadAsync(TrackScanTitle title, CancellationToken cancellationToken)
    {
        using var asking = Portal.PortalMeter.As("track-scan");
        bool? ready = null;
        foreach (var id in title.Copies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_library.GetItemById(id) is not { } copy)
            {
                continue;
            }

            try
            {
                if (await _preparer.PrepareAsync(copy, ReadAtMost, cancellationToken).ConfigureAwait(false) is not { } read)
                {
                    return (ready, true);
                }

                ready = (ready ?? false) | read;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // Noted as a title that couldn't be read, so it isn't first in line again tomorrow.
                _logger.LogWarning("Track scan: reading {Path} failed ({Reason})", copy.Path, ex.Message);
                ready ??= false;
            }

            if (ready == false)
            {
                // Its other copies would only ask the portal for the same title again.
                break;
            }
        }

        return (ready, false);
    }

    /// <summary>True once nobody is watching and the video cache isn't downloading; false when the run's time is up first.</summary>
    private async Task<bool> WaitUntilQuietAsync(DateTimeOffset started, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (DateTimeOffset.UtcNow - started >= Longest)
            {
                return false;
            }

            if (!_sessions.Sessions.Any(session => session.NowPlayingItem is not null)
                && !_tasks.ScheduledTasks.Any(task => task.ScheduledTask is Cache.VodCacheTask && task.State == TaskState.Running)
                && _vodCache is not { Saving.Count: > 0 })
            {
                return true;
            }

            await Task.Delay(QuietCheck, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The libraries' portal titles with a copy that has no audio track known, each with those copies; and the
    /// seasons -- of each library's own series -- of which some episode has its tracks already.
    /// </summary>
    private (List<TrackScanTitle> Unread, HashSet<(Guid Show, int Season)> SeasonsRead) Pending(CancellationToken cancellationToken)
    {
        var titles = new Dictionary<string, (string SeriesId, int Season, int Number, List<Guid> Copies, List<(Guid, int)> Shows)>(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        var seasonsRead = new HashSet<(Guid, int)>();
        const int Page = 2000;
        for (var start = 0; ; start += Page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false,
                // Pages over a sort with ties can repeat an item (each is taken once) or skip one (read another night).
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Ascending), (ItemSortBy.SortName, Jellyfin.Database.Implementations.Enums.SortOrder.Ascending) },
                StartIndex = start,
                Limit = Page,
            });
            foreach (var item in items)
            {
                if (item.Path is not { } path || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !seen.Add(item.Id))
                {
                    continue;
                }

                // The season this copy belongs to, in its own library's numbering; an episode with no series stands alone.
                var episode = item as Episode;
                var season = (episode is null || episode.SeriesId.Equals(Guid.Empty) ? item.Id : episode.SeriesId, episode?.ParentIndexNumber ?? 0);
                if (!EpisodePreparer.NeedsPreparing(path, item.GetMediaStreams()))
                {
                    if (episode is not null)
                    {
                        seasonsRead.Add(season);
                    }

                    continue;
                }

                if (PlaybackWarmUp.PortalIds(item, mirrored: true) is not { } ids)
                {
                    continue;
                }

                if (!titles.TryGetValue(ids.ContentId, out var title))
                {
                    titles[ids.ContentId] = title = (ids.SeriesId, episode?.ParentIndexNumber ?? 0, episode?.IndexNumber ?? 0, new List<Guid>(), new List<(Guid, int)>());
                }

                title.Copies.Add(item.Id);
                title.Shows.Add(season);
            }

            if (items.Count < Page)
            {
                break;
            }
        }

        return (titles.Select(pair => new TrackScanTitle(pair.Key, pair.Value.SeriesId, pair.Value.Season, pair.Value.Number, pair.Value.Copies, pair.Value.Shows)).ToList(), seasonsRead);
    }

    /// <summary>
    /// What is read, in order: the movies, then for each season of each library's series of which no episode has
    /// been read (<paramref name="seasonsRead"/>) one episode -- its first unread. Reading a title reads all its
    /// copies, so one episode can stand for its season in several libraries. The other episodes are left for when
    /// somebody opens them.
    /// </summary>
    internal static List<TrackScanTitle> Chosen(IEnumerable<TrackScanTitle> unread, IReadOnlySet<(Guid Show, int Season)> seasonsRead)
    {
        var all = unread.ToList();
        var movies = all.Where(t => t.SeriesId.Length == 0).OrderBy(t => t.ContentId, StringComparer.Ordinal).ToList();

        // Lowest numbers first, so the episode picked for a season in one library is the one picked for it in the others.
        var covered = new HashSet<(Guid, int)>(seasonsRead);
        var episodes = new List<TrackScanTitle>();
        foreach (var title in all.Where(t => t.SeriesId.Length > 0).OrderBy(t => t.SeriesId, StringComparer.Ordinal).ThenBy(t => t.Season).ThenBy(t => t.Number).ThenBy(t => t.ContentId, StringComparer.Ordinal))
        {
            var seasons = (title.Shows ?? []).ToList();
            if (seasons.Any(season => !covered.Contains(season)))
            {
                episodes.Add(title);
                covered.UnionWith(seasons);
            }
        }

        return movies.Concat(episodes).ToList();
    }

    internal static Dictionary<string, DateTimeOffset> ReadFailed(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path)) ?? new(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    internal static void WriteFailed(string path, Dictionary<string, DateTimeOffset> failed, DateTimeOffset now)
    {
        try
        {
            // What has waited its time is forgotten: it is tried again, and noted again if it still fails.
            var current = failed.Where(pair => now - pair.Value < RetryAfter).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
