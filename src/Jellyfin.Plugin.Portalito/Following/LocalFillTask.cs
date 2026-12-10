using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Runs the local fill (<see cref="LocalFill"/>) over every mirrored show: Siguiendo and the Novedades libraries. A show
/// is matched to the local libraries' series by its TMDB id; the shows whose fill files changed are scanned. Queued by
/// <see cref="LocalFillTrigger"/> when a local episode arrives or the portal's copy of a filled episode does, and daily.
/// </summary>
public sealed class LocalFillTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly IFileSystem _fileSystem;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly ILogger<LocalFillTask> _logger;

    public LocalFillTask(ILibraryManager library, IApplicationPaths paths, IFileSystem fileSystem, IUserManager users, IUserDataManager userData, ILogger<LocalFillTask> logger)
    {
        _library = library;
        _users = users;
        _userData = userData;
        _paths = paths;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    public string Name => "Relleno local Portalito";

    public string Key => "PortalitoLocalFill";

    public string Description => "Agrega a las series de Portalito los capítulos que el portal aún no tiene y una biblioteca local sí.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(6, 30, 0).Ticks },
    };

    /// <summary>The library names the setting lists (<c>,</c> or <c>;</c> between them).</summary>
    internal static IReadOnlyList<string> Names(string? setting)
        => (setting ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The folders of the local libraries the setting names.</summary>
    internal IReadOnlyList<string> Locations(Configuration.PluginConfiguration config)
    {
        var names = Names(config.LocalFillLibraries);
        return _library.GetVirtualFolders()
            .Where(v => names.Contains(v.Name, StringComparer.OrdinalIgnoreCase))
            .SelectMany(v => v.Locations ?? Array.Empty<string>())
            .ToList();
    }

    /// <summary>Whether a library folder can be read and holds something (a mount that's down shows up empty).</summary>
    private static bool Readable(string folder)
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool Under(IEnumerable<string> folders, string? path)
        => path is not null && folders.Any(f => FollowLibrary.Contains(f, path));

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { } config)
        {
            return;
        }

        // Off, or no library by those names (renamed, removed): the pass still runs, with nothing local, so the fills
        // already written go. A library whose folder can't be read right now (a mount down) stops the pass instead: its
        // episodes would look gone and every fill would be removed.
        var locations = Names(config.LocalFillLibraries).Count == 0 ? Array.Empty<string>() : Locations(config);
        if (locations.Count > 0 && !locations.Any(Readable))
        {
            _logger.LogWarning("Local fill: the folders of {Names} can't be read right now; leaving the fills as they are", config.LocalFillLibraries);
            return;
        }

        if (locations.Count == 0 && Names(config.LocalFillLibraries).Count > 0)
        {
            _logger.LogWarning("Local fill: no library named {Names} on this server; removing the fills there are", config.LocalFillLibraries);
        }

        var local = locations.Count == 0 ? new Dictionary<int, List<LocalEpisode>>() : LocalIndex(locations);
        var roots = new[] { FollowLibrary.Root(config, _paths.DataPath), Recent.RecentLibraries.Root(config, _paths.DataPath) }
            .Where(Directory.Exists)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var shows = roots.SelectMany(r => Directory.EnumerateFiles(r, "tvshow.nfo", SearchOption.AllDirectories))
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var changed = new List<string>();
        var filled = 0;
        for (var i = 0; i < shows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = shows[i];
            try
            {
                var (tmdb, title, added) = LocalFill.ShowInfo(dir);
                var portal = LocalFill.PortalEpisodes(dir);
                var existing = LocalFill.ExistingFills(dir);
                var fills = tmdb is { } id && local.TryGetValue(id, out var episodes)
                    ? LocalFill.Plan(portal, episodes, existing)
                    : Array.Empty<LocalEpisode>();

                // A fill the portal now has goes. Jellyfin 12 makes two files of one SxxEyy versions of one episode, so the
                // portal's copy only becomes an item of its own once the link is gone; in that same scan it picks up the
                // fill's watch data by key (the show's key plus the numbers). If both are items already, it's copied here.
                foreach (var (season, number) in existing.Where(e => portal.Contains(e)))
                {
                    CarryOver(dir, season, number, cancellationToken);
                }

                filled += fills.Count;
                if (LocalFill.Apply(dir, title, fills, dateAdded: added))
                {
                    changed.Add(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Local fill: couldn't update {Show}", dir);
            }

            progress.Report(50.0 * (i + 1) / Math.Max(1, shows.Count));
        }

        for (var i = 0; i < changed.Count; i++)
        {
            if (_library.FindByPath(changed[i], isFolder: true) is Folder folder)
            {
                await folder.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(new DirectoryService(_fileSystem)), recursive: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            progress.Report(50 + (50.0 * (i + 1) / changed.Count));
        }

        _logger.LogInformation(
            "Local fill: {Episodes} episodes from the local libraries in Portalito's shows ({Shows} show folders changed, of {Total}; {Series} local series with a TMDB id)",
            filled,
            changed.Count,
            shows.Count,
            local.Count);
    }

    /// <summary>
    /// Copies every user's progress on a fill episode to the portal's copy of it, when theirs is newer and both are
    /// items of their own; otherwise Jellyfin carries it over by key when the link goes. False when there was nothing to copy to.
    /// </summary>
    private bool CarryOver(string showDir, int season, int number, CancellationToken cancellationToken)
    {
        var seasonDir = Path.Combine(showDir, FollowFiles.SeasonFolder(season));
        if (_library.FindByPath(Path.Combine(seasonDir, FollowFiles.EpisodeBase(season, number) + ".strm"), isFolder: false) is not { } portal)
        {
            return false;
        }

        var fill = Directory.Exists(seasonDir)
            ? Directory.EnumerateFiles(seasonDir, LocalFill.Prefix + FollowFiles.EpisodeBase(season, number) + ".*")
                .Select(f => _library.FindByPath(f, isFolder: false))
                .OfType<Episode>()
                .FirstOrDefault()
            : null;
        if (fill is null)
        {
            return true;
        }

        foreach (var user in FollowLibrary.AllUsers(_users))
        {
            if (_userData.GetUserData(user, fill) is { } from && _userData.GetUserData(user, portal) is { } to && WatchState.ShouldCopy(from, to))
            {
                WatchState.Copy(from, to);
                if (fill.RunTimeTicks is not { } a || portal.RunTimeTicks is not { } b || Math.Abs(a - b) > TimeSpan.FromSeconds(30).Ticks)
                {
                    to.PlaybackPositionTicks = 0; // another cut of the episode: the same position is another moment in it
                }

                _userData.SaveUserData(user, portal, to, UserDataSaveReason.Import, cancellationToken);
            }
        }

        return true;
    }

    /// <summary>The local libraries' episodes, by their series' TMDB id.</summary>
    private Dictionary<int, List<LocalEpisode>> LocalIndex(IReadOnlyList<string> locations)
    {
        var index = new Dictionary<int, List<LocalEpisode>>();
        // Never Portalito's own libraries, even if named: their episodes are the portal's (and the fills).
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var series = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, Recursive = true })
            .Where(s => Under(locations, s.Path) && !FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, s.Path));
        foreach (var show in series)
        {
            if (!int.TryParse(show.GetProviderId(MetadataProvider.Tmdb), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tmdb) || tmdb <= 0)
            {
                continue;
            }

            var episodes = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = new[] { show.Id },
                Recursive = true,
                IsVirtualItem = false,
            });
            if (!index.TryGetValue(tmdb, out var list))
            {
                index[tmdb] = list = new List<LocalEpisode>();
            }

            foreach (var e in episodes.OfType<Episode>())
            {
                if (e.Path is not { } path || LocalFill.IsFillPath(path) || path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(path) || (e.ParentIndexNumber ?? e.Season?.IndexNumber) is not int season || e.IndexNumber is not int number)
                {
                    continue;
                }

                list.Add(new LocalEpisode(season, number, path, e.Name, e.Overview, e.PremiereDate, e.RunTimeTicks, e.IndexNumberEnd));
            }
        }

        return index;
    }
}

/// <summary>
/// Queues <see cref="LocalFillTask"/> a few minutes after an episode arrives in or leaves a local fill library, or a
/// portal episode arrives in a mirrored show (a new or renamed show folder, or the portal's copy of a fill).
/// </summary>
public sealed class LocalFillTrigger : IHostedService, IDisposable
{
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(3);

    private readonly ILibraryManager _library;
    private readonly ITaskManager _tasks;
    private readonly IApplicationPaths _paths;
    private readonly object _gate = new();
    private Timer? _timer;
    private IReadOnlyList<string>? _locations;
    private DateTime _locationsAt;
    private string? _locationsFor;
    private string? _setting;

    public LocalFillTrigger(ILibraryManager library, ITaskManager tasks, IApplicationPaths paths)
    {
        _library = library;
        _tasks = tasks;
        _paths = paths;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnItemAdded;
        _library.ItemRemoved += OnItemRemoved;
        _library.ItemUpdated += OnItemUpdated;
        if (Plugin.Instance is { } plugin)
        {
            _setting = plugin.Configuration.LocalFillLibraries;
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnItemAdded;
        _library.ItemRemoved -= OnItemRemoved;
        _library.ItemUpdated -= OnItemUpdated;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    // A portal episode arriving (a new or renamed show, or the portal's copy of a fill), or a local one arriving.
    private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Consider(e.Item, mirrored: true);

    // A local episode gone (deleted or moved): its link would point at nothing.
    private void OnItemRemoved(object? sender, ItemChangeEventArgs e) => Consider(e.Item, mirrored: false);

    // The portal's copy of a fill arriving: Jellyfin 12 makes it a version of the fill's episode (two files of one SxxEyy),
    // which updates that item rather than adding one.
    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Episode { Path: { } path } && LocalFill.IsFillPath(path)
            && Path.GetDirectoryName(path) is { } dir
            && File.Exists(Path.Combine(dir, Path.GetFileNameWithoutExtension(path)[LocalFill.Prefix.Length..] + ".strm")))
        {
            Queue();
        }
    }

    // The setting changed (turned on, off, or other libraries): fill or clear now, not at the next daily run.
    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
    {
        if (e is Configuration.PluginConfiguration config && !string.Equals(config.LocalFillLibraries, _setting, StringComparison.Ordinal))
        {
            _setting = config.LocalFillLibraries;
            Queue();
        }
    }

    private void Queue()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = new Timer(_ => _tasks.QueueScheduledTask<LocalFillTask>(), null, Delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Consider(BaseItem item, bool mirrored)
    {
        if (item is not Episode { Path: { } path } || Plugin.Instance?.Configuration is not { } config || LocalFillTask.Names(config.LocalFillLibraries).Count == 0)
        {
            return;
        }

        var wanted = FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, path)
            ? mirrored && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            : LocalFillTask.Under(Locations(config), path);
        if (!wanted)
        {
            return;
        }

        Queue(); // one run a few minutes after the last change: a scan adds a whole season's episodes one by one
    }

    /// <summary>The fill libraries' folders, looked up at most once a minute (a scan reports thousands of episodes).</summary>
    private IReadOnlyList<string> Locations(Configuration.PluginConfiguration config)
    {
        lock (_gate)
        {
            if (_locations is null || DateTime.UtcNow - _locationsAt > TimeSpan.FromMinutes(1) || _locationsFor != config.LocalFillLibraries)
            {
                var names = LocalFillTask.Names(config.LocalFillLibraries);
                _locations = _library.GetVirtualFolders()
                    .Where(v => names.Contains(v.Name, StringComparer.OrdinalIgnoreCase))
                    .SelectMany(v => v.Locations ?? Array.Empty<string>())
                    .ToList();
                _locationsAt = DateTime.UtcNow;
                _locationsFor = config.LocalFillLibraries;
            }

            return _locations;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
        }
    }
}
