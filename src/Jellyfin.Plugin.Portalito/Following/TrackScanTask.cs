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

/// <summary>One title of the libraries (a portal content id) and its copies still without tracks.</summary>
public sealed record TrackScanTitle(string ContentId, string SeriesId, int Season, int Number, IReadOnlyList<Guid> Copies);

/// <summary>
/// Reads the audio and subtitle tracks of the libraries' titles nobody has opened yet (setting <c>TrackScan</c>), a
/// number of them a night, so a title's page shows its languages before anyone plays it. A title's tracks are
/// otherwise only read when its page is opened or it is about to be someone's next episode
/// (<see cref="EpisodePreparer"/>), and each reading is a portal call plus seconds of its CDN -- which is why the
/// whole catalog is not read at once. Movies and each season's first episode go first (a season's episodes nearly
/// always carry the same tracks), then the rest. It waits while anybody is watching, and stops for the night when
/// several movies or series in a row can't be read (the portal is down or refusing).
/// </summary>
public sealed class TrackScanTask : IScheduledTask
{
    /// <summary>A run stops after this many movies or series in a row couldn't be read: the portal is down or refusing.</summary>
    internal const int GiveUpAfter = 5;

    /// <summary>A run never lasts longer than this, waiting included.</summary>
    internal static readonly TimeSpan Longest = TimeSpan.FromHours(6);

    /// <summary>A title that couldn't be read is left alone this long.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromDays(7);

    private static readonly TimeSpan QuietCheck = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _library;
    private readonly EpisodePreparer _preparer;
    private readonly ISessionManager _sessions;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<TrackScanTask> _logger;

    public TrackScanTask(ILibraryManager library, EpisodePreparer preparer, ISessionManager sessions, IApplicationPaths paths, ILogger<TrackScanTask> logger)
    {
        _library = library;
        _preparer = preparer;
        _sessions = sessions;
        _paths = paths;
        _logger = logger;
    }

    public string Name => "Leer pistas de Portalito";

    public string Key => "PortalitoTrackScan";

    public string Description => "Lee los idiomas de audio y los subtítulos de los títulos que nadie ha abierto todavía, unos cuantos cada noche.";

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
        var pending = Order(Pending(cancellationToken).Where(title => !(failed.TryGetValue(title.ContentId, out var at) && started - at < RetryAfter)));
        var limit = Math.Max(1, config.TrackScanPerRun);
        int read = 0, missed = 0, inARow = 0, done = 0;

        // A series with an episode that can't be read is left for another night, and counts once: one bad series
        // must not end the night for the others.
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var title in pending)
            {
                if (done >= limit || !await WaitUntilQuietAsync(started, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }

                if (title.SeriesId.Length > 0 && skipped.Contains(title.SeriesId))
                {
                    continue;
                }

                var outcome = await ReadAsync(title, cancellationToken).ConfigureAwait(false);
                if (outcome is null)
                {
                    // Its copies left the library meanwhile: nothing to read, nothing failed.
                    continue;
                }

                done++;
                if (outcome.Value)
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
                        skipped.Add(title.SeriesId);
                    }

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
    /// Reads one title's copies, one after another (the first asks the portal, the rest reuse its answer). True when
    /// a copy has its tracks now, false when none could be read, null when no copy is in the library any more.
    /// </summary>
    private async Task<bool?> ReadAsync(TrackScanTitle title, CancellationToken cancellationToken)
    {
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
                ready = (ready ?? false) | await _preparer.PrepareAsync(copy, cancellationToken).ConfigureAwait(false);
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

        return ready;
    }

    /// <summary>True once nobody is watching; false when the run's time is up first.</summary>
    private async Task<bool> WaitUntilQuietAsync(DateTimeOffset started, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (DateTimeOffset.UtcNow - started >= Longest)
            {
                return false;
            }

            if (!_sessions.Sessions.Any(session => session.NowPlayingItem is not null))
            {
                return true;
            }

            await Task.Delay(QuietCheck, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The libraries' portal titles with a copy that has no audio track known, each with those copies.</summary>
    private List<TrackScanTitle> Pending(CancellationToken cancellationToken)
    {
        var titles = new Dictionary<string, (string SeriesId, int Season, int Number, HashSet<Guid> Copies)>(StringComparer.Ordinal);
        const int Page = 2000;
        for (var start = 0; ; start += Page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false,
                // Pages over a sort with ties can repeat an item (the copies are a set) or skip one (read another night).
                OrderBy = new[] { (ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Ascending), (ItemSortBy.SortName, Jellyfin.Database.Implementations.Enums.SortOrder.Ascending) },
                StartIndex = start,
                Limit = Page,
            });
            foreach (var item in items)
            {
                if (item.Path is { } path && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                    && EpisodePreparer.NeedsPreparing(path, item.GetMediaStreams())
                    && PlaybackWarmUp.PortalIds(item, mirrored: true) is { } ids)
                {
                    if (!titles.TryGetValue(ids.ContentId, out var title))
                    {
                        var episode = item as Episode;
                        titles[ids.ContentId] = title = (ids.SeriesId, episode?.ParentIndexNumber ?? 0, episode?.IndexNumber ?? 0, new HashSet<Guid>());
                    }

                    title.Copies.Add(item.Id);
                }
            }

            if (items.Count < Page)
            {
                break;
            }
        }

        return titles.Select(pair => new TrackScanTitle(pair.Key, pair.Value.SeriesId, pair.Value.Season, pair.Value.Number, pair.Value.Copies.ToList())).ToList();
    }

    /// <summary>
    /// The order they are read in: movies, then the first episode still unread of each season (one tells what the
    /// season carries), then everything else, series by series.
    /// </summary>
    internal static List<TrackScanTitle> Order(IEnumerable<TrackScanTitle> titles)
    {
        var all = titles.ToList();
        var movies = all.Where(t => t.SeriesId.Length == 0).OrderBy(t => t.ContentId, StringComparer.Ordinal).ToList();
        var bySeason = all.Where(t => t.SeriesId.Length > 0)
            .GroupBy(t => (t.SeriesId, t.Season))
            .OrderBy(g => g.Key.SeriesId, StringComparer.Ordinal).ThenBy(g => g.Key.Season)
            .Select(g => g.OrderBy(t => t.Number).ToList())
            .ToList();
        return movies
            .Concat(bySeason.Select(season => season[0]))
            .Concat(bySeason.SelectMany(season => season.Skip(1)))
            .ToList();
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
