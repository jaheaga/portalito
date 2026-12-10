using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// The movies and series of the local libraries named in <c>LocalDuplicateLibraries</c>, each with the keys that tell it
/// is the same title as one of the portal's: its TMDB id and its names with their year. A local copy is usually filed
/// under its English name and the portal's under the Spanish one, so the names include TMDB's translations
/// (<see cref="Metadata.TmdbClient.TitlesAsync"/>, asked once per title and kept in <c>portalito/local-titles.json</c>).
/// Read by <see cref="TitleKeys"/> on every search, so it is held in memory and rebuilt in the background when it is
/// older than <see cref="KeptFor"/> or the setting changed. Off (null) while the setting is empty.
/// </summary>
public sealed class LocalTitles
{
    /// <summary>How long a snapshot is served before it is rebuilt: a title added to a local library is known within this.</summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(10);

    /// <summary>How long after a failed build the next one waits (the answers in between are left as they are, or use the last index).</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<LocalTitles> _logger;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, (DateTime Stamp, string? Id)> _nfo = new(StringComparer.Ordinal);
    private Dictionary<string, SavedTitle>? _saved;
    private volatile Snapshot? _snapshot;
    private DateTime _failedAt;
    private int _rebuilding;
    private int _fetching;
    private volatile bool _stale;

    public LocalTitles(ILibraryManager library, IApplicationPaths paths, IPortalitoServicesProvider services, ILogger<LocalTitles> logger)
    {
        _library = library;
        _paths = paths;
        _services = services;
        _logger = logger;
    }

    /// <summary>What TMDB says a title is called, as kept on disk.</summary>
    internal sealed record SavedTitle(List<string> Names, int? Year);

    /// <summary>The local titles at one moment, each with its keys.</summary>
    public sealed record Snapshot(DateTime At, string Setting, IReadOnlyDictionary<Guid, IReadOnlyList<string>> Keys);

    /// <summary>The current snapshot, or null while the setting names no library. Never blocks on a rebuild after the first.</summary>
    public Snapshot? Current(Configuration.PluginConfiguration config)
    {
        var setting = config.LocalDuplicateLibraries ?? string.Empty;
        if (LocalFillTask.Names(setting).Count == 0)
        {
            return null;
        }

        var held = _snapshot;
        if (held is not null && string.Equals(held.Setting, setting, StringComparison.Ordinal))
        {
            if ((_stale || DateTime.UtcNow - held.At >= KeptFor) && DateTime.UtcNow - _failedAt >= RetryAfter
                && Interlocked.CompareExchange(ref _rebuilding, 1, 0) == 0)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        Build(config, setting, replaceOther: false);
                    }
                    catch (Exception ex)
                    {
                        _failedAt = DateTime.UtcNow;
                        _logger.LogWarning(ex, "Local titles: couldn't rebuild the index; keeping the last one");
                    }
                    finally
                    {
                        Volatile.Write(ref _rebuilding, 0);
                    }
                });
            }

            return held;
        }

        // The first read, or the setting changed: built here, once (later rebuilds are in the background). A failure
        // (the library busy with a scan) leaves the filters off for this answer instead of failing it.
        lock (_gate)
        {
            if (_snapshot is { } fresh && string.Equals(fresh.Setting, setting, StringComparison.Ordinal))
            {
                return fresh;
            }

            if (DateTime.UtcNow - _failedAt < RetryAfter)
            {
                return null;
            }

            try
            {
                return Build(config, setting, replaceOther: true);
            }
            catch (Exception ex)
            {
                _failedAt = DateTime.UtcNow;
                _logger.LogWarning(ex, "Local titles: couldn't build the index; local copies are shown as they are for now");
                return null;
            }
        }
    }

    /// <summary>
    /// The TMDB key ("tmdb:m:603", "tmdb:s:1396") of a copy in one of the plugin's libraries: a movie's provider id, a
    /// show's <see cref="FollowFiles.TmdbElement"/> in its <c>tvshow.nfo</c> (read once per change of the file).
    /// </summary>
    public string? MirrorKey(BaseItem item)
    {
        if (item is not Folder)
        {
            return Canonical(item.GetProviderId(MetadataProvider.Tmdb)) is { } movie ? "tmdb:m:" + movie : null;
        }

        if (item.Path is not { Length: > 0 } folder)
        {
            return null;
        }

        var nfo = Path.Combine(folder, "tvshow.nfo");
        try
        {
            var stamp = File.GetLastWriteTimeUtc(nfo);
            if (!_nfo.TryGetValue(nfo, out var known) || known.Stamp != stamp)
            {
                known = (stamp, File.Exists(nfo) ? XDocument.Load(nfo).Root?.Element(FollowFiles.TmdbElement)?.Value : null);
                _nfo[nfo] = known;
            }

            return Canonical(known.Id) is { } id ? "tmdb:s:" + id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>A TMDB id as its plain number ("0603" is "603"), or null when it isn't one.</summary>
    internal static string? Canonical(string? id)
        => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// A local title's keys: its TMDB key, and a name key (<see cref="SearchDedupFilter.NameKey"/>) for each of its names
    /// with each of its years -- the library's and TMDB's can differ by one (a premiere late in December).
    /// </summary>
    internal static IReadOnlyList<string> KeysFor(bool isSeries, string? tmdb, IEnumerable<string?> names, IEnumerable<int?> years)
    {
        var keys = new List<string>();
        if (tmdb is { Length: > 0 })
        {
            keys.Add((isSeries ? "tmdb:s:" : "tmdb:m:") + tmdb);
        }

        var kind = (isSeries ? BaseItemKind.Series : BaseItemKind.Movie).ToString();
        var known = years.Where(y => y is > 0).Distinct().ToList();
        foreach (var name in names)
        {
            // A name that ends in its own "(year)" carries it; otherwise each known year.
            foreach (var year in known.Count == 0 ? new List<int?> { null } : known)
            {
                if (SearchDedupFilter.NameKey(kind, name, year) is { } key && !keys.Contains(key))
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    private Snapshot Build(Configuration.PluginConfiguration config, string setting, bool replaceOther)
    {
        // Names saved from here on mark it stale again; a build that fails leaves the mark as it found it.
        var wasStale = _stale;
        _stale = false;
        try
        {
            return BuildNow(config, setting, replaceOther);
        }
        catch
        {
            _stale |= wasStale;
            throw;
        }
    }

    private Snapshot BuildNow(Configuration.PluginConfiguration config, string setting, bool replaceOther)
    {
        var names = LocalFillTask.Names(setting);
        var mine = new[] { FollowLibrary.Root(config, _paths.DataPath), Recent.RecentLibraries.Root(config, _paths.DataPath) };
        bool Ours(string location) => mine.Any(root => FollowLibrary.Contains(root, location) || string.Equals(root, location, StringComparison.Ordinal));

        // Never one of the plugin's own libraries, even if named: its titles are the portal's.
        var libraries = _library.GetVirtualFolders()
            .Where(f => names.Contains(f.Name, StringComparer.OrdinalIgnoreCase) && !(f.Locations ?? Array.Empty<string>()).Any(Ours))
            .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();

        var saved = Saved();
        var keys = new Dictionary<Guid, IReadOnlyList<string>>();
        var unknown = new List<(int Id, bool IsSeries)>();
        if (libraries.Length > 0)
        {
            var kinds = new[] { BaseItemKind.Movie, BaseItemKind.Series };
            foreach (var item in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = kinds, AncestorIds = libraries, Recursive = true }))
            {
                var series = item is MediaBrowser.Controller.Entities.TV.Series;

                // The id as a number, so "0603" is told as 603: the form the names are saved under and a mirror's key has.
                string? tmdb = null;
                SavedTitle? more = null;
                if (int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
                {
                    tmdb = number.ToString(CultureInfo.InvariantCulture);
                    lock (saved)
                    {
                        saved.TryGetValue((series ? "s:" : "m:") + tmdb, out more);
                    }

                    if (more is null)
                    {
                        unknown.Add((number, series));
                    }
                }

                keys[item.Id] = KeysFor(
                    series,
                    tmdb,
                    new[] { item.Name, item.OriginalTitle }.Concat(more?.Names ?? Enumerable.Empty<string>()),
                    new[] { item.ProductionYear, more?.Year });
            }
        }

        var snapshot = new Snapshot(DateTime.UtcNow, setting, keys);

        // A background rebuild that finishes after the setting changed must not put the old setting's titles back.
        if (replaceOther || _snapshot is not { } held || string.Equals(held.Setting, setting, StringComparison.Ordinal))
        {
            _snapshot = snapshot;
        }

        if (unknown.Count > 0)
        {
            FetchNames(unknown);
        }

        return snapshot;
    }

    /// <summary>Asks TMDB, in the background, what the titles not asked yet are called; the next snapshot has their names.</summary>
    private void FetchNames(IReadOnlyList<(int Id, bool IsSeries)> titles)
    {
        if (Interlocked.CompareExchange(ref _fetching, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (_services.Get().Tmdb is not { } tmdb)
                {
                    return;
                }

                var saved = Saved();
                var found = 0;
                var failed = 0;
                foreach (var (id, series) in titles.Distinct())
                {
                    // TMDB not answering several times in a row is TMDB being down: the rest is asked with a later snapshot.
                    if (failed >= MaxFailures)
                    {
                        break;
                    }

                    // An id TMDB doesn't know comes back with no names, and is kept too: it isn't asked again.
                    if (await tmdb.TitlesAsync(id, series, CancellationToken.None).ConfigureAwait(false) is not { } answer)
                    {
                        failed++;
                        continue;
                    }

                    failed = 0;
                    lock (saved)
                    {
                        saved[(series ? "s:" : "m:") + id.ToString(CultureInfo.InvariantCulture)] = new SavedTitle(answer.Names.ToList(), answer.Year);
                    }

                    if (++found % SaveEvery == 0)
                    {
                        Save(saved);
                    }
                }

                if (found > 0)
                {
                    Save(saved);
                    _stale = true; // rebuilt at the next read
                    _logger.LogInformation("Local titles: TMDB's names for {Count} local titles (of {Asked} asked)", found, titles.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Local titles: couldn't ask TMDB for names right now");
            }
            finally
            {
                Volatile.Write(ref _fetching, 0);
            }
        });
    }

    private const int MaxFailures = 5;

    private const int SaveEvery = 100;

    private string SavedPath => Path.Combine(_paths.DataPath, "portalito", "local-titles.json");

    private Dictionary<string, SavedTitle> Saved()
    {
        lock (_gate)
        {
            if (_saved is not null)
            {
                return _saved;
            }

            try
            {
                _saved = File.Exists(SavedPath)
                    ? JsonSerializer.Deserialize<Dictionary<string, SavedTitle>>(File.ReadAllText(SavedPath)) ?? new(StringComparer.Ordinal)
                    : new(StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _saved = new(StringComparer.Ordinal);
            }

            return _saved;
        }
    }

    private void Save(Dictionary<string, SavedTitle> saved)
    {
        try
        {
            string text;
            lock (saved)
            {
                text = JsonSerializer.Serialize(saved);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(SavedPath)!);
            var temp = SavedPath + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, SavedPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Local titles: couldn't save the names ({Reason})", ex.Message);
        }
    }
}
