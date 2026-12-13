using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>One "Porque viste X" row: its title and the titles in it, best first.</summary>
public sealed record BecauseRow(string Title, IReadOnlyList<Guid> Items);

/// <summary>
/// "Porque viste X" (owner decision 2026-12-06): up to <see cref="Rows"/> home rows per person, each of TMDB's
/// recommendations for a title they watched lately that Portalito's libraries hold -- so every title plays like any
/// other. A row needs at least <see cref="MinItems"/> titles; the latest titles watched are tried in turn until enough
/// rows fill. Unwatched titles only, and none in two rows. Kept a while per person (<see cref="KeptFor"/>).
/// </summary>
public sealed class BecauseYouWatched
{
    /// <summary>How many rows a person gets at most.</summary>
    public const int Rows = 2;

    /// <summary>The fewest titles a row needs to be shown.</summary>
    public const int MinItems = 5;

    /// <summary>The most titles a row holds.</summary>
    public const int MaxItems = 20;

    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(30);

    /// <summary>How soon a build that failed as a whole is tried again.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>How many of the latest titles watched are tried as a row's reason.</summary>
    private const int Candidates = 8;

    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;
    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<BecauseYouWatched> _logger;
    private readonly ConcurrentDictionary<Guid, (DateTime At, IReadOnlyList<BecauseRow> Rows)> _byUser = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<IReadOnlyList<BecauseRow>>>> _building = new();
    private readonly ConcurrentDictionary<Guid, Lazy<bool>> _read = new();
    private volatile Index? _index;
    private readonly object _indexGate = new();

    public BecauseYouWatched(ILibraryManager library, IUserDataManager userData, IApplicationPaths paths, IPortalitoServicesProvider services, ILogger<BecauseYouWatched> logger)
    {
        _library = library;
        _userData = userData;
        _paths = paths;
        _services = services;
        _logger = logger;
    }

    /// <summary>The titles of Portalito's libraries by TMDB id ("m:603", "s:1396"), and the reverse, at one moment.</summary>
    private sealed record Index(DateTime At, IReadOnlyDictionary<string, Guid> ByTmdb, IReadOnlyDictionary<Guid, string> ById);

    /// <summary>
    /// The person's rows if they're known already (even a while old), without waiting; otherwise none, while they're worked
    /// out in the background for the next time. For a home that must answer fast (Wholphin's).
    /// </summary>
    public IReadOnlyList<BecauseRow> RowsIfReady(User user)
    {
        if (!Known(user, out var kept) || DateTime.UtcNow - kept.At >= KeptFor)
        {
            _ = RowsAsync(user, CancellationToken.None);
        }

        return kept.Rows ?? Array.Empty<BecauseRow>();
    }

    /// <summary>
    /// The person's rows for a home that waits on them (the web client's): the ones known, however old -- worked out
    /// again in the background when old -- and, when none are known yet, the ones a build brings within
    /// <paramref name="wait"/> (none if it takes longer; it carries on for the next time). A build takes tens of seconds
    /// on a large server (24 s measured, 2026-12-12), and the web home waited for it whenever its rows were older
    /// than half an hour.
    /// </summary>
    public async Task<IReadOnlyList<BecauseRow>> RowsWithinAsync(User user, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (Known(user, out _))
        {
            return RowsIfReady(user);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(wait);
        try
        {
            return await RowsAsync(user, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Array.Empty<BecauseRow>();
        }
    }

    /// <summary>
    /// One of the person's rows for a home that was given its titles earlier (Wholphin's keeps them for hours): the row
    /// with <paramref name="title"/> when one is given (none if the rows changed since -- never another row's titles under
    /// that title), otherwise the one at <paramref name="slot"/>. Rows not known or old are worked out again in the
    /// background, so a home kept across a restart fills again.
    /// </summary>
    public BecauseRow? Row(User user, int slot, string? title) => Pick(RowsIfReady(user), slot, title);

    /// <summary>The row titled <paramref name="title"/> when one is given, otherwise the one at <paramref name="slot"/>.</summary>
    /// The one at the slot first, so two rows that share a title (two films named alike) stay apart.
    public static BecauseRow? Pick(IReadOnlyList<BecauseRow> rows, int slot, string? title)
    {
        var atSlot = slot >= 0 && slot < rows.Count ? rows[slot] : null;
        return string.IsNullOrEmpty(title) || (atSlot is not null && string.Equals(atSlot.Title, title, StringComparison.Ordinal))
            ? atSlot
            : rows.FirstOrDefault(r => string.Equals(r.Title, title, StringComparison.Ordinal));
    }

    /// <summary>Where a person's rows are kept between restarts: <c>portalito/porque-viste/&lt;user id&gt;.json</c>.</summary>
    public static string SavedPath(string dataPath, Guid user)
        => Path.Combine(dataPath, "portalito", "porque-viste", user.ToString("N", CultureInfo.InvariantCulture) + ".json");

    private sealed record Saved(DateTime At, List<BecauseRow>? Rows);

    /// <summary>A person's kept rows as their file holds them.</summary>
    public static string Write(DateTime at, IReadOnlyList<BecauseRow> rows)
        => System.Text.Json.JsonSerializer.Serialize(new Saved(at, rows.ToList()));

    /// <summary>A person's kept rows from their file's text; null when it is unreadable (rows without a title or titles dropped).</summary>
    public static (DateTime At, IReadOnlyList<BecauseRow> Rows)? Read(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Saved>(json) is { Rows: not null } saved
                ? (saved.At, saved.Rows.Where(r => r is { Title: not null, Items: not null }).ToList())
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The person's rows and when they were worked out: from memory, or, the first time after a restart, from their file
    /// (a restart used to leave every home without these rows until something asked for a whole new build).
    /// </summary>
    private bool Known(User user, out (DateTime At, IReadOnlyList<BecauseRow> Rows) kept)
    {
        if (_byUser.TryGetValue(user.Id, out kept))
        {
            return true;
        }

        // Every caller waits for the one read of the file (Wholphin asks for both rows at once after a restart).
        _ = _read.GetOrAdd(user.Id, _ => new Lazy<bool>(() => ReadSaved(user))).Value;
        return _byUser.TryGetValue(user.Id, out kept);
    }

    private bool ReadSaved(User user)
    {
        try
        {
            var path = SavedPath(_paths.DataPath, user.Id);
            if (File.Exists(path) && Read(File.ReadAllText(path)) is { } saved)
            {
                _byUser.TryAdd(user.Id, saved);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogDebug("Couldn't read the kept \"Porque viste\" rows for {User} ({Reason})", user.Username, ex.Message);
        }

        return true;
    }

    private void Save(User user, DateTime at, IReadOnlyList<BecauseRow> rows)
    {
        var path = SavedPath(_paths.DataPath, user.Id);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, Write(at, rows));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Not fatal: only a restart's homes are left waiting for a new build.
            _logger.LogDebug("Couldn't keep the \"Porque viste\" rows for {User} ({Reason})", user.Username, ex.Message);
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>A watched title's name for a row's title: without a trailing year ("Scrubs (2026)" is "Scrubs").</summary>
    public static string CleanTitle(string name)
        => System.Text.RegularExpressions.Regex.Replace(name, @"\s*\(\d{4}\)\s*$", string.Empty);

    /// <summary>
    /// The person's rows (fewer when too little matches; none without a TMDB key or history). Only one build runs per
    /// person at a time: a caller arriving meanwhile waits for that one. A build that fails as a whole keeps the last
    /// rows and isn't tried again for <see cref="RetryAfter"/>.
    /// </summary>
    public Task<IReadOnlyList<BecauseRow>> RowsAsync(User user, CancellationToken cancellationToken)
    {
        if (Known(user, out var kept) && DateTime.UtcNow - kept.At < KeptFor)
        {
            return Task.FromResult(kept.Rows);
        }

        var build = _building.GetOrAdd(user.Id, _ => new Lazy<Task<IReadOnlyList<BecauseRow>>>(() => Task.Run(() => BuildAndKeepAsync(user))));
        return build.Value.WaitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<BecauseRow>> BuildAndKeepAsync(User user)
    {
        _byUser.TryGetValue(user.Id, out var kept);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var rows = await BuildAsync(user, CancellationToken.None).ConfigureAwait(false);
            var at = DateTime.UtcNow;
            _byUser[user.Id] = (at, rows);
            Save(user, at, rows);
            var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            _logger.Log(
                took >= TimeSpan.FromSeconds(5) ? LogLevel.Information : LogLevel.Debug,
                "\"Porque viste\" rows for {User} worked out in {Seconds:0.0} s ({Rows} rows)",
                user.Username,
                took.TotalSeconds,
                rows.Count);
            return rows;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever went wrong, the last rows stay and the next try waits: a home must never wait on, or fail with,
            // a build that keeps failing.
            _logger.Log(
                ex is HttpRequestException or System.Text.Json.JsonException or Portal.PortalException or IOException or OperationCanceledException ? LogLevel.Debug : LogLevel.Warning,
                ex,
                "No \"Porque viste\" rows for {User} right now ({Reason})",
                user.Username,
                ex.Message);
            var rows = (_byUser.TryGetValue(user.Id, out var now) ? now.Rows : kept.Rows) ?? Array.Empty<BecauseRow>();
            _byUser[user.Id] = (DateTime.UtcNow - KeptFor + RetryAfter, rows);
            return rows;
        }
        finally
        {
            _building.TryRemove(user.Id, out _);
        }
    }

    private async Task<IReadOnlyList<BecauseRow>> BuildAsync(User user, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { } config || _services.Get().Tmdb is not { } tmdb)
        {
            return Array.Empty<BecauseRow>();
        }

        var index = CurrentIndex(config);
        var rows = new List<BecauseRow>();
        var used = new HashSet<Guid>();
        foreach (var (title, key) in await WatchedAsync(user, index, tmdb, cancellationToken).ConfigureAwait(false))
        {
            if (rows.Count >= Rows)
            {
                break;
            }

            var series = key.StartsWith("s:", StringComparison.Ordinal);
            if (!int.TryParse(key.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdbId))
            {
                continue;
            }

            // One title's lookup failing (a TMDB 429/5xx) costs only its own row; the others still fill.
            IReadOnlyList<Metadata.TmdbEntry> recommended;
            try
            {
                recommended = await tmdb.RelatedAsync(tmdbId, series, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or Portal.PortalException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogDebug("No recommendations for {Title} right now ({Reason})", title, ex.Message);
                continue;
            }

            var found = recommended
                .Select(r => index.ByTmdb.GetValueOrDefault((r.IsSeries ? "s:" : "m:") + r.Id))
                .Where(id => id != Guid.Empty && !used.Contains(id))
                .Distinct()
                .ToList();
            var visible = Visible(user, found);
            var started = Started(user, found.Where(visible.Contains).ToList());
            var items = found
                .Where(id => visible.Contains(id) && !Watched(user, id, started))
                .Take(MaxItems)
                .ToList();
            if (items.Count >= MinItems)
            {
                used.UnionWith(items);
                rows.Add(new BecauseRow("Porque viste " + CleanTitle(title), items));
            }
        }

        return rows;
    }

    /// <summary>
    /// The titles the person watched lately, latest first, one per series: what they played or are in the middle of, in
    /// the libraries or the channel, then their imported history -- each with its TMDB key ("m:603", "s:1396"), looked up
    /// by name when the title carries none (cached by the TMDB client).
    /// </summary>
    private async Task<IReadOnlyList<(string Title, string Key)>> WatchedAsync(User user, Index index, Metadata.TmdbClient tmdb, CancellationToken cancellationToken)
    {
        var recent = new List<(BaseItem Title, DateTime When)>();
        foreach (var query in new[] { true, false })
        {
            var items = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsPlayed = query ? true : null,
                IsResumable = query ? null : true,
                OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
                Limit = 60,
            });
            foreach (var item in items)
            {
                if ((item is Episode episode ? (BaseItem?)episode.Series : item) is { } title && _userData.GetUserData(user, item)?.LastPlayedDate is { } when)
                {
                    recent.Add((title, when));
                }
            }
        }

        var keys = new List<(string Title, string Key)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (title, _) in recent.OrderByDescending(r => r.When).DistinctBy(r => r.Title.Id))
        {
            if (keys.Count >= Candidates)
            {
                break;
            }

            var series = title is Series;
            var key = series ? index.ById.GetValueOrDefault(title.Id) : null;
            if (key is null && title.GetProviderId(MetadataProvider.Tmdb) is { } id)
            {
                key = (series ? "s:" : "m:") + id;
            }

            if (key is null)
            {
                try
                {
                    var found = await tmdb.LookupAsync(new Metadata.TitleQuery(title.Name, title.OriginalTitle, title.ProductionYear, series, title.GetProviderId(MetadataProvider.Imdb)), cancellationToken).ConfigureAwait(false);
                    key = found?.Id is { } lookedUp ? (series ? "s:" : "m:") + lookedUp.ToString(CultureInfo.InvariantCulture) : null;
                }
                catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                                           || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    _logger.LogDebug("Couldn't look up {Title} on TMDB right now ({Reason})", title.Name, ex.Message);
                }
            }

            if (key is not null && seen.Add(key))
            {
                keys.Add((title.Name, key));
            }
        }

        // Imported history (another server's) next, latest first.
        var imported = ForYou.ImportedPath(_paths.DataPath, user.Id);
        if (keys.Count < Candidates && File.Exists(imported))
        {
            foreach (var seed in ForYou.ParseImported(await File.ReadAllTextAsync(imported, cancellationToken).ConfigureAwait(false))
                         .Where(s => s.TmdbId is not null)
                         .OrderByDescending(s => s.LastPlayed ?? DateTime.MinValue))
            {
                if (keys.Count >= Candidates)
                {
                    break;
                }

                var key = (seed.IsSeries ? "s:" : "m:") + seed.TmdbId!.Value.ToString(CultureInfo.InvariantCulture);
                if (seen.Add(key))
                {
                    keys.Add((seed.Title, key));
                }
            }
        }

        return keys;
    }

    /// <summary>
    /// Which of the titles the person may open: their libraries, blocked tags, parental limit (a query by ids skips the
    /// library check, so <c>IsVisibleStandalone</c>, which walks up to the title's library, does it).
    /// </summary>
    private HashSet<Guid> Visible(User user, IReadOnlyList<Guid> ids)
        => ids.Count == 0
            ? new HashSet<Guid>()
            : _library.GetItemList(new InternalItemsQuery(user) { ItemIds = ids.ToArray(), Recursive = true })
                .Where(i => i.IsVisibleStandalone(user))
                .Select(i => i.Id)
                .ToHashSet();

    /// <summary>
    /// Which of the series among <paramref name="ids"/> the person has played an episode of, in one query (an episode per
    /// series). Asking every series for an unplayed episode took about half a second each, most of a build (measured
    /// 2026-12-12); a series never started can't be watched, so only the started ones are asked one by one.
    /// </summary>
    private HashSet<string> Started(User user, IReadOnlyList<Guid> ids)
    {
        var series = ids.Where(id => _library.GetItemById(id) is Series).ToArray();
        return series.Length == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    AncestorIds = series,
                    IsPlayed = true,
                    GroupBySeriesPresentationUniqueKey = true,
                    Recursive = true,
                })
                .OfType<Episode>()
                .Select(e => e.SeriesPresentationUniqueKey)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
    }

    // Matched by the key the grouping uses, so the series asked about is the one found started.
    private bool Watched(User user, Guid id, IReadOnlySet<string> started)
        => _library.GetItemById(id) is { } item && (item is Series series
            ? (series.PresentationUniqueKey is not { } key || started.Contains(key)) && _library.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { series.Id }, IsPlayed = false, Limit = 1 }).Count == 0
            : _userData.GetUserData(user, item)?.Played == true);

    /// <summary>
    /// The TMDB ids of the movies and series in Portalito's libraries (not "Para ti", which is one person's): movies from
    /// their provider id, series from <see cref="FollowFiles.TmdbElement"/> in their <c>tvshow.nfo</c>. Rebuilt every
    /// <see cref="KeptFor"/>.
    /// </summary>
    private Index CurrentIndex(Configuration.PluginConfiguration config)
    {
        if (_index is { } current && DateTime.UtcNow - current.At < KeptFor)
        {
            return current;
        }

        lock (_indexGate)
        {
            // Another caller may have rebuilt it while this one waited.
            if (_index is { } fresh && DateTime.UtcNow - fresh.At < KeptFor)
            {
                return fresh;
            }

            return BuildIndex(config);
        }
    }

    private Index BuildIndex(Configuration.PluginConfiguration config)
    {
        var root = RecentLibraries.Root(config, _paths.DataPath) + Path.DirectorySeparatorChar;
        // One person's libraries ("Para ti", personal rows) are left out: their copies are hidden from everyone else.
        var forYou = RecentLibraries.ForYouRoot(config, _paths.DataPath) + Path.DirectorySeparatorChar;
        var personal = RecentLibraries.PersonalBase(config, _paths.DataPath) + Path.DirectorySeparatorChar;
        var byTmdb = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var byId = new Dictionary<Guid, string>();
        bool Shared(string path) => !path.StartsWith(forYou, StringComparison.Ordinal) && !path.StartsWith(personal, StringComparison.Ordinal);
        bool Ours(BaseItem item) => item.Path is { } path && path.StartsWith(root, StringComparison.Ordinal) && Shared(path);

        // Only the plugin's libraries are read (not every movie and series on the server, channel titles included).
        var libraries = _library.GetVirtualFolders()
            .Where(f => f.Locations.Any(l => (l + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal) && Shared(l + Path.DirectorySeparatorChar)))
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();
        if (libraries.Length == 0)
        {
            var empty = new Index(DateTime.UtcNow, byTmdb, byId);
            _index = empty;
            return empty;
        }

        foreach (var movie in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie }, AncestorIds = libraries, Recursive = true }).Where(Ours))
        {
            if (movie.GetProviderId(MetadataProvider.Tmdb) is { } id)
            {
                byTmdb.TryAdd("m:" + id, movie.Id);
            }
        }

        var visited = new ConcurrentDictionary<string, (DateTime Written, long Length, string? Id)>(StringComparer.Ordinal);
        foreach (var series in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, AncestorIds = libraries, Recursive = true }).Where(Ours))
        {
            if (ShowTmdbId(series.Path, visited) is { } id)
            {
                byTmdb.TryAdd("s:" + id, series.Id);
                byId[series.Id] = "s:" + id;
            }
        }

        _nfoIds = visited;

        var index = new Index(DateTime.UtcNow, byTmdb, byId);
        _index = index;
        return index;
    }

    // A show's TMDB id by its nfo's path, with the file's write time and length: the index is rebuilt every half hour,
    // and reading thousands of nfo files each time is most of its cost while hardly any of them change. Rebuilt from
    // the paths each pass visits, so shows that left the libraries don't stay.
    private static ConcurrentDictionary<string, (DateTime Written, long Length, string? Id)> _nfoIds = new(StringComparer.Ordinal);

    private static string? ShowTmdbId(string folder, ConcurrentDictionary<string, (DateTime Written, long Length, string? Id)> visited)
    {
        var nfo = Path.Combine(folder, "tvshow.nfo");
        try
        {
            var file = new FileInfo(nfo);
            if (!file.Exists)
            {
                return null;
            }

            if (!_nfoIds.TryGetValue(nfo, out var known) || known.Written != file.LastWriteTimeUtc || known.Length != file.Length)
            {
                known = (file.LastWriteTimeUtc, file.Length, LocalTitles.Canonical(XDocument.Load(nfo).Root?.Element(FollowFiles.TmdbElement)?.Value));
            }

            visited[nfo] = known;
            return known.Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }
}
