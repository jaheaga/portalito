using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Portal;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Keeps the visible "Novedades" libraries holding the configured catalogs' newest released titles, so they reach
/// Jellyfin's "Recently added" home rows -- which, like Next Up, only read libraries, never channels:
/// <list type="bullet">
/// <item><b>Películas</b>: the <see cref="RecentPlanner.TitlesPerLibrary"/> newest released movies of
/// <c>RecentMoviesCatalog</c>, one folder each (.strm, .nfo dated by release, images; TMDB fills blanks and adds art).</item>
/// <item><b>Series</b> and <b>Anime</b>: the <see cref="RecentPlanner.ShowsPerLibrary"/> newest released shows of
/// <c>RecentSeriesCatalog</c> / <c>RecentAnimeCatalog</c>, each with all its episodes, written like a "Siguiendo" show
/// (<see cref="ShowMirror"/>) and dated by its latest release.</item>
/// </list>
/// A title someone is watching, finished or marked favorite lately stays after dropping out of the newest, so nobody's
/// progress vanishes. Each library is created on first use, shared with whoever can open the channel, and scanned when
/// its files changed. Playback goes through Jellyfin's own streaming, as for "Siguiendo" (<see cref="FollowPlaybackFilter"/>).
/// </summary>
public sealed class RecentSyncTask : IScheduledTask
{
    private readonly IChannelManager _channels;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserViewManager _views;
    private readonly IUserDataManager _userData;
    private readonly IApplicationPaths _paths;
    private readonly IFileSystem _fileSystem;
    private readonly IPortalitoServicesProvider _services;
    private readonly RuntimeStore _runtimes;
    private readonly LibraryCleaner _cleaner;
    private readonly ILogger<RecentSyncTask> _logger;

    // AniList's fan-voted recommendations for anime seeds ("Para ti"): public, no key. One client for the server's
    // lifetime, so its week-long cache and its call spacing hold across runs.
    private static readonly AniListClient AniList = new(new HttpAniListTransport(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }), TimeProvider.System);

    private readonly ITaskManager _tasks;

    // Logos for IPTV channels (the same durable map and community set the "TV IPTV" tab fills); none when not given.
    private readonly ChannelLogoStore? _channelLogos;
    private readonly Metadata.CommunityLogoResolver? _logoResolver;

    public RecentSyncTask(
        IChannelManager channels,
        ILibraryManager library,
        IUserManager users,
        IUserViewManager views,
        IUserDataManager userData,
        IApplicationPaths paths,
        IFileSystem fileSystem,
        IPortalitoServicesProvider services,
        RuntimeStore runtimes,
        LibraryCleaner cleaner,
        ILogger<RecentSyncTask> logger,
        ITaskManager tasks,
        ChannelLogoStore? channelLogos = null,
        Metadata.CommunityLogoResolver? logoResolver = null,
        Following.ImageStore? images = null)
    {
        // Asked for so it exists before the first image is wanted (the writers reach it through ImageStore.Shared).
        _ = images;
        _channelLogos = channelLogos;
        _logoResolver = logoResolver;
        _tasks = tasks;
        _channels = channels;
        _library = library;
        _users = users;
        _views = views;
        _userData = userData;
        _paths = paths;
        _fileSystem = fileSystem;
        _services = services;
        _runtimes = runtimes;
        _cleaner = cleaner;
        _logger = logger;
    }

    public string Name => "Sincronizar Portalito · Novedades";

    public string Key => "PortalitoRecentSync";

    public string Description => "Mantiene las bibliotecas de inicio de Portalito (Novedades, géneros, series y plataformas) para las filas \"Agregado recientemente\", y quita las que se desactivaron.";

    public string Category => "Portalito";

    // Daily, at night: a full run is thousands of portal calls (every show's episodes, every row's searches), and what
    // it brings -- the day's new titles and episodes -- doesn't need more (owner decision 2026-12-01). Run it by hand
    // (Scheduled Tasks) to fill new libraries right away.
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks },
    };

    /// <summary>
    /// How old a show's files may be before a run refetches its episodes: under a day, so the daily run refreshes every
    /// show (a run that started a little later than the last one still counts it as due).
    /// </summary>
    private static readonly TimeSpan ShowRefresh = TimeSpan.FromHours(20);

    /// <summary>Up to this many titles in a library built from a row (where a browsing row stops at 60).</summary>
    public const int CategoryCap = 150;

    /// <summary>TMDB pages (of 20) a category library reads: enough for <see cref="CategoryCap"/> after the titles the portal lacks.</summary>
    private const int SeriesPages = 8;

    private const int MoviePages = 10;

    /// <summary>
    /// TMDB pages a library reads when its row leaves languages out (<c>nolang=</c>): those are dropped after fetching,
    /// so a list mostly in them (popular animated series are mostly anime) needs more pages to fill the library.
    /// </summary>
    internal const int FilteredPages = 20;

    /// <summary>How many TMDB pages a category library built from <paramref name="row"/> reads.</summary>
    internal static int LibraryPages(FeaturedRow row, bool series)
        => TmdbLists.ExcludedLanguages(row).Count > 0 ? FilteredPages : series ? SeriesPages : MoviePages;

    // A row browser for libraries that define their own rows when no Destacado rows are configured (services.Discovery
    // is null then); kept across runs for its title-match cache, rebuilt if the TMDB client changes.
    private Catalog.DiscoveryBrowser? _ownBrowser;

    /// <summary>The titles a library should hold now: movies, or series seasons (each with its release day, if known).</summary>
    private sealed record Titles(IReadOnlyList<RecentMovie> Movies, IReadOnlyList<(string SeasonId, DateTime? Released)> Seasons);

    /// <summary>
    /// One library this task keeps: where it lives, what it's called, and where its titles come from. A null
    /// <see cref="Titles"/> means "can't tell right now" (the library stays as it was). <see cref="GuardPartial"/>: a
    /// list far shorter than the library is taken as cut short (a Destacado row whose searches partly failed) -- not for
    /// a ranked library, whose size changes by design.
    /// </summary>
    private sealed record Target(
        string Key,
        MirrorLibrarySpec Spec,
        string Root,
        string StoreName,
        bool Shows,
        string Source,
        int ShowCap,
        bool DatedByEpisodes,
        bool GuardPartial,
        Func<PortalitoServices, CancellationToken, Task<Titles?>> Fetch,
        string? LiveFolder = null,
        ForYouUser? ForUser = null,
        bool Rotates = false,
        bool Ranked = false,
        bool Iptv = false,
        ForYouUser? Owner = null)
    {
        /// <summary>A library of movies and series side by side ("Para ti", "Top 10 de hoy", a personal one), with art in high resolution.</summary>
        public bool Mixed => ByPlace || Owner is not null;

        /// <summary>
        /// A mixed library whose titles are dated by their place in the list ("Para ti", "Top 10 de hoy"), so one kept only
        /// because someone is watching it goes after the listed ones; a personal library is dated by release instead.
        /// </summary>
        public bool ByPlace => ForUser is not null || Ranked;

        /// <summary>The user only this library is for ("Para ti", a personal one); null for a shared library.</summary>
        public ForYouUser? OnlyFor => ForUser ?? Owner;

        /// <summary>The tag its titles carry so only their owner sees them; null for a shared library.</summary>
        public string? OwnerTag => OnlyFor is null ? null : FollowLibrary.OwnerTag(OnlyFor.Id);
    }

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => RunAsync(progress, forYouOnly: false, null, cancellationToken);

    /// <summary>
    /// The sync: every library, or only the "Para ti" ones (<paramref name="forYouOnly"/>, what <see cref="ForYouSyncTask"/>
    /// runs after someone finishes a title).
    /// </summary>
    /// <param name="onlyUsers">With <paramref name="forYouOnly"/>: just these people's "Para ti" (who watched or marked
    /// something); null for everyone's.</param>
    /// <param name="liveOnly">Only the "En vivo" libraries (what <see cref="LiveSyncTask"/> runs every hour): a channel
    /// the account or the portal added or dropped during the day shows up, or goes, without waiting for the nightly sync.</param>
    internal async Task RunAsync(IProgress<double> progress, bool forYouOnly, IReadOnlySet<Guid>? onlyUsers, CancellationToken cancellationToken, bool liveOnly = false)
    {
        if (Plugin.Instance?.Configuration is not { } config)
        {
            return;
        }

        // Libraries switched off go first -- and even when nothing is left on. A failure there never stops the sync.
        try
        {
            await _cleaner.RemoveTurnedOffAsync(config).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Novedades: couldn't remove the libraries switched off; trying again on the next run");
        }

        var forYouUsers = ForYouAudience.Users(_users, _library);
        var planned = RecentLibraries.Plan(config, _paths.DataPath, forYouUsers)
            .Where(p => !forYouOnly || p.Group == LibraryGroup.ForYou)
            .ToList();
        foreach (var skipped in planned.Where(p => p.Enabled && p.Problem is not null && p.Group == LibraryGroup.Custom))
        {
            _logger.LogWarning("Novedades: the custom library {Library} can't be built ({Problem})", skipped.Name, skipped.Problem);
        }

        if (!planned.Any(p => p.Active))
        {
            _logger.LogDebug("Novedades: no library set up");
            return;
        }

        PortalitoServices services;
        try
        {
            services = _services.Get();
        }
        catch (PortalException ex)
        {
            _logger.LogInformation("Novedades: the plugin isn't configured yet ({Reason})", ex.Message);
            return;
        }

        var channels = await _channels.GetChannelsInternalAsync(new ChannelQuery()).ConfigureAwait(false);
        if (channels.Items.FirstOrDefault(c => c.Name == "Portalito VOD") is not { } channel)
        {
            _logger.LogInformation("Novedades: the Portalito VOD channel isn't registered yet");
            return;
        }

        var targets = Targets(services, planned.Where(p => p.Active).ToList(), forYouUsers, channel.Id);

        if (forYouOnly && onlyUsers is { Count: > 0 })
        {
            targets = targets.Where(t => t.ForUser is { } user && onlyUsers.Contains(user.Id)).ToList();
        }

        if (liveOnly)
        {
            targets = targets.Where(t => t.LiveFolder is not null).ToList();
            if (targets.Count == 0)
            {
                progress.Report(100);
                return;
            }
        }

        // A refresh of some people's existing "Para ti", or of the "En vivo" rows, leaves everyone's library order as it is; a library created on
        // the way still gets placed.
        // A live-only run places libraries only if it actually created one (checked after the run): a library that can't
        // be built (a folder the portal doesn't list) would otherwise rearrange everyone's rows every hour.
        var missing = targets.Where(t => new FollowLibrary(_library, _users, _logger, t.Spec).Find(t.Root) is null).ToList();
        var placeAll = !liveOnly && ((!forYouOnly) || onlyUsers is not { Count: > 0 } || missing.Count > 0);
        var mirror = new ShowMirror(_runtimes, _logger, "Novedades", ShowRefresh);

        // Someone just created has no library order yet, so until the end of this run (minutes, with every "Para ti")
        // their home would list the libraries A-Z. They get the plugin's order now; the full arrangement still runs after.
        if (placeAll && Plugin.Instance?.Configuration is { ArrangeLibraries: true } arrangeNow)
        {
            await ArrangeLibrariesAsync(arrangeNow, onlyUnordered: true).ConfigureAwait(false);
        }

        // Live TV first: a folder is one listing call, so a row just ticked shows up in seconds instead of after every
        // other library's titles. Only the order of the work: where each row sits on the home screen follows the plan's.
        var liveFirst = targets.OrderBy(t => t.LiveFolder is null).ToList();
        for (var i = 0; i < liveFirst.Count; i++)
        {
            var target = liveFirst[i];
            var done = i; // Progress<T> may report after the loop moved on

            var share = new Progress<double>(p => progress.Report((100.0 * done + p) / targets.Count));
            // Held while the library is written, so switching it off mid-sync removes it once the sync is done with it.
            var gate = LibraryCleaner.Lock(target.Spec.MarkerFile);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (StillWanted(target.Key))
                {
                    await (target.LiveFolder == RecentLibraries.TodayLiveFolder
                        ? SyncTodayAsync(channel.Id, target)
                        : target.LiveFolder is { } folder
                        ? SyncLiveAsync(services, channel.Id, target, folder, cancellationToken)
                        : SyncAsync(services, mirror, channel.Id, target, share, cancellationToken)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One library failing (a portal outage, a full disk) leaves the others to run.
                _logger.LogError(ex, "Novedades: the {Library} library couldn't be synced; trying again on the next run", target.Spec.Name);
            }
            finally
            {
                gate.Release();
            }
        }

        if (liveOnly)
        {
            placeAll = missing.Any(t => new FollowLibrary(_library, _users, _logger, t.Spec).Find(t.Root) is not null);
        }

        if (placeAll)
        {
            await PlaceLibrariesAsync(targets, services.Tmdb).ConfigureAwait(false);
        }

        ScanAfterRenames();

        // TMDB's answers from this run kept for the next one, even across a restart.
        if (services.Tmdb is { } tmdbClient && PortalitoRuntime.TmdbCachePath is { } cachePath)
        {
            tmdbClient.SaveCache(cachePath);
        }

        progress.Report(100);
    }

    /// <summary>
    /// After a library was renamed (<see cref="FollowLibrary.TakeRenamed"/>), Jellyfin's own library scan, as its own
    /// "rename library" does: the library's entry under its old folder can stay in everyone's list next to the new name
    /// otherwise (until a restart; measured on a busy server 2026-12-06), and the scan is what drops an entry whose folder
    /// is gone. Not when a scan is already running (it does the same).
    /// </summary>
    private void ScanAfterRenames()
    {
        if (!FollowLibrary.TakeRenamed())
        {
            return;
        }

        if (_tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "RefreshLibrary") is { } scan && scan.State == TaskState.Idle)
        {
            _logger.LogInformation("Libraries were renamed: queueing a library scan to drop their old entries");
            _tasks.QueueScheduledTask(scan.ScheduledTask, new TaskOptions());
        }
    }

    /// <summary>
    /// The order the plugin's libraries take in each user's library list -- and so in their home screen's rows -- when
    /// they first appear: after the server's own libraries, in <see cref="LibraryPresets.All"/>'s order, then the custom ones
    /// (owner decision 2026-12-01). A user who reorders them keeps their order.
    /// </summary>
    private async Task PlaceLibrariesAsync(IReadOnlyList<Target> targets, TmdbClient? tmdb)
    {
        if (Plugin.Instance?.Configuration is { ArrangeLibraries: true } config)
        {
            await ArrangeLibrariesAsync(config, tmdb).ConfigureAwait(false);
            return;
        }

        var found = targets
            .Select(t => (Target: t, Id: new FollowLibrary(_library, _users, _logger, t.Spec).Find(t.Root)?.Id))
            .Where(f => f.Id is not null)
            .ToList();
        var ours = found.Select(f => f.Id!.Value).ToList();
        var first = found.Where(f => f.Target.OnlyFor is not null).Select(f => f.Id!.Value).ToHashSet();
        if (ours.Count == 0)
        {
            return;
        }

        var placed = 0;
        foreach (var user in FollowLibrary.AllUsers(_users))
        {
            var displayed = _views.GetUserViews(new MediaBrowser.Model.Library.UserViewQuery { User = user }).Select(v => v.Id).ToList();
            if (RecentLibraries.Order(displayed, user.GetPreferenceValues<Guid>(PreferenceKind.OrderedViews), ours, first) is { } order)
            {
                user.SetPreference(PreferenceKind.OrderedViews, order);
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
                placed++;
            }
        }

        if (placed > 0)
        {
            _logger.LogInformation("Novedades: placed new libraries after the server's own for {Users} users", placed);
        }
    }

    /// <summary>
    /// Puts every user's libraries in the plugin's order (<see cref="RecentLibraries.Arrange"/>, <c>ArrangeLibraries</c>):
    /// the same order the web client's home rows and the Wholphin home (<see cref="Web.WholphinHome"/>) follow.
    /// </summary>
    internal async Task<int> ArrangeLibrariesAsync(PluginConfiguration config, TmdbClient? tmdb = null, bool onlyUnordered = false)
    {
        var inSeason = RecentLibraries.InSeason(config.SeasonalLibraries, DateTime.Now);
        var found = RecentLibraries.Plan(config, _paths.DataPath, ForYouAudience.Users(_users, _library))
            .Where(p => p.Wanted && p.Spec is not null)
            .Select(p => (Plan: p, Id: new FollowLibrary(_library, _users, _logger, p.Spec).Find(p.Root!)?.Id))
            .Where(f => f.Id is not null)
            .ToList();
        if (found.Count == 0)
        {
            return 0;
        }

        var ours = found.Select(f => f.Id!.Value).ToList();
        var lead = found.Where(f => f.Plan.Group is LibraryGroup.ForYou or LibraryGroup.Top or LibraryGroup.Personal || f.Plan.Key == RecentLibraries.TodayKey).Select(f => f.Id!.Value).ToHashSet();
        var seasonal = found.Where(f => inSeason.Contains(f.Plan.Name)).Select(f => f.Id!.Value).ToHashSet();
        var last = found.Where(f => f.Plan.Group == LibraryGroup.Live && f.Plan.Key != RecentLibraries.TodayKey).Select(f => f.Id!.Value).ToHashSet();

        // A person's rows below the fixed ones follow their taste (RowOrder): each library's main genres and titles,
        // matched against what they watched.
        // Read only once a user needs them (the pass for people without an order usually has nobody).
        var ordered = config.PersonalRowOrder
            ? found.Where(f => f.Plan.Group is LibraryGroup.Novedades or LibraryGroup.Platforms or LibraryGroup.Genres or LibraryGroup.Series or LibraryGroup.Custom
                               && !seasonal.Contains(f.Id!.Value)).ToList()
            : new();
        var profiles = new Lazy<Dictionary<Guid, (IReadOnlyCollection<string> Traits, HashSet<string> Titles)>>(
            () => ordered.ToDictionary(f => f.Id!.Value, f => LibraryProfile(f.Id!.Value, f.Plan.Row)));
        var newRows = found.Where(f => f.Plan.Group == LibraryGroup.Novedades).Select(f => f.Id!.Value).ToHashSet();
        var names = found.ToDictionary(f => f.Id!.Value, f => f.Plan.Name);
        var liveFirst = config.LiveFirstUsers
            .Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var arranged = 0;
        foreach (var user in FollowLibrary.AllUsers(_users))
        {
            if (onlyUnordered && user.GetPreferenceValues<Guid>(PreferenceKind.OrderedViews).Length > 0)
            {
                continue;
            }

            var displayed = _views.GetUserViews(new MediaBrowser.Model.Library.UserViewQuery { User = user }).Select(v => v.Id).ToList();
            var current = user.GetPreferenceValues<Guid>(PreferenceKind.OrderedViews);
            var affinity = ordered.Count > 1 ? await RowScoresAsync(user, tmdb, profiles.Value, newRows).ConfigureAwait(false) : null;
            if (RecentLibraries.Arrange(displayed, current, ours, lead, seasonal, last, affinity, liveFirst.Contains(user.Username)) is { } order)
            {
                user.SetPreference(PreferenceKind.OrderedViews, order);
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
                arranged++;
                if (affinity is not null)
                {
                    // Places among the rows that were there before and still are, so a row added or gone moves nobody.
                    var before = current.Where(id => affinity.ContainsKey(id) && order.Contains(id)).ToList();
                    var moved = order.Where(before.Contains).Select((id, place) => (id, place, was: before.IndexOf(id)))
                        .Where(m => m.was >= 0 && m.was != m.place)
                        .Select(m => $"{names.GetValueOrDefault(m.id)} {m.was + 1}\u2192{m.place + 1}")
                        .ToList();
                    if (moved.Count > 0)
                    {
                        _logger.LogInformation("Row order: {User} moved {Moves}", user.Username, string.Join(", ", moved));
                    }
                }
            }
        }

        if (arranged > 0)
        {
            _logger.LogInformation("Novedades: arranged the libraries of {Users} users", arranged);
        }

        return arranged;
    }

    /// <summary>
    /// A library's traits -- the three genres its titles carry most (in Spanish, as the libraries write them), plus its
    /// country (<see cref="WithCountry"/>) -- and its titles' keys (<see cref="RowOrder.TitleKey"/>).
    /// </summary>
    private (IReadOnlyCollection<string> Traits, HashSet<string> Titles) LibraryProfile(Guid libraryId, Metadata.FeaturedRow? row)
    {
        var items = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, AncestorIds = new[] { libraryId }, Limit = 200 });
        var genres = items
            .SelectMany(i => i.Genres.Select(GenreLabels.ToSpanish).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => g.Key)
            .ToList();
        return (WithCountry(genres, row), TitleKeys(items).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The <see cref="RowOrder.TitleKey"/> of each title with a TMDB id, in order: its provider id, or for a show the
    /// plugin wrote (no provider id), <see cref="FollowFiles.TmdbElement"/> in its <c>tvshow.nfo</c>.
    /// </summary>
    private static IEnumerable<string> TitleKeys(IEnumerable<BaseItem> titles)
    {
        foreach (var item in titles)
        {
            var series = item is MediaBrowser.Controller.Entities.TV.Series;
            var id = item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb);
            if (series && !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _) && item.Path is { Length: > 0 } folder)
            {
                id = ShowTmdb(folder);
            }

            if (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var tmdb) && tmdb > 0)
            {
                yield return RowOrder.TitleKey(tmdb, series);
            }
        }
    }

    /// <summary>The TMDB id the plugin wrote in a show folder's <c>tvshow.nfo</c>; null when there's none or it can't be read.</summary>
    private static string? ShowTmdb(string folder)
    {
        var nfo = Path.Combine(folder, "tvshow.nfo");
        try
        {
            return File.Exists(nfo) ? System.Xml.Linq.XDocument.Load(nfo).Root?.Element(FollowFiles.TmdbElement)?.Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// A person's row scores (<see cref="RowOrder"/>): genres against their taste, titles against what they watched lately,
    /// blended with the scores saved last run, and saved again. Null when they watched nothing yet (the set order).
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, double>?> RowScoresAsync(
        User user,
        TmdbClient? tmdb,
        IReadOnlyDictionary<Guid, (IReadOnlyCollection<string> Traits, HashSet<string> Titles)> profiles,
        IReadOnlyCollection<Guid> newRows)
    {
        var taste = await TasteAsync(user, tmdb).ConfigureAwait(false);
        var watched = TitleKeys(WatchedTitles(user)).ToList();
        var raw = profiles.ToDictionary(p => p.Key, p => (RecentLibraries.Affinity(p.Value.Traits, taste), RowOrder.Usage(p.Value.Titles, watched)));
        if (RowOrder.Scores(raw, newRows) is not { } scores)
        {
            return null;
        }

        var path = RowOrder.SavedPath(_paths.DataPath, user.Id);
        RowOrder.Saved? saved = null;
        try
        {
            saved = File.Exists(path) ? RowOrder.Read(await File.ReadAllTextAsync(path).ConfigureAwait(false)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Novedades: couldn't read {User}'s row scores ({Reason})", user.Username, ex.Message);
        }

        var today = DateTime.Now;
        var earlier = RowOrder.Base(saved, today);
        var smoothed = RowOrder.Smooth(earlier, scores);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, RowOrder.Write(new RowOrder.Saved(today.Date, earlier?.ToDictionary(e => e.Key, e => e.Value), smoothed.ToDictionary(e => e.Key, e => e.Value)))).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Novedades: couldn't save {User}'s row scores ({Reason})", user.Username, ex.Message);
        }

        return smoothed;
    }

    /// <summary>
    /// A library made from one country's titles (TMDB <c>country=KR</c>: "Series coreanas") also counts that country as one
    /// of its traits, so someone who watches mostly Korean dramas finds it above "Romance", whose genres are the same.
    /// </summary>
    private static IReadOnlyCollection<string> WithCountry(IReadOnlyCollection<string> genres, Metadata.FeaturedRow? row)
        => row?.Params.TryGetValue("country", out var country) == true && !string.IsNullOrWhiteSpace(country)
            ? genres.Append(CountryTrait(country)).ToList()
            : genres;

    private static string CountryTrait(string country) => "country:" + country.Trim().ToUpperInvariant();

    /// <summary>
    /// A person's taste: the genres of what they watched here (<see cref="WatchedGenres"/>) plus, with TMDB, the genres
    /// and countries of the history imported for them (<see cref="ForYou.ImportedPath"/>: another server, Netflix) and
    /// the countries of what they watched here -- each title counted once.
    /// </summary>
    private async Task<Dictionary<string, int>> TasteAsync(User user, TmdbClient? tmdb)
    {
        var (taste, watched) = WatchedTaste(user);
        if (tmdb is null)
        {
            return taste;
        }

        var titles = watched;
        var imported = ForYou.ImportedPath(_paths.DataPath, user.Id);
        if (File.Exists(imported))
        {
            try
            {
                titles = titles.Concat(ForYou.ParseImported(await File.ReadAllTextAsync(imported).ConfigureAwait(false))
                    .Where(s => s.TmdbId is not null)
                    .OrderByDescending(s => s.LastPlayed ?? DateTime.MinValue)
                    .Take(ImportedTasteTitles)
                    .Select(s => (s.TmdbId!.Value, s.IsSeries, true)))
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
            {
                _logger.LogWarning(ex, "Novedades: the imported history of {User} couldn't be read for their row order", user.Username);
            }
        }

        foreach (var (id, isSeries, withGenres) in titles.DistinctBy(t => (t.Item1, t.Item2)))
        {
            var (genres, countries) = await tmdb.TasteAsync(id, isSeries, CancellationToken.None).ConfigureAwait(false);
            var traits = countries.Select(CountryTrait);
            if (withGenres)
            {
                traits = traits.Concat(genres.Select(GenreLabels.ToSpanish));
            }

            foreach (var trait in traits.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                taste[trait] = taste.GetValueOrDefault(trait) + 1;
            }
        }

        return taste;
    }

    /// <summary>How many imported titles, newest first, count towards a person's row order.</summary>
    private const int ImportedTasteTitles = 100;

    /// <summary>
    /// <see cref="WatchedGenres"/>, plus the TMDB ids of those titles (their genres already counted), for their countries.
    /// </summary>
    private (Dictionary<string, int> Taste, List<(int, bool, bool)> Titles) WatchedTaste(User user)
    {
        var titles = WatchedTitles(user);
        var ids = titles
            .Select(i => (Id: i.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb), Series: i is MediaBrowser.Controller.Entities.TV.Series))
            .Where(t => int.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(t => (int.Parse(t.Id!, CultureInfo.InvariantCulture), t.Series, false))
            .ToList();
        return (CountGenres(titles), ids);
    }

    /// <summary>How many of the titles a person watched lately carry each genre (a series counted once, by its own genres).</summary>
    private Dictionary<string, int> WatchedGenres(User user) => CountGenres(WatchedTitles(user));

    private static Dictionary<string, int> CountGenres(IEnumerable<BaseItem> titles)
        => titles
            .SelectMany(i => i.Genres.Select(GenreLabels.ToSpanish).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The titles a person watched lately: movies, and the series of the episodes, each once.</summary>
    private List<BaseItem> WatchedTitles(User user)
    {
        var played = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            IsPlayed = true,
            OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
            Limit = 200,
        });
        return played
            .Select(i => i is MediaBrowser.Controller.Entities.TV.Episode e ? (BaseItem?)e.Series : i)
            .OfType<BaseItem>()
            .DistinctBy(i => i.Id)
            .ToList();
    }

    /// <summary>Whether the library <paramref name="key"/> is still switched on (and buildable) in the latest saved settings.</summary>
    private bool StillWanted(string key)
        => Plugin.Instance?.Configuration is { } now
           && RecentLibraries.Plan(now, _paths.DataPath, ForYouAudience.Users(_users, _library)).Any(p => p.Key == key && p.Active);

    /// <summary>The libraries to keep, in <see cref="RecentLibraries.Plan"/>'s order, with where their titles come from.</summary>
    private List<Target> Targets(PortalitoServices services, IReadOnlyList<PlannedLibrary> active, IReadOnlyList<ForYouUser> users, Guid channelId)
    {
        var targets = new List<Target>();
        var browser = Browser(services);
        foreach (var library in active)
        {
            var spec = library.Spec!;
            var root = library.Root!;
            var store = RecentLibraries.StoreOf(spec.MarkerFile);
            if (library.ForUser is { } userId)
            {
                if (browser is null || users.FirstOrDefault(u => u.Id == userId) is not { } who)
                {
                    continue;
                }

                targets.Add(new Target(library.Key, spec, root, store, false, "recomendaciones", ForYou.Cap, DatedByEpisodes: false, GuardPartial: false, (s, ct) => ForYouAsync(s, browser, who, channelId, ct), ForUser: who));
                continue;
            }

            if (library.Owner is { } ownerId)
            {
                if (browser is null || users.FirstOrDefault(u => u.Id == ownerId) is not { } owner || library.Rows is not { Count: > 0 } rows)
                {
                    continue;
                }

                var definitions = rows.Select(r => LibraryRow(r, TmdbLists.Sources[r.Source].IsSeries == true)).ToList();
                targets.Add(new Target(
                    library.Key,
                    spec,
                    root,
                    store,
                    false,
                    library.Name,
                    CategoryCap,
                    DatedByEpisodes: true,
                    GuardPartial: true,
                    (s, ct) => PersonalAsync(s, browser, definitions, ct),
                    Rotates: Plugin.Instance?.Configuration.RotateRows == true,
                    Owner: owner));
                continue;
            }

            if (library.Group == LibraryGroup.Top)
            {
                if (browser is not null)
                {
                    targets.Add(new Target(library.Key, spec, root, store, false, "tendencias de hoy", RecentLibraries.TopCount, DatedByEpisodes: false, GuardPartial: false, (s, ct) => TopAsync(s, browser, ct), Ranked: true));
                }

                continue;
            }

            if (library.LiveFolder is { } liveFolder)
            {
                targets.Add(new Target(library.Key, spec, root, store, false, liveFolder, 0, DatedByEpisodes: false, GuardPartial: false, (_, _) => Task.FromResult<Titles?>(null), liveFolder, Iptv: library.Iptv));
                continue;
            }

            if (library.Catalog is { } catalog)
            {
                var minVotes = library.Key == LibraryPresets.NovedadesAnime ? RecentPlanner.MinVotesAnime : RecentPlanner.MinVotes;
                var shows = library.Shows;
                targets.Add(new Target(library.Key, spec, root, store, shows, catalog, RecentPlanner.ShowsPerLibrary, DatedByEpisodes: false, GuardPartial: false, (s, ct) => NewestAsync(s, catalog, shows, minVotes, library.Key, ct)));
                continue;
            }

            if (library.Row is not { } row || browser is null)
            {
                _logger.LogWarning("Novedades: the {Library} library needs the TMDB key", library.Name);
                continue;
            }

            var series = library.Shows;
            var definition = LibraryRow(row, series);
            targets.Add(new Target(
                library.Key,
                spec,
                root,
                store,
                series,
                row.Label,
                CategoryCap,
                DatedByEpisodes: true,
                GuardPartial: true,
                (s, ct) => RowAsync(s, browser, definition, series, ct),
                Rotates: Plugin.Instance?.Configuration.RotateRows == true));
        }

        return targets;
    }

    /// <summary>A row as a library reads it: more of the TMDB list than the browsing row does.</summary>
    private static FeaturedRow LibraryRow(FeaturedRow row, bool series)
        => new(row.Label, row.Source, new Dictionary<string, string>(row.Params, StringComparer.OrdinalIgnoreCase) { ["pages"] = LibraryPages(row, series).ToString(CultureInfo.InvariantCulture) });

    /// <summary>
    /// A personal library's titles (<c>PersonalLibraries</c>): each row's, movies and series together, up to
    /// <see cref="CategoryCap"/> in all (<see cref="RecentLibraries.Share"/>). Null when a row couldn't be read right now
    /// (the library stays as it was).
    /// </summary>
    private async Task<Titles?> PersonalAsync(PortalitoServices services, DiscoveryBrowser browser, IReadOnlyList<FeaturedRow> rows, CancellationToken cancellationToken)
    {
        var movies = new List<RecentMovie>();
        var seasons = new List<(string SeasonId, DateTime? Released)>();
        foreach (var row in rows)
        {
            var series = TmdbLists.Sources[row.Source].IsSeries == true;
            if (await RowAsync(services, browser, row, series, cancellationToken).ConfigureAwait(false) is not { } titles)
            {
                return null;
            }

            movies.AddRange(titles.Movies.Where(m => !movies.Any(k => k.ContentId == m.ContentId)));
            seasons.AddRange(titles.Seasons.Where(t => !seasons.Any(k => k.SeasonId == t.SeasonId)));
        }

        var (movieCount, showCount) = RecentLibraries.Share(movies.Count, seasons.Count, CategoryCap);
        return new Titles(movies.Take(movieCount).ToList(), seasons.Take(showCount).ToList());
    }

    /// <summary>
    /// A Novedades library's titles: the best-rated of the catalog's recent releases (<see cref="RecentPlanner.TopRated{T}"/>),
    /// each dated by its place so the "Recently added" row lists them best-rated first (with <c>RotateRows</c>, each moved
    /// up to <see cref="Rotation.Spread"/> places a day: <see cref="Rotation.Jitter"/>). Without a TMDB key there are no
    /// ratings: then simply the newest releases, dated by release.
    /// </summary>
    private async Task<Titles?> NewestAsync(PortalitoServices services, string catalogName, bool shows, int minVotes, string libraryKey, CancellationToken cancellationToken)
    {
        // With RotateRows, the ranked titles move a few places a day (Rotation.Jitter); which titles are kept, and the
        // order the library is filled in, still follow the rating.
        var rotate = Plugin.Instance?.Configuration.RotateRows == true;
        if (RecentLibraries.FindCatalog(services.Catalogs.Entries, catalogName) is not { } catalog)
        {
            _logger.LogWarning("Novedades: no catalog called \"{Catalog}\" in the Catalogs setting", catalogName);
            return null;
        }

        var today = DateTime.Now;
        var since = today.Date.AddDays(-RecentPlanner.RankWindowsDays[^1]);
        var listing = await ListingAsync(services, catalog.Code, since, cancellationToken).ConfigureAwait(false);
        if (shows)
        {
            var seasons = RecentPlanner.NewestSeasons(listing, today);
            if (services.Tmdb is not { } tmdb)
            {
                return new Titles(Array.Empty<RecentMovie>(), seasons.Select(c => (c.SeasonId, (DateTime?)c.Released)).ToList());
            }

            var rated = await RateAsync(seasons.Where(c => c.Released.Date > since).ToList(), c => new TitleQuery(c.Name, c.Alias, c.Released.Year, IsSeries: true, c.ImdbId), c => c.Released, tmdb, cancellationToken).ConfigureAwait(false);

            // The portal's anime catalog also carries western cartoons (South Park, Miraculous...): "Anime nuevo" keeps
            // Japanese shows only. A show someone is watching still stays until they finish (the sync's own rule).
            if (libraryKey == LibraryPresets.NovedadesAnime)
            {
                rated = await JapaneseOnlyAsync(rated, tmdb, cancellationToken).ConfigureAwait(false);
            }

            // Room for seasons of one show and for seasons the portal can't place: the library itself stops at ShowsPerLibrary.
            var best = RecentPlanner.TopRated(rated, today, minVotes, RecentPlanner.MinFill, RecentPlanner.ShowsPerLibrary * 3 / 2);
            var places = rotate ? Rotation.Jitter(best.Select(c => c.SeasonId).ToList(), libraryKey, today) : null;
            return new Titles(Array.Empty<RecentMovie>(), best.Select((c, rank) => (c.SeasonId, (DateTime?)RecentPlanner.RankAdded(today, places?.GetValueOrDefault(c.SeasonId, rank) ?? rank))).ToList());
        }

        var movies = RecentPlanner.NewestMovies(listing, today, int.MaxValue, Runtime);
        if (services.Tmdb is null)
        {
            return new Titles(movies.Take(RecentPlanner.TitlesPerLibrary).ToList(), Array.Empty<(string, DateTime?)>());
        }

        // Ranked by TMDB's rating alone (a cached lookup each); the full enrichment -- artwork, names -- is for the ones
        // kept, when the library is written (SyncMoviesAsync), not for every candidate.
        var ratedMovies = await RateAsync(
            movies.Where(m => m.Released.Date > since).ToList(),
            m => new TitleQuery(m.Title, m.OriginalTitle, m.Year, IsSeries: false, m.ImdbId),
            m => m.Released,
            services.Tmdb,
            cancellationToken).ConfigureAwait(false);
        var top = RecentPlanner.TopRated(
            ratedMovies.Select(r => r with { Item = r.Item with { Rating = (float?)r.Rating ?? r.Item.Rating, Votes = r.Votes } }).ToList(),
            today,
            minVotes,
            RecentPlanner.MinFill,
            RecentPlanner.TitlesPerLibrary);
        var moviePlaces = rotate ? Rotation.Jitter(top.Select(m => m.ContentId).ToList(), libraryKey, today) : null;
        return new Titles(top.Select((m, rank) => m with { Added = RecentPlanner.RankAdded(today, moviePlaces?.GetValueOrDefault(m.ContentId, rank) ?? rank) }).ToList(), Array.Empty<(string, DateTime?)>());
    }

    /// <summary>The rated shows whose TMDB countries of origin include Japan (<see cref="RecentPlanner.IsJapanese"/>); one TMDB didn't match stays.</summary>
    private async Task<IReadOnlyList<Rated<T>>> JapaneseOnlyAsync<T>(IReadOnlyList<Rated<T>> rated, TmdbClient tmdb, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        var keep = await Task.WhenAll(rated.Select(async r =>
        {
            if (r.TmdbId is not { } id)
            {
                return true;
            }

            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return RecentPlanner.IsJapanese((await tmdb.TasteAsync(id, isSeries: true, cancellationToken).ConfigureAwait(false)).Countries);
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
        var kept = rated.Where((_, i) => keep[i]).ToList();
        if (kept.Count < rated.Count)
        {
            _logger.LogInformation("Novedades: Anime nuevo left out {Count} non-Japanese shows", rated.Count - kept.Count);
        }

        return kept;
    }

    /// <summary>TMDB's rating and vote count for each candidate (none for one TMDB doesn't know or won't answer for).</summary>
    private async Task<IReadOnlyList<Rated<T>>> RateAsync<T>(IReadOnlyList<T> candidates, Func<T, TitleQuery> query, Func<T, DateTime> released, TmdbClient tmdb, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        return await Task.WhenAll(candidates.Select(async c =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var info = await tmdb.LookupAsync(query(c), cancellationToken).ConfigureAwait(false);
                return new Rated<T>(c, released(c), info?.Rating, info?.Votes, info?.Id);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return new Rated<T>(c, released(c), null, null);
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <summary>The row browser category libraries use: Destacado's, else one of the task's own (needs the TMDB key).</summary>
    private DiscoveryBrowser? Browser(PortalitoServices services)
    {
        if (services.Discovery is { } discovery)
        {
            return discovery;
        }

        if (services.Tmdb is not { } tmdb)
        {
            return null;
        }

        if (_ownBrowser is null || !ReferenceEquals(_ownTmdb, tmdb))
        {
            _ownBrowser = new DiscoveryBrowser(tmdb, TimeProvider.System, Array.Empty<FeaturedRow>());
            _ownTmdb = tmdb;
        }

        return _ownBrowser;
    }

    private TmdbClient? _ownTmdb;

    /// <summary>
    /// The listing fingerprint of every series season seen this run (<see cref="ShowMirror.Signal"/>), by season id: what
    /// tells a show with nothing new from one to fetch again, without asking the portal.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _signals = new(StringComparer.Ordinal);

    private void RememberSignals(IEnumerable<JsonObject> items)
    {
        foreach (var item in items)
        {
            if (RecentPlanner.IsSeries(item) && PortalJson.Str(item["contentId"]) is { } season && ShowMirror.Signal(item) is { } signal)
            {
                _signals[season] = signal;
            }
        }
    }

    /// <summary>A row's portal titles (a category library): its series seasons in row order, or its released movies.</summary>
    private async Task<Titles?> RowAsync(PortalitoServices services, DiscoveryBrowser browser, FeaturedRow definition, bool series, CancellationToken cancellationToken)
    {
        IReadOnlyList<RowTitle> row;
        try
        {
            row = await browser.RowAsync(services.Portal, definition, CategoryCap, Math.Max(TmdbLists.MaxLibraryPages, FilteredPages), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PortalException or HttpRequestException or System.Text.Json.JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("Novedades: the row \"{Row}\" couldn't be built ({Reason})", definition.Label, ex.Message);
            return null;
        }

        var items = row.Select(t => t.Item).ToList();
        RememberSignals(items);
        return series
            ? new Titles(Array.Empty<RecentMovie>(), items.Where(RecentPlanner.IsSeries).Select(i => (PortalJson.Str(i["contentId"])!, RecentPlanner.Released(i))).Where(s => VodItemId.IsSafePart(s.Item1)).ToList())
            : new Titles(items.Where(i => !RecentPlanner.IsSeries(i)).Select(i => RecentPlanner.Movie(i, Runtime)).OfType<RecentMovie>().Where(m => m.Released.Date <= DateTime.Now.Date).ToList(), Array.Empty<(string, DateTime?)>());
    }

    // ---- "Para ti" ----

    /// <summary>The TMDB list a "Para ti" library falls back on: this week's trending movies and series.</summary>
    private static readonly FeaturedRow Trending = new("Tendencias", "trending", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["window"] = "week" });

    /// <summary>
    /// A user's "Para ti" titles (<see cref="ForYou"/>): TMDB's recommendations for what they watched -- their Jellyfin
    /// history plus any imported one -- the portal has, best first, topped up with trending titles; dated by place so the
    /// home row keeps that order. Null when it can't tell right now (the library stays as it was).
    /// </summary>
    private async Task<Titles?> ForYouAsync(PortalitoServices services, DiscoveryBrowser browser, ForYouUser who, Guid channelId, CancellationToken cancellationToken)
    {
        if (services.Tmdb is not { } tmdb || _users.GetUserById(who.Id) is not { } user)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var history = History(user, channelId).Concat(Imported(who)).ToList();
        var seeds = await WithTmdbIdsAsync(tmdb, history, now, cancellationToken).ConfigureAwait(false);
        var picked = ForYou.PickSeeds(seeds, now);
        var exclude = seeds.Where(s => s.TmdbId is not null).Select(ForYou.Key).ToHashSet(StringComparer.Ordinal);

        var shownPath = ForYou.ShownPath(_paths.DataPath, who.Id);
        var shown = ForYou.ParseShown(ReadOrNull(shownPath));
        IReadOnlyList<TmdbEntry> ranked = Array.Empty<TmdbEntry>();
        var fromAniList = 0;
        if (ForYou.Enough(picked, now))
        {
            var (lists, failedLists, aniList) = await RecommendationsAsync(tmdb, picked, useAniList: true, cancellationToken).ConfigureAwait(false);
            fromAniList = aniList;

            // TMDB down for a while: a trending-only list would replace everyone's picks. Left as it was instead.
            if (failedLists * 2 > picked.Count)
            {
                _logger.LogWarning("Novedades: TMDB didn't answer for most of {User}'s titles; their \"Para ti\" is left as it was", who.Name);
                return null;
            }

            ranked = ForYou.Rank(lists, exclude, now, shown);
        }

        IReadOnlyList<TmdbEntry> trending;
        try
        {
            trending = await tmdb.ListAsync(Trending, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            trending = Array.Empty<TmdbEntry>();
        }

        // What the library holds since less than a day stays in it (ForYou.HoldFor): looked for first, then put back
        // in rank order.
        var heldPath = ForYou.HeldPath(_paths.DataPath, user.Id);
        List<ForYouHeld> held;
        try
        {
            held = ForYou.ParseHeld(File.Exists(heldPath) ? File.ReadAllText(heldPath) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            held = new List<ForYouHeld>();
        }

        var candidates = ForYou.WithFallback(ranked, trending, exclude, shown);
        IReadOnlyList<RowTitle> resolved;
        int failedSearches;
        try
        {
            (resolved, failedSearches) = await browser.ResolveAllAsync(services.Portal, ForYou.WithHeld(candidates, held, exclude, now), ForYou.Cap, cancellationToken).ConfigureAwait(false);
            resolved = resolved.OrderBy(r => ForYou.Place(candidates, r.Source)).ToList();
        }
        catch (Exception ex) when (ex is PortalException or HttpRequestException or System.Text.Json.JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("Novedades: couldn't find {User}'s recommendations in the portal ({Reason})", who.Name, ex.Message);
            return null;
        }

        // The portal failing some searches leaves a short list that would delete the rest of the library.
        if (failedSearches > 0 && resolved.Count < ForYou.Cap)
        {
            _logger.LogWarning("Novedades: the portal didn't answer {Failed} searches for {User}'s \"Para ti\"; left as it was", failedSearches, who.Name);
            return null;
        }

        _logger.LogInformation(
            "Novedades: {Library} from {Seeds} titles watched ({Imported} imported, {AniList} anime recommended by AniList): {Picks} recommended, {Found} in the portal",
            ForYouName(who),
            picked.Count,
            history.Count(h => h.OriginalTitle == ImportedMark),
            fromAniList,
            ranked.Count,
            resolved.Count);
        if (Plugin.Instance?.Configuration is { } config)
        {
            ForYou.MarkStarter(Path.Combine(RecentLibraries.ForYouRoot(config, _paths.DataPath), who.Id.ToString("N", CultureInfo.InvariantCulture)), ranked.Count == 0);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(heldPath)!);
            File.WriteAllText(heldPath, System.Text.Json.JsonSerializer.Serialize(ForYou.UpdateHeld(held, resolved.Select(r => r.Source).OfType<TmdbEntry>(), ranked.Select(e => ForYou.Key(e.IsSeries, e.Id)).ToHashSet(StringComparer.Ordinal), now)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Novedades: couldn't record what {User}'s \"Para ti\" holds ({Reason})", who.Name, ex.Message);
        }

        // What the home row shows now, for the next run's fading (ForYou.ShownPenalty). A record that can't be written
        // only costs the fading.
        var visible = resolved.Take(ForYou.Visible).Select(r => r.Source).OfType<TmdbEntry>().Select(e => ForYou.Key(e.IsSeries, e.Id));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(shownPath)!);
            File.WriteAllText(shownPath, ForYou.SerializeShown(ForYou.UpdateShown(shown, visible, user.LastActivityDate, now)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Novedades: couldn't record what {User}'s \"Para ti\" shows ({Reason})", who.Name, ex.Message);
        }

        return InRankOrder(resolved);
    }

    /// <summary>
    /// The offline check of the "Para ti" scoring: for each user (or the one named <paramref name="only"/>), their
    /// <see cref="ForYou.HeldOut"/> latest watched titles are hidden, the rest scored the way a run would (before the portal
    /// match, without the shown fading), and the hidden titles found in the first <see cref="ForYou.Cap"/> counted -- for
    /// the current scoring and the one before it. Changes nothing. Null when TMDB isn't set up.
    /// </summary>
    public async Task<ForYouCheckReport?> CheckForYouAsync(string? only, CancellationToken cancellationToken)
    {
        PortalitoServices services;
        try
        {
            services = _services.Get();
        }
        catch (PortalException)
        {
            return null;
        }

        if (services.Tmdb is not { } tmdb)
        {
            return null;
        }

        var channels = await _channels.GetChannelsInternalAsync(new ChannelQuery()).ConfigureAwait(false);
        var channelId = channels.Items.FirstOrDefault(c => c.Name == "Portalito VOD")?.Id ?? Guid.Empty;
        var now = DateTime.UtcNow;
        var results = new List<ForYouCheckUser>();
        foreach (var who in _cleaner.ForYouUsers().Where(u => only is null || string.Equals(u.Name, only, StringComparison.OrdinalIgnoreCase)))
        {
            if (_users.GetUserById(who.Id) is not { } user)
            {
                continue;
            }

            // As a run would see it, less the hidden titles: every title watched is excluded, the seeds are capped after.
            var history = History(user, channelId).Concat(Imported(who)).ToList();
            var seeds = ForYou.Merge(await WithTmdbIdsAsync(tmdb, history, now, cancellationToken).ConfigureAwait(false));
            var (kept, hidden) = ForYou.HoldOut(seeds);
            if (hidden.Count == 0 || !ForYou.Enough(kept, now, ForYouModel.Legacy))
            {
                results.Add(new ForYouCheckUser(who.Name, seeds.Count, Array.Empty<string>(), 0, 0, Array.Empty<string>(), Array.Empty<string>(), "too little history"));
                continue;
            }

            var exclude = kept.Select(ForYou.Key).ToHashSet(StringComparer.Ordinal);
            var legacy = ForYou.PickSeeds(kept, now, ForYouModel.Legacy);
            var current = ForYou.PickSeeds(kept, now, ForYouModel.Current);

            // The previous scoring used TMDB's recommendations only; the current one asks AniList for anime seeds.
            var (legacyLists, legacyFailed, _) = await RecommendationsAsync(tmdb, legacy, useAniList: false, cancellationToken).ConfigureAwait(false);
            var (currentLists, currentFailed, _) = await RecommendationsAsync(tmdb, current, useAniList: true, cancellationToken).ConfigureAwait(false);
            var failed = legacyFailed + currentFailed;

            // A run would keep the old row then (ForYouAsync): scoring this one would only lower the totals.
            if (legacyFailed * 2 > legacy.Count || currentFailed * 2 > current.Count)
            {
                results.Add(new ForYouCheckUser(who.Name, seeds.Count, Array.Empty<string>(), 0, 0, Array.Empty<string>(), Array.Empty<string>(), $"TMDB didn't answer for {failed} of {legacy.Count + current.Count} lookups; not scored"));
                continue;
            }

            IReadOnlyList<TmdbEntry> RankWith(IReadOnlyList<(ForYouSeed Seed, IReadOnlyList<TmdbEntry> Recommended)> lists, ForYouModel model)
                => ForYou.Enough(lists.Select(l => l.Seed), now, model)
                    ? ForYou.Rank(lists, exclude, now, null, model)
                    : Array.Empty<TmdbEntry>();

            IReadOnlyList<string> Found(IReadOnlyList<TmdbEntry> ranked)
                => hidden.Where(h => ForYou.Hits(ranked, new[] { h }) > 0).Select(h => h.Title).ToList();

            var legacyFound = Found(RankWith(legacyLists, ForYouModel.Legacy));
            var currentFound = Found(RankWith(currentLists, ForYouModel.Current));
            results.Add(new ForYouCheckUser(
                who.Name,
                seeds.Count,
                hidden.Select(h => h.Title).ToList(),
                legacyFound.Count,
                currentFound.Count,
                legacyFound,
                currentFound,
                failed > 0 ? $"TMDB didn't answer for {failed} titles" : null));
        }

        var scored = results.Where(r => r.Hidden.Count > 0).ToList();
        var report = new ForYouCheckReport(
            ForYou.Cap,
            scored.Count,
            scored.Sum(r => r.Hidden.Count),
            scored.Sum(r => r.LegacyHits),
            scored.Sum(r => r.CurrentHits),
            results);
        _logger.LogInformation(
            "Novedades: \"Para ti\" check over {Users} users: {Current}/{Hidden} hidden titles recommended back (before: {Legacy})",
            report.Users,
            report.CurrentHits,
            report.Hidden,
            report.LegacyHits);
        return report;
    }

    /// <summary>
    /// The recommendations for each seed, four at a time: for an anime seed with <paramref name="useAniList"/>, AniList's
    /// (<see cref="AnimeRecommendationsAsync"/>) when it gives at least <see cref="MinAniListEntries"/>; otherwise TMDB's.
    /// A seed TMDB didn't answer for gets none and is counted; so is one AniList recommended for.
    /// </summary>
    private static async Task<((ForYouSeed Seed, IReadOnlyList<TmdbEntry> Recommended)[] Lists, int Failed, int FromAniList)> RecommendationsAsync(TmdbClient tmdb, IReadOnlyList<ForYouSeed> seeds, bool useAniList, CancellationToken cancellationToken)
    {
        var failed = 0;
        var fromAniList = 0;
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        var lists = await Task.WhenAll(seeds.Select(async seed =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (useAniList && await AnimeRecommendationsAsync(tmdb, seed, cancellationToken).ConfigureAwait(false) is { Count: >= MinAniListEntries } anime)
                {
                    Interlocked.Increment(ref fromAniList);
                    return (seed, anime);
                }

                return (seed, await tmdb.RecommendationsAsync(seed.TmdbId!.Value, seed.IsSeries, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                Interlocked.Increment(ref failed);
                return (seed, (IReadOnlyList<TmdbEntry>)Array.Empty<TmdbEntry>());
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
        return (lists, failed, fromAniList);
    }

    /// <summary>Fewer AniList recommendations than this for an anime seed (few found on TMDB), and TMDB's are used instead.</summary>
    private const int MinAniListEntries = 4;

    /// <summary>
    /// AniList's recommendations for a seed TMDB calls Japanese animation (<see cref="RecentPlanner.IsAnime"/>), each
    /// turned into its TMDB entry (looked up by its English or romaji title and native one) so it is matched, excluded
    /// when seen and faded like any other; null when the seed isn't anime or AniList couldn't help. AniList is searched
    /// by the seed's TMDB English and original names, then the ones Jellyfin has.
    /// </summary>
    private static async Task<IReadOnlyList<TmdbEntry>?> AnimeRecommendationsAsync(TmdbClient tmdb, ForYouSeed seed, CancellationToken cancellationToken)
    {
        if (seed.TmdbId is not { } id)
        {
            return null;
        }

        var (genres, countries) = await tmdb.TasteAsync(id, seed.IsSeries, cancellationToken).ConfigureAwait(false);
        if (!RecentPlanner.IsAnime(genres, countries))
        {
            return null;
        }

        // TMDB's first year, not Jellyfin's: a mirrored series can carry a later season's year.
        var (english, original, year) = await tmdb.NamesAsync(id, seed.IsSeries, cancellationToken).ConfigureAwait(false);
        if (await AniList.RecommendationsAsync(new[] { english, original, seed.OriginalTitle, seed.Title }, year ?? seed.Year, seed.IsSeries, cancellationToken).ConfigureAwait(false) is not { Count: > 0 } recommended)
        {
            return null;
        }

        var entries = new List<TmdbEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in recommended)
        {
            var name = title.English ?? title.Romaji!;
            TmdbInfo? info;
            try
            {
                info = await tmdb.LookupAsync(new TitleQuery(name, title.Native ?? title.Romaji, title.Year, IsSeries: !title.IsMovie), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                continue; // one title TMDB didn't answer for: the rest still count
            }

            if (info?.Id is not { } tmdbId)
            {
                continue;
            }

            var entry = new TmdbEntry(
                tmdbId.ToString(CultureInfo.InvariantCulture),
                !title.IsMovie,
                info.Title ?? name,
                title.English,
                info.OriginalTitle ?? title.Native,
                info.Year ?? title.Year,
                info.PosterUrl,
                info.Rating);
            if (seen.Add(ForYou.Key(entry.IsSeries, entry.Id)))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>A file's text, or null when it's missing or can't be read.</summary>
    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Titles matched in the portal as movies and series seasons, each dated by its place so the home row keeps that order.</summary>
    private Titles InRankOrder(IReadOnlyList<RowTitle> resolved)
    {
        var today = DateTime.Now;
        var movies = new List<RecentMovie>();
        var seasons = new List<(string SeasonId, DateTime? Released)>();
        RememberSignals(resolved.Select(r => r.Item));
        for (var rank = 0; rank < resolved.Count; rank++)
        {
            var item = resolved[rank].Item;
            if (RecentPlanner.IsSeries(item))
            {
                if (PortalJson.Str(item["contentId"]) is { } season && VodItemId.IsSafePart(season))
                {
                    seasons.Add((season, RecentPlanner.RankAdded(today, rank)));
                }
            }
            else if (RecentPlanner.Movie(item, Runtime) is { } movie && movie.Released.Date <= today.Date)
            {
                movies.Add(movie with { Added = RecentPlanner.RankAdded(today, rank) });
            }
        }

        return new Titles(movies, seasons);
    }

    /// <summary>TMDB's trending movies and series of the day: what "Top 10 de hoy" ranks.</summary>
    private static readonly FeaturedRow TrendingToday = new("Top 10 de hoy", "trending", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["window"] = "day" });

    /// <summary>
    /// "Top 10 de hoy": TMDB's trending titles of the day, in their order, that the portal has (the first
    /// <see cref="RecentLibraries.TopCount"/>). Null when it can't tell right now (the library stays as it was).
    /// </summary>
    private async Task<Titles?> TopAsync(PortalitoServices services, DiscoveryBrowser browser, CancellationToken cancellationToken)
    {
        if (services.Tmdb is not { } tmdb)
        {
            return null;
        }

        try
        {
            var trending = await tmdb.ListAsync(TrendingToday, cancellationToken).ConfigureAwait(false);
            var (resolved, failed) = await browser.ResolveAllAsync(services.Portal, trending, RecentLibraries.TopCount, cancellationToken).ConfigureAwait(false);
            if (failed > 0 && resolved.Count < RecentLibraries.TopCount)
            {
                _logger.LogWarning("Novedades: the portal didn't answer {Failed} searches for \"Top 10 de hoy\"; left as it was", failed);
                return null;
            }

            return InRankOrder(resolved);
        }
        catch (Exception ex) when (ex is PortalException or HttpRequestException or System.Text.Json.JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("Novedades: \"Top 10 de hoy\" couldn't be built ({Reason})", ex.Message);
            return null;
        }
    }

    private static string ForYouName(ForYouUser who) => RecentLibraries.ForYou(who).Name;

    /// <summary>Marks an imported seed (in its otherwise unused <see cref="ForYouSeed.OriginalTitle"/>), for the log's count.</summary>
    private const string ImportedMark = "\u0000imported";

    /// <summary>The user's imported history (<see cref="ForYou.ImportedPath"/>), if any; an unreadable file is logged and skipped.</summary>
    private IEnumerable<ForYouSeed> Imported(ForYouUser who)
    {
        var path = ForYou.ImportedPath(_paths.DataPath, who.Id);
        if (!File.Exists(path))
        {
            return Array.Empty<ForYouSeed>();
        }

        try
        {
            return ForYou.ParseImported(File.ReadAllText(path)).Select(s => s with { OriginalTitle = ImportedMark });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Novedades: couldn't read {User}'s imported history ({Reason})", who.Name, ex.Message);
            return Array.Empty<ForYouSeed>();
        }
    }

    /// <summary>How many of a user's most recent plays a "Para ti" library reads (besides favorites and ones in progress).</summary>
    private const int HistoryPlays = 300;

    /// <summary>
    /// What the user watched, one seed per title: movies, and series (from their episodes or a favorite series) -- in the
    /// server's libraries and in the Portalito channel. TMDB ids come from Jellyfin's provider ids when known.
    /// </summary>
    private IReadOnlyList<ForYouSeed> History(User user, Guid channelId)
    {
        var items = new List<BaseItem>();
        foreach (var scoped in new[] { false, true })
        {
            InternalItemsQuery Query() => new(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Series },
                ChannelIds = scoped ? new[] { channelId } : Array.Empty<Guid>(),
            };

            var played = Query();
            played.IsPlayed = true;
            played.OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) };
            played.Limit = HistoryPlays;
            var resumable = Query();
            resumable.IsResumable = true;
            var favorite = Query();
            favorite.IsFavorite = true;
            var recent = Query();
            recent.OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) };
            recent.Limit = HistoryPlays;
            foreach (var query in new[] { played, resumable, favorite, recent })
            {
                items.AddRange(_library.GetItemList(query));
            }
        }

        var now = DateTime.UtcNow;
        var seeds = new Dictionary<string, ForYouSeed>(StringComparer.Ordinal);
        var episodesPlayed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var shows = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var config = Plugin.Instance?.Configuration;
        foreach (var item in items.DistinctBy(i => i.Id))
        {
            if (_userData.GetUserData(user, item) is not { } data || !(data.Played || data.IsFavorite || data.PlaybackPositionTicks > 0 || data.LastPlayedDate is not null))
            {
                continue;
            }

            // A live channel's play state is cleared when it stops (RecentTrigger): it would read as a movie dropped.
            if (config is not null && FollowPlaybackFilter.IsLive(config, _paths.DataPath, item.Path))
            {
                continue;
            }

            // An episode stands for its series.
            var episode = item as MediaBrowser.Controller.Entities.TV.Episode;
            BaseItem title = (BaseItem?)episode?.Series ?? item;
            var isSeries = episode is not null || item is MediaBrowser.Controller.Entities.TV.Series;
            var name = episode is not null ? episode.Series?.Name ?? episode.SeriesName : item.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var tmdb = int.TryParse(title.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (int?)null;
            var key = (isSeries ? "s:" : "m:") + (tmdb?.ToString(CultureInfo.InvariantCulture) ?? TmdbMatching.Normalize(name));
            if (isSeries)
            {
                // Copies of a show (the channel's, a mirrored library's) are one title: episodes count once, by number.
                if ((episode?.Series ?? item as MediaBrowser.Controller.Entities.TV.Series) is { } show)
                {
                    (shows.TryGetValue(key, out var ids) ? ids : shows[key] = new HashSet<Guid>()).Add(show.Id);
                }

                if (episode is not null && data.Played)
                {
                    (episodesPlayed.TryGetValue(key, out var played) ? played : episodesPlayed[key] = new HashSet<string>(StringComparer.Ordinal)).Add(EpisodeKey(episode));
                }
            }

            var seed = new ForYouSeed(
                tmdb,
                isSeries,
                name,
                episode is not null ? episode.Series?.ProductionYear : item.ProductionYear,
                data.LastPlayedDate,
                data.IsFavorite,
                data.Played,
                ImdbId: title.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Imdb),
                Abandoned: !isSeries && ForYou.IsAbandonedMovie(data.Played, data.PlaybackPositionTicks, item.RunTimeTicks, data.LastPlayedDate, data.IsFavorite, now));
            seeds[key] = seeds.TryGetValue(key, out var known)
                ? known with
                {
                    LastPlayed = new[] { known.LastPlayed, seed.LastPlayed }.Max(),
                    Favorite = known.Favorite || seed.Favorite,
                    Finished = known.Finished || seed.Finished,
                    Abandoned = known.Abandoned && seed.Abandoned,
                }
                : seed;
        }

        // A series' engagement: its distinct episodes played. The window above holds only the latest plays, so a show
        // that has fewer there than counts as full is counted again from its own episodes, latest played first (a
        // query each, the most recent first, at most MaxSeriesQueries per run); one past that keeps the window's count
        // and is never taken as dropped.
        var queries = 0;
        foreach (var (key, seed) in seeds.Where(s => s.Value.IsSeries).OrderByDescending(s => s.Value.LastPlayed ?? DateTime.MinValue).ToList())
        {
            var played = episodesPlayed.TryGetValue(key, out var set) ? set.Count : 0;
            var abandoned = false;
            if (played < ForYou.EpisodesForFull && shows.TryGetValue(key, out var ids) && queries < MaxSeriesQueries)
            {
                queries++;
                played = Math.Max(played, CountEpisodes(user, ids, true));
                if (ForYou.IsAbandonedSeries(played, int.MaxValue, seed.LastPlayed, seed.Favorite, now) && queries < MaxSeriesQueries)
                {
                    queries++;
                    abandoned = ForYou.IsAbandonedSeries(played, CountEpisodes(user, ids, null), seed.LastPlayed, seed.Favorite, now);
                }
            }

            seeds[key] = seed with { EpisodesPlayed = played, Abandoned = abandoned };
        }

        return seeds.Values.ToList();
    }

    /// <summary>At most this many episode queries per run go to counting a user's series (<see cref="CountEpisodes"/>).</summary>
    private const int MaxSeriesQueries = 150;

    /// <summary>
    /// How many distinct episodes (<see cref="EpisodeKey"/>) the copies <paramref name="shows"/> of a series have -- played
    /// ones only with <paramref name="played"/> true. Read in episode order and capped, enough to tell a couple from
    /// <see cref="ForYou.EpisodesForFull"/> with a few copies of each, without loading a long show whole.
    /// </summary>
    private int CountEpisodes(User user, IReadOnlyCollection<Guid> shows, bool? played)
        => _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = shows.ToArray(),
                IsVirtualItem = false,
                IsPlayed = played,
                OrderBy = new[] { (ItemSortBy.ParentIndexNumber, SortOrder.Ascending), (ItemSortBy.IndexNumber, SortOrder.Ascending) },
                Limit = EpisodeCountLimit,
            })
            .OfType<MediaBrowser.Controller.Entities.TV.Episode>()
            .Select(EpisodeKey)
            .Distinct(StringComparer.Ordinal)
            .Count();

    /// <summary>The most episodes <see cref="CountEpisodes"/> reads for one series.</summary>
    private const int EpisodeCountLimit = 40;

    /// <summary>An episode told apart across copies of its show: season and number, or its own id without them.</summary>
    private static string EpisodeKey(MediaBrowser.Controller.Entities.TV.Episode episode)
        => episode.ParentIndexNumber is { } season && episode.IndexNumber is { } number
            ? season.ToString(CultureInfo.InvariantCulture) + "x" + number.ToString(CultureInfo.InvariantCulture)
            : episode.Id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>At most this many seeds are looked up in TMDB per run (the cache covers the next runs).</summary>
    private const int MaxIdLookups = 400;

    /// <summary>
    /// The seeds with their TMDB id filled in where Jellyfin didn't know it (a mirrored series, a channel title, an
    /// imported title without one): looked up by name and year, the heaviest first.
    /// </summary>
    private async Task<IReadOnlyList<ForYouSeed>> WithTmdbIdsAsync(TmdbClient tmdb, IReadOnlyList<ForYouSeed> seeds, DateTime now, CancellationToken cancellationToken)
    {
        // Every one, not only the heaviest: a title without an id can't be excluded, so a watched one would come back as a
        // recommendation. Each lookup (a miss too) is cached a week, so later runs cost almost nothing.
        var missing = seeds.Where(s => s.TmdbId is null).OrderByDescending(s => ForYou.Weight(s, now)).Take(MaxIdLookups).ToHashSet();
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        return await Task.WhenAll(seeds.Select(async seed =>
        {
            if (!missing.Contains(seed))
            {
                return seed;
            }

            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var info = await tmdb.LookupAsync(new TitleQuery(seed.Title, null, seed.Year, seed.IsSeries, seed.ImdbId), cancellationToken).ConfigureAwait(false);
                return seed with { TmdbId = info?.Id };
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return seed;
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
    }

    private async Task SyncAsync(PortalitoServices services, ShowMirror mirror, Guid channelId, Target target, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var root = target.Root;
        var host = new FollowLibrary(_library, _users, _logger, target.Spec);
        if (host.RootProblem(root) is { } problem)
        {
            _logger.LogError("Novedades: the folder {Root} can't be used ({Problem}); fix it in the plugin settings", root, problem);
            return;
        }

        // A library left on a folder that moved is the cleaner's (it deletes its files too).
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, target.Spec.MarkerFile);
        if (!File.Exists(marker))
        {
            File.WriteAllText(marker, RecentLibraries.MarkerText);
        }

        var library = await host.FindNamedAsync(root).ConfigureAwait(false);
        var usersChanged = library is null ? 0 : await host.HideAndShareAsync(library.Id, channelId).ConfigureAwait(false);
        var mixed = target.Mixed;
        var watched = library is null ? new HashSet<string>(StringComparer.Ordinal)
            : mixed ? InProgress(library, target.OnlyFor?.Id)
            : InUse(library, target.Shows);
        progress.Report(5);

        var titles = await target.Fetch(services, cancellationToken).ConfigureAwait(false);
        if (titles is null || (mixed ? titles.Movies.Count + titles.Seasons.Count : target.Shows ? titles.Seasons.Count : titles.Movies.Count) == 0)
        {
            // An empty answer is a portal glitch far more often than an empty catalog: deleting everything would empty the row.
            if (titles is not null)
            {
                _logger.LogWarning("Novedades: {Source} listed nothing for {Library} right now; leaving the library as it was", target.Source, target.Spec.Name);
            }

            return;
        }

        var writer = new FollowWriter(root, (url, ct) => ShowMirror.DownloadAsync(services, url, ct));
        Synced synced;
        if (mixed)
        {
            // Movies and series side by side in one folder: each pass only looks at (and removes) its own kind's folders.
            var movies = await SyncMoviesAsync(services, writer, target, titles.Movies, watched, new Progress<double>(p => progress.Report(p / 2)), cancellationToken).ConfigureAwait(false);
            var shows = await SyncShowsAsync(services, mirror, writer, target, titles.Seasons, watched, new Progress<double>(p => progress.Report(50 + (p / 2))), cancellationToken).ConfigureAwait(false);
            synced = new Synced(movies.Titles + shows.Titles, movies.Kept + shows.Kept, movies.Changed || shows.Changed, false);
        }
        else
        {
            synced = target.Shows
                ? await SyncShowsAsync(services, mirror, writer, target, titles.Seasons, watched, progress, cancellationToken).ConfigureAwait(false)
                : await SyncMoviesAsync(services, writer, target, titles.Movies, watched, progress, cancellationToken).ConfigureAwait(false);
        }

        var changed = synced.Changed;
        if (Plugin.Instance?.Configuration.LogoOnCards == true)
        {
            try
            {
                changed |= LogoCards.Apply(root, ExistingFolders(root));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Novedades: couldn't draw the logos on {Library}'s cards", target.Spec.Name);
            }
        }

        if (target.Ranked)
        {
            try
            {
                changed |= RankedCards.Apply(root, ExistingFolders(root), DateTime.Now, target.ShowCap);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Novedades: couldn't number the cards of {Library}", target.Spec.Name);
            }
        }

        if (target.Rotates)
        {
            try
            {
                changed |= Rotation.Apply(root, ExistingFolders(root), target.Key, DateTime.Now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Novedades: couldn't rotate {Library} today; its row keeps yesterday's order", target.Spec.Name);
            }
        }

        if (!StillWanted(target.Key))
        {
            return; // switched off while its titles were being fetched or written: the cleaner removes it
        }

        // Jellyfin skips an empty library folder and never gives it an item, so the library is created once it has titles.
        if (library is null)
        {
            if (!Directory.EnumerateDirectories(root).Any())
            {
                return;
            }

            if ((library = await host.EnsureAsync(root).ConfigureAwait(false)) is null)
            {
                _logger.LogWarning("Novedades: the library at {Root} couldn't be created", root);
                return;
            }

            usersChanged = await host.HideAndShareAsync(library.Id, channelId).ConfigureAwait(false);
            changed = true;
        }

        var kinds = mixed ? new[] { BaseItemKind.Movie, BaseItemKind.Series } : new[] { target.Shows ? BaseItemKind.Series : BaseItemKind.Movie };
        var indexed = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = kinds, AncestorIds = new[] { library.Id } }).Count;
        if (changed || indexed < synced.Titles)
        {
            await host.ScanAsync(library, new DirectoryService(_fileSystem), cancellationToken).ConfigureAwait(false);
            if (target.Shows || mixed)
            {
                await host.RepairSeriesKeysAsync(library, cancellationToken).ConfigureAwait(false);
            }
        }

        _logger.LogInformation(
            "Novedades: {Library} holds {Titles} titles from {Source}{Changed}, plus {Kept} older ones someone is watching{Partial}; {Users} users updated",
            target.Spec.Name,
            synced.Titles,
            target.Source,
            changed ? " (files updated)" : string.Empty,
            synced.Kept,
            synced.Partial ? " (the list looked cut short, so nothing was removed)" : string.Empty,
            usersChanged);
        progress.Report(100);
    }

    // ---- live TV ----

    /// <summary>
    /// An "En vivo" library: the channels of the channel's "TV en vivo" folder <paramref name="folder"/>, one .strm each
    /// (<see cref="LiveFiles"/>), one copy of each channel first with the most watched leading (<see cref="LiveChannelOrder"/>),
    /// with a wide card drawn from the channel's logo. A folder the portal doesn't list right now (or an empty answer) leaves
    /// the library as it was. An IPTV target reads the account's live category of that name instead, and its channels
    /// play from the account.
    /// </summary>
    /// <summary>
    /// <paramref name="channels"/> without the ones the live checks hid (<see cref="Live.LiveCheckTask"/>) -- unless that
    /// would empty more than half the library, which says more about the checks than about the channels: then all stay.
    /// </summary>
    /// <summary>
    /// The hidden channels a library leaves out: none for "En vivo · Eventos", whose channels are on air only during a
    /// match -- a 24/7 feed that's also there (DSports, DAZN F1) and keeps failing its checks off-season stays listed
    /// for its events, and is left out only of its own zone library.
    /// </summary>
    internal static IReadOnlySet<string> HiddenFor(bool iptv, string folder, IReadOnlySet<string> hidden)
        => iptv && folder == RecentLibraries.IptvEventsCategory ? new HashSet<string>(StringComparer.Ordinal) : hidden;

    internal IReadOnlyList<LiveChannelEntry> HideFailing(IReadOnlyList<LiveChannelEntry> channels, IReadOnlySet<string> hidden, string library)
    {
        var kept = channels.Where(c => !hidden.Contains(c.Code)).ToList();
        if (kept.Count == channels.Count)
        {
            return channels;
        }

        if ((channels.Count - kept.Count) * 2 > channels.Count)
        {
            _logger.LogWarning("Novedades: the live checks would hide {Hidden} of the {Count} channels of {Library}; all of them stay", channels.Count - kept.Count, channels.Count, library);
            return channels;
        }

        return kept;
    }

    /// <summary>
    /// The "Hoy en vivo" library (<see cref="RecentLibraries.Today"/>): its folder, marker and library, shared like the
    /// "En vivo" ones. Its files are <see cref="Events.TodayRow"/>'s, written as events come and go -- not here.
    /// </summary>
    private async Task SyncTodayAsync(Guid channelId, Target target)
    {
        var root = target.Root;
        var host = new FollowLibrary(_library, _users, _logger, target.Spec);
        if (host.RootProblem(root) is { } problem)
        {
            _logger.LogError("Novedades: the folder {Root} can't be used ({Problem}); fix it in the plugin settings", root, problem);
            return;
        }

        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, target.Spec.MarkerFile);
        if (!File.Exists(marker))
        {
            File.WriteAllText(marker, RecentLibraries.MarkerText);
        }

        if (!StillWanted(target.Key))
        {
            return;
        }

        var library = await host.FindNamedAsync(root).ConfigureAwait(false);
        if (library is null)
        {
            if ((library = await host.EnsureAsync(root).ConfigureAwait(false)) is null)
            {
                _logger.LogWarning("Novedades: the library at {Root} couldn't be created", root);
                return;
            }

            // Files the events' clock wrote before the library existed are picked up now.
            await host.ScanAsync(library, new DirectoryService(_fileSystem), CancellationToken.None).ConfigureAwait(false);
        }

        var users = await host.HideAndShareAsync(library.Id, channelId).ConfigureAwait(false);
        _logger.LogInformation("Novedades: {Library} is ready for today's events; {Users} users updated", target.Spec.Name, users);
    }

    private async Task SyncLiveAsync(PortalitoServices services, Guid channelId, Target target, string folder, CancellationToken cancellationToken)
    {
        var root = target.Root;
        var host = new FollowLibrary(_library, _users, _logger, target.Spec);
        if (host.RootProblem(root) is { } problem)
        {
            _logger.LogError("Novedades: the folder {Root} can't be used ({Problem}); fix it in the plugin settings", root, problem);
            return;
        }

        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, target.Spec.MarkerFile);
        if (!File.Exists(marker))
        {
            File.WriteAllText(marker, RecentLibraries.MarkerText);
        }

        var library = await host.FindNamedAsync(root).ConfigureAwait(false);
        var usersChanged = library is null ? 0 : await host.HideAndShareAsync(library.Id, channelId).ConfigureAwait(false);
        Func<string, string> playUrl = services.Signer.LivePlayUrl;
        IReadOnlyDictionary<string, Xtream.XtreamLiveItem>? iptv = null;
        IReadOnlyList<LiveChannelEntry>? channels;
        if (target.Iptv)
        {
            (channels, iptv) = await IptvLiveChannelsAsync(services, folder, cancellationToken).ConfigureAwait(false);
            playUrl = code => services.Signer.XtreamLivePlayUrl(IptvLive.StreamId(code));
        }
        else
        {
            channels = await LiveChannelsAsync(services, folder, cancellationToken).ConfigureAwait(false);
        }

        if (channels is not { Count: > 0 })
        {
            return;
        }

        // What a channel's page says it belongs to: the row's name (an IPTV category's own name is the panel's, decorated).
        var shown = target.Iptv && target.Spec.Name.StartsWith(RecentLibraries.LiveName(string.Empty), StringComparison.Ordinal)
            ? target.Spec.Name[RecentLibraries.LiveName(string.Empty).Length..]
            : folder;
        var today = DateTime.Now;
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var places = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var changed = false;
        var listed = HideFailing(channels.Where(c => VodItemId.IsSafePart(c.Code)).ToList(), HiddenFor(target.Iptv, folder, Live.LiveCheckStore.HiddenIn(_paths.DataPath)), target.Spec.Name);
        IReadOnlyList<LiveChannelEntry> arranged;
        if (iptv is null)
        {
            arranged = LiveChannelOrder.Arrange(listed);
        }
        else
        {
            // Ordered by the names without their country and feed number, which would make every copy its own channel;
            // a number in the name is another channel here ("ESPN 2"), not one more feed of the same.
            var byCode = listed.ToDictionary(c => c.Code, StringComparer.Ordinal);
            arranged = LiveChannelOrder.Arrange(listed.Select(c => c with { Name = IptvLive.OrderName(c.Name) }).ToList(), numberedFeedsAreCopies: false).Select(c => byCode[c.Code]).ToList();
        }

        // The important channels' main feeds (LiveThumbChannels) lead the row, in the setting's order. Without the checks'
        // failures (the hidden feeds are out already): one failed check doesn't reshuffle the row.
        arranged = Live.LiveThumbs.ImportantFirst(arranged, Path.GetFileName(root), Plugin.Instance?.Configuration.LiveThumbChannels, new Dictionary<string, Live.LiveCheckEntry>());

        // IPTV logos are looked for ahead, several at once and within a total time: panels list icons on hosts that never answer.
        // A channel whose logo couldn't be looked up (an outage, the time ran out) has a card with its name and a marker
        // next to it, so a later run looks again; one looked up and without a logo is settled.
        bool WantsLogo(LiveChannelEntry c) => !File.Exists(Path.Combine(root, LiveFiles.Stem(c) + ".jpg")) || File.Exists(Path.Combine(root, LiveFiles.Stem(c) + LiveFiles.RetryLogoExtension));
        var iptvLogos = iptv is null
            ? null
            : await IptvLogosAsync(services, arranged.Where(WantsLogo).Select(c => iptv[c.Code]).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var channel in arranged)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stem = LiveFiles.Stem(channel);
            if (!wanted.Add(stem))
            {
                continue;
            }

            changed |= WriteIfChanged(Path.Combine(root, stem + ".strm"), LiveFiles.Strm(channel, playUrl));
            var added = RecentPlanner.RankAdded(today, wanted.Count - 1);
            places[Path.Combine(root, stem + ".strm")] = added;
            changed |= WriteIfChanged(Path.Combine(root, stem + ".nfo"), LiveFiles.Nfo(channel, shown, added));
            var card = Path.Combine(root, stem + ".jpg");
            var retry = Path.Combine(root, stem + LiveFiles.RetryLogoExtension);
            var found = iptvLogos?.Logos.GetValueOrDefault(channel.Code);
            if (File.Exists(retry) && iptvLogos is not null && !iptvLogos.Unresolved.Contains(channel.Code))
            {
                File.Delete(retry); // looked up this time: its card is redrawn below if a logo came
            }
            else if (!File.Exists(retry) && iptvLogos is not null && iptvLogos.Unresolved.Contains(channel.Code))
            {
                File.WriteAllText(retry, string.Empty);
            }

            if (!File.Exists(card) || found is not null)
            {
                var logo = iptvLogos is not null
                    ? found
                    : channel.PosterUrl is { } url ? await TryDownloadAsync(services, url, cancellationToken).ConfigureAwait(false) : null;
                var square = Collage.CollageRenderer.RenderCard(logo, channel.Name, Collage.CollageRenderer.SquareSize, Collage.CollageRenderer.SquareSize);
                var wide = Collage.CollageRenderer.RenderCard(logo, channel.Name);

                // A channel showing a live picture (Live.LiveThumbs) has its logo cards kept aside: they're the ones redrawn.
                var (keptSquare, keptWide) = Live.LiveThumbs.Kept(_paths.DataPath, channel.Code);
                var live = File.Exists(keptSquare);
                await File.WriteAllBytesAsync(live ? keptWide : Path.Combine(root, stem + LiveFiles.ThumbSuffix + ".jpg"), wide, cancellationToken).ConfigureAwait(false);
                await File.WriteAllBytesAsync(live ? keptSquare : card, square, cancellationToken).ConfigureAwait(false);
                changed |= !live;
            }
        }

        foreach (var stale in LiveFiles.Stale(Directory.EnumerateFiles(root).Select(Path.GetFileName).OfType<string>().ToList(), wanted))
        {
            File.Delete(Path.Combine(root, stale));
            changed = true;
        }

        if (!StillWanted(target.Key))
        {
            return; // switched off meanwhile: the cleaner removes it
        }

        if (library is null)
        {
            if ((library = await host.EnsureAsync(root).ConfigureAwait(false)) is null)
            {
                _logger.LogWarning("Novedades: the library at {Root} couldn't be created", root);
                return;
            }

            usersChanged = await host.HideAndShareAsync(library.Id, channelId).ConfigureAwait(false);
            changed = true;
        }

        var indexed = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Video }, AncestorIds = new[] { library.Id } }).Count;
        if (changed || indexed < wanted.Count)
        {
            await host.ScanAsync(library, new DirectoryService(_fileSystem), cancellationToken).ConfigureAwait(false);
        }

        // A row's order is its channels' "date added" (the NFO's): a scan doesn't always read a changed one again (measured
        // on production 2026-12-17: "WIN Sports HD" kept its old place ahead of Win Sports+), so it's set here.
        var moved = 0;
        foreach (var (strm, added) in places)
        {
            var date = DateTime.SpecifyKind(added, DateTimeKind.Utc);
            if (_library.FindByPath(strm, false) is { } item && item.DateCreated != date)
            {
                item.DateCreated = date;

                // An import, not an edit: an edit would have Jellyfin write its own NFO over ours.
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
                moved++;
            }
        }

        if (moved > 0)
        {
            _logger.LogInformation("Novedades: {Library}: {Count} channels put in their place in the row", target.Spec.Name, moved);
        }

        if (LiveFiles.RemoveCardPhotos(_library, library) is > 0 and var photos)
        {
            _logger.LogInformation("Novedades: {Library}: {Count} channel card images listed as photos taken out", target.Spec.Name, photos);
        }

        _logger.LogInformation(
            "Novedades: {Library} holds {Channels} live channels from {Folder}{Changed}; {Users} users updated",
            target.Spec.Name,
            wanted.Count,
            folder == RecentLibraries.IptvEventsCategory ? "the event channels of every category" : folder,
            changed ? " (files updated)" : string.Empty,
            usersChanged);
    }

    /// <summary>
    /// The channels of the "TV en vivo" folder called <paramref name="folder"/> (any case or accents), as the channel
    /// lists them; null when the portal doesn't list that folder or can't answer right now.
    /// </summary>
    private async Task<IReadOnlyList<LiveChannelEntry>?> LiveChannelsAsync(PortalitoServices services, string folder, CancellationToken cancellationToken)
    {
        try
        {
            var columnId = LiveFolders.Find(await LiveFolders.ListAsync(services, cancellationToken).ConfigureAwait(false), folder, services.Portal.AllChannelsColumnId);
            if (columnId is null)
            {
                _logger.LogWarning("Novedades: the channel has no \"TV en vivo\" folder called \"{Folder}\"; its library is left as it was", folder);
                return null;
            }

            var payload = (await services.Portal.LiveDataAsync(columnId.Value, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
            return LiveChannelList.Parse(payload);
        }
        catch (PortalException ex)
        {
            _logger.LogWarning("Novedades: couldn't list the live folder {Folder} ({Reason}); trying again on the next run", folder, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The channels of the IPTV account's live category called <paramref name="category"/> (any case, accents or
    /// decoration), under their cleaned names, with each one's listing by channel code (for its logo); nulls when there's
    /// no IPTV source, the account doesn't list that category or can't answer right now.
    /// </summary>
    private async Task<(IReadOnlyList<LiveChannelEntry>? Channels, IReadOnlyDictionary<string, Xtream.XtreamLiveItem>? Sources)> IptvLiveChannelsAsync(PortalitoServices services, string category, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            _logger.LogWarning("Novedades: the IPTV live category \"{Category}\" needs the IPTV source; its library is left as it was", category);
            return (null, null);
        }

        try
        {
            var categories = await xtream.LiveCategoriesAsync(cancellationToken).ConfigureAwait(false);
            var sources = new Dictionary<string, Xtream.XtreamLiveItem>(StringComparer.Ordinal);
            var channels = new List<LiveChannelEntry>();
            if (category == RecentLibraries.IptvEventsCategory)
            {
                // The event channels of every category but the adult ones, in the panel's order.
                var parts = RecentLibraries.ParseIptvEventChannels(Plugin.Instance?.Configuration.IptvEventChannels);
                foreach (var each in categories.Where(c => !RecentLibraries.IsAdultCategory(c.Name)))
                {
                    foreach (var item in await xtream.LiveChannelsAsync(each.Id, cancellationToken).ConfigureAwait(false))
                    {
                        var entry = IptvLive.Entry(item);
                        // The panel's own name too: cleaning moves the quality and country out of the name.
                        if (channels.Count < MaxIptvEventChannels
                            && (RecentLibraries.IsEventChannel(item.Name, parts) || RecentLibraries.IsEventChannel(entry.Name, parts))
                            && sources.TryAdd(entry.Code, item))
                        {
                            channels.Add(entry);
                        }
                    }
                }

                if (channels.Count == 0)
                {
                    _logger.LogWarning("Novedades: no IPTV channel's name holds any of the event channel names ({Parts}); \"En vivo · Eventos\" is left as it was", string.Join("; ", parts));
                }

                return (channels, sources);
            }

            if (IptvLive.Find(categories, category) is not { } found)
            {
                _logger.LogWarning("Novedades: the IPTV account has no live category called \"{Category}\"; its library is left as it was", category);
                return (null, null);
            }

            foreach (var item in await xtream.LiveChannelsAsync(found.Id, cancellationToken).ConfigureAwait(false))
            {
                var entry = IptvLive.Entry(item);
                if (sources.TryAdd(entry.Code, item))
                {
                    channels.Add(entry);
                }
            }

            return (channels, sources);
        }
        catch (Exception ex) when (ex is Xtream.XtreamException or HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("Novedades: couldn't list the IPTV live category {Category} ({Reason}); trying again on the next run", category, ex.Message);
            return (null, null);
        }
    }

    // The most channels "En vivo · Eventos" holds: a too-broad name part (one letter) doesn't turn it into the whole account.
    private const int MaxIptvEventChannels = 150;

    // How long one IPTV channel's logo may take, lookup and download each.
    private static readonly TimeSpan IptvLogoBudget = TimeSpan.FromSeconds(8);

    // How long a library's logos may take in all; a channel not reached gets a card with its name.
    private static readonly TimeSpan IptvLogosBudget = TimeSpan.FromSeconds(90);

    private const int IptvLogosAtOnce = 8;

    /// <summary>The logos found for some IPTV channels, by channel code, and the channels whose lookup couldn't be done this time.</summary>
    private sealed record IptvLogos(IReadOnlyDictionary<string, byte[]> Logos, IReadOnlySet<string> Unresolved);

    /// <summary>
    /// The logos of <paramref name="channels"/> by channel code (none for a channel without one), <see cref="IptvLogosAtOnce"/>
    /// at a time and within <see cref="IptvLogosBudget"/>; a host that failed once isn't asked again in this pass.
    /// </summary>
    private async Task<IptvLogos> IptvLogosAsync(PortalitoServices services, IReadOnlyList<Xtream.XtreamLiveItem> channels, CancellationToken cancellationToken)
    {
        var logos = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var settled = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        if (channels.Count > 0)
        {
            var deadHosts = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(IptvLogosBudget);
            try
            {
                await Parallel.ForEachAsync(channels, new ParallelOptions { MaxDegreeOfParallelism = IptvLogosAtOnce, CancellationToken = budget.Token }, async (channel, token) =>
                {
                    var code = IptvLive.Entry(channel).Code;
                    var (logo, lookedUp) = await IptvLogoAsync(services, channel, deadHosts, token).ConfigureAwait(false);
                    if (logo is not null)
                    {
                        logos[code] = logo;
                    }

                    if (lookedUp)
                    {
                        settled[code] = 0;
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Novedades: the logos of {Count} IPTV channels took over {Seconds:0} s; the ones not reached get a card with their name until a later run", channels.Count, IptvLogosBudget.TotalSeconds);
            }
        }

        return new IptvLogos(logos, channels.Select(c => IptvLive.Entry(c).Code).Where(code => !settled.ContainsKey(code)).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// An IPTV channel's logo: the community set's (found once and kept in the durable map the "TV IPTV" tab shares),
    /// else the panel's own icon; null when neither can be downloaded (the card then shows the channel's name).
    /// <c>LookedUp</c> is false when the community set couldn't be asked (an outage, out of time) or a logo it or the
    /// panel names couldn't be downloaded: worth another try.
    /// </summary>
    private async Task<(byte[]? Logo, bool LookedUp)> IptvLogoAsync(PortalitoServices services, Xtream.XtreamLiveItem channel, System.Collections.Concurrent.ConcurrentDictionary<string, byte> deadHosts, CancellationToken cancellationToken)
    {
        string? community = null;
        var lookedUp = true;
        if (_channelLogos is not null && _channelLogos.TryGet(channel.Name, out var known))
        {
            community = known.Url;
        }
        else if (_logoResolver is not null)
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lookup.CancelAfter(IptvLogoBudget);
            try
            {
                // Only a find is kept: the tab has one more place to look before it records "none" (a looped show's poster).
                if ((community = await _logoResolver.FindLogoAsync(channel.Name, lookup.Token).ConfigureAwait(false)) is not null)
                {
                    _channelLogos?.Record(channel.Name, community, DateTime.UtcNow);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                lookedUp = false; // an outage, a broken answer or the budget: a later run looks again
            }
        }

        var hasAddress = false;
        foreach (var url in new[] { community, channel.Icon })
        {
            if (url is not { Length: > 0 } || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                continue;
            }

            hasAddress = true;
            if (deadHosts.ContainsKey(uri.Authority))
            {
                continue;
            }

            using var download = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            download.CancelAfter(IptvLogoBudget);
            try
            {
                if (await TryDownloadAsync(services, url, download.Token).ConfigureAwait(false) is { Length: > 0 } image)
                {
                    return (image, lookedUp);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                deadHosts[uri.Authority] = 0; // never answered: its other icons aren't waited for
            }
        }

        // A logo that exists but couldn't be fetched this time is worth another try too.
        return (null, lookedUp && !hasAddress);
    }

    private static async Task<byte[]?> TryDownloadAsync(PortalitoServices services, string url, CancellationToken cancellationToken)
    {
        try
        {
            return await ShowMirror.DownloadAsync(services, url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ArgumentException or UriFormatException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return false;
        }

        File.WriteAllText(path, content);
        return true;
    }

    /// <summary>
    /// What one library's sync did: how many current titles it holds, how many watched ones it kept, whether files
    /// changed, and whether removals were skipped because the fresh list looked cut short (<see cref="RecentPlanner.LooksPartial"/>).
    /// </summary>
    private readonly record struct Synced(int Titles, int Kept, bool Changed, bool Partial);

    // ---- movies ----

    private async Task<Synced> SyncMoviesAsync(
        PortalitoServices services,
        FollowWriter writer,
        Target target,
        IReadOnlyList<RecentMovie> movies,
        HashSet<string> watched,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        var root = target.Root;
        var newest = await WithTmdbAsync(services, movies, cancellationToken).ConfigureAwait(false);
        if (target.Mixed)
        {
            newest = await HdMoviesAsync(services, newest, target.OwnerTag, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(35);

        var existing = ExistingFolders(root, !target.Mixed ? null : folder => File.Exists(Path.Combine(root, folder, RecentFiles.MovieStem + ".strm")));

        // A movie someone is watching stays as the copy they're watching, not a second copy beside it.
        var watchedTmdb = existing.Where(e => watched.Contains(e.Key))
            .Select(e => (Id: e.Key, Folder: e.Value, Tmdb: RecentFiles.TmdbOfMovieFolder(Path.Combine(root, e.Value))))
            .Where(e => e.Tmdb is not null)
            .ToDictionary(e => e.Id, e => (e.Tmdb!.Value, e.Folder), StringComparer.Ordinal);
        newest = RecentFiles.PreferWatchedCopies(newest, watchedTmdb);
        var changed = false;
        for (var i = 0; i < newest.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var movie = newest[i];
            try
            {
                if (target.Mixed)
                {
                    changed |= ResetArt(Path.Combine(root, RecentFiles.MovieFolder(movie)));
                }

                changed |= await writer.WriteFolderAsync(
                    RecentFiles.MovieFolder(movie),
                    RecentFiles.TextFiles(movie, services.Signer.PlayUrl),
                    RecentFiles.Images(movie),
                    existing.GetValueOrDefault(movie.ContentId),
                    cancellationToken).ConfigureAwait(false);
                if (target.Mixed)
                {
                    MarkArt(Path.Combine(root, RecentFiles.MovieFolder(movie)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Novedades: couldn't write {Movie}; trying again on the next run", movie.Title);
            }

            progress.Report(35 + (50.0 * (i + 1) / newest.Count));
        }

        var wanted = newest.Select(m => m.ContentId).ToHashSet(StringComparer.Ordinal);
        var partial = target.GuardPartial && RecentPlanner.LooksPartial(wanted.Count, existing.Count);
        var kept = 0;
        foreach (var (id, folder) in existing)
        {
            if (wanted.Contains(id))
            {
                continue;
            }

            if (!watched.Contains(id) && !partial)
            {
                changed |= writer.Delete(folder);
                continue;
            }

            // Kept for whoever is watching it (or because the list looked cut short). Its .strm is still re-signed, in
            // case the signing secret was rotated.
            var strm = Path.Combine(root, folder, RecentFiles.MovieStem + ".strm");
            var url = services.Signer.PlayUrl(id, string.Empty) + "\n";
            if (File.Exists(strm) && File.ReadAllText(strm) != url)
            {
                File.WriteAllText(strm, url);
                changed = true;
            }

            // In "Para ti" it no longer is a pick: after the ranked ones, not where it once ranked.
            if (target.ByPlace)
            {
                changed |= RecentFiles.RedateMovie(Path.Combine(root, folder), RecentPlanner.RankAdded(DateTime.Now, target.ShowCap + kept + 1));
            }

            kept += watched.Contains(id) ? 1 : 0;
        }

        return new Synced(newest.Count, kept, changed, partial);
    }

    private long? Runtime(string contentId) => _runtimes.TryGet(contentId, out var known) ? known.Ticks : null;

    /// <summary>How many TMDB lookups run at once (each is cached, so later runs cost almost nothing).</summary>
    private const int TmdbConcurrency = 4;

    /// <summary>
    /// TMDB fills a blank synopsis, poster or rating and gives each movie its TMDB id (a stable key for its watch data),
    /// a second poster to fall back on, and landscape art (backdrop, thumb, logo), which home rows and the details page
    /// show. A failed lookup leaves that movie as the portal described it.
    /// </summary>
    private async Task<IReadOnlyList<RecentMovie>> WithTmdbAsync(PortalitoServices services, IReadOnlyList<RecentMovie> movies, CancellationToken cancellationToken)
    {
        // The TitleNames setting wins over TMDB's name.
        var overrides = LatinNames.CurrentOverrides();
        IReadOnlyList<RecentMovie> Named(IEnumerable<RecentMovie> list)
            => list.Select(m => LatinNames.Override(overrides, m.Title) is { } name ? m with { ShownTitle = name } : m).ToList();

        if (services.Tmdb is not { } tmdb)
        {
            return Named(movies);
        }

        using var slots = new SemaphoreSlim(TmdbConcurrency);
        var enriched = await Task.WhenAll(movies.Select(async movie =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await tmdb.LookupAsync(new TitleQuery(movie.Title, movie.OriginalTitle, movie.Year, IsSeries: false, movie.ImdbId), cancellationToken).ConfigureAwait(false) is not { } info)
                {
                    return movie;
                }

                var art = info.Id is { } id ? await tmdb.MovieArtworkAsync(id, cancellationToken).ConfigureAwait(false) : null;
                var portuguese = TmdbClient.NeedsPortuguese(movie.Title, info)
                    ? await tmdb.TryPortugueseTitleAsync(info.Id!.Value, false, cancellationToken).ConfigureAwait(false)
                    : null;
                var shown = TmdbClient.LatinTitle(movie.Title, info, portuguese);
                return movie with
                {
                    ShownTitle = shown == movie.Title ? null : shown,
                    Plot = movie.Plot ?? info.Overview,
                    PosterUrl = movie.PosterUrl ?? info.PosterUrl,
                    PosterFallbackUrl = info.PosterUrl,
                    // TMDB's rating wins over the portal's score, as in Destacado: one scale, and the one a ranked library uses.
                    Rating = (float?)info.Rating ?? movie.Rating,
                    Votes = info.Votes,
                    TmdbId = info.Id,
                    BackdropUrl = art?.BackdropUrl ?? movie.BackdropUrl,
                    ThumbUrl = art?.ThumbUrl,
                    LogoUrl = art?.LogoUrl,
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogDebug("Novedades: no TMDB data for {Movie} ({Reason})", movie.Title, ex.Message);
                return movie;
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
        return Named(enriched);
    }

    // ---- high-resolution art ("Para ti") ----

    /// <summary>
    /// Marks a "Para ti" title folder whose images are the high-resolution ones. A folder without it (written before)
    /// has its images removed once, so they're fetched again in high resolution; images are otherwise never re-fetched.
    /// </summary>
    private const string ArtMark = ".portalito-art-hd2";

    private static readonly string[] ArtNames = { "poster", "backdrop", "landscape", "logo" };

    /// <summary>Clears an older title folder's images once (<see cref="ArtMark"/>); whether anything was removed.</summary>
    private static bool ResetArt(string dir)
    {
        if (!Directory.Exists(dir) || File.Exists(Path.Combine(dir, ArtMark)))
        {
            return false;
        }

        var removed = false;
        foreach (var file in ArtNames.SelectMany(name => Directory.EnumerateFiles(dir, name + ".*")).ToList())
        {
            File.Delete(file);
            removed = true;
        }

        foreach (var old in Directory.EnumerateFiles(dir, ".portalito-art-*"))
        {
            File.Delete(old);
        }

        File.WriteAllText(Path.Combine(dir, ArtMark), string.Empty);
        return removed;
    }

    /// <summary>Writes the mark in a new title folder, so it isn't cleared later.</summary>
    private static void MarkArt(string dir)
    {
        if (Directory.Exists(dir) && !File.Exists(Path.Combine(dir, ArtMark)))
        {
            File.WriteAllText(Path.Combine(dir, ArtMark), string.Empty);
        }
    }

    /// <summary>
    /// Movies' art in high resolution: fanart.tv's (with the key) first, else TMDB's at its larger sizes, else what they
    /// had; the portal's poster stays as the last fallback.
    /// </summary>
    private async Task<IReadOnlyList<RecentMovie>> HdMoviesAsync(PortalitoServices services, IReadOnlyList<RecentMovie> movies, string? owner, CancellationToken cancellationToken)
    {
        var fanart = FanartClient.For(Plugin.Instance?.Configuration.FanartApiKey);
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        return await Task.WhenAll(movies.Select(async movie =>
        {
            var art = FanartArt.None;
            if (fanart is not null && movie.TmdbId is { } id)
            {
                await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    art = await fanart.MovieAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsArtFailure(ex, cancellationToken))
                {
                    _logger.LogDebug("Novedades: no fanart.tv art for {Movie} ({Reason})", movie.Title, ex.Message);
                }
                finally
                {
                    slots.Release();
                }
            }

            return movie with
            {
                OwnerTag = owner,
                PosterUrl = art.PosterUrl ?? TmdbClient.Hd(movie.PosterFallbackUrl) ?? movie.PosterUrl,
                PosterFallbackUrl = movie.PosterUrl,
                BackdropUrl = art.BackgroundUrl ?? TmdbClient.Hd(movie.BackdropUrl),
                ThumbUrl = await WideEnoughAsync(services, art.ThumbUrl, cancellationToken).ConfigureAwait(false) ?? TmdbClient.Hd(movie.ThumbUrl),
                LogoUrl = art.LogoUrl ?? movie.LogoUrl,
            };
        })).ConfigureAwait(false);
    }

    /// <summary>A show's art in high resolution, as for movies (fanart.tv knows series by TVDB id, which TMDB gives).</summary>
    private async Task<MirrorShow> HdShowAsync(PortalitoServices services, string root, MirrorShow show, string? owner, CancellationToken cancellationToken)
    {
        var art = FanartArt.None;
        if (FanartClient.For(Plugin.Instance?.Configuration.FanartApiKey) is { } fanart && show.TmdbId is { } tmdbId && services.Tmdb is { } tmdb)
        {
            try
            {
                if (await tmdb.TvdbIdAsync(tmdbId, cancellationToken).ConfigureAwait(false) is { } tvdb)
                {
                    art = await fanart.SeriesAsync(tvdb, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsArtFailure(ex, cancellationToken))
            {
                _logger.LogDebug("Novedades: no fanart.tv art for {Show} ({Reason})", show.Name, ex.Message);
            }
        }

        // An older folder's images go once, so the writer fetches these; a new folder is marked once written.
        ResetArt(Path.Combine(root, FollowFiles.ShowFolder(show.Name, show.ShowId)));
        return show with
        {
            OwnerTag = owner,
            PosterUrl = art.PosterUrl ?? TmdbClient.Hd(show.TmdbPosterUrl) ?? show.PosterUrl,
            BackdropUrl = art.BackgroundUrl ?? TmdbClient.Hd(show.BackdropUrl),
            ThumbUrl = await WideEnoughAsync(services, art.ThumbUrl, cancellationToken).ConfigureAwait(false) ?? TmdbClient.Hd(show.ThumbUrl),
            LogoUrl = art.LogoUrl ?? show.LogoUrl,
        };
    }

    // Whether each fanart.tv card probed was wide enough: an image at a URL doesn't change, so it's probed once.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Widths = new(StringComparer.Ordinal);

    /// <summary>A landscape card narrower than this loses to TMDB's (fanart.tv still serves some old 500 px ones).</summary>
    private const int MinThumbWidth = 960;

    /// <summary>
    /// <paramref name="url"/> when its image is at least <see cref="MinThumbWidth"/> wide (read from the first bytes of its
    /// header, without downloading it all) or its width can't be told; null when it's narrower or can't be fetched.
    /// </summary>
    private static async Task<string?> WideEnoughAsync(PortalitoServices services, string? url, CancellationToken cancellationToken)
    {
        if (url is null)
        {
            return null;
        }

        if (Widths.TryGetValue(url, out var known))
        {
            return known ? url : null;
        }

        try
        {
            using var response = await services.Proxy.OpenImageAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var head = new byte[64 * 1024];
            var read = 0;
            int n;
            while (read < head.Length && (n = await stream.ReadAsync(head.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }

            var wide = ImageProbe.Width(head.AsSpan(0, read)) is not { } width || width >= MinThumbWidth;
            Widths[url] = wide;
            return wide ? url : null;
        }
        catch (Exception ex) when (IsArtFailure(ex, cancellationToken) || ex is IOException or ArgumentException or UriFormatException)
        {
            return null;
        }
    }

    private static bool IsArtFailure(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    // ---- series and anime ----

    private async Task<Synced> SyncShowsAsync(
        PortalitoServices services,
        ShowMirror mirror,
        FollowWriter writer,
        Target target,
        IReadOnlyList<(string SeasonId, DateTime? Released)> seasons,
        HashSet<string> watched,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        var root = target.Root;
        var store = new FollowStore(Path.Combine(_paths.DataPath, "portalito", target.StoreName));

        // Season -> show (one portal call for a season not seen before), in the list's order, until the library is full.
        var current = new List<(string ShowId, DateTime? Released)>();
        var signals = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (seasonId, released) in seasons)
        {
            if (current.Count >= target.ShowCap)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (await ShowOfSeasonAsync(services, store, seasonId, cancellationToken).ConfigureAwait(false) is { } showId && taken.Add(showId))
            {
                current.Add((showId, released));
                if (_signals.TryGetValue(seasonId, out var signal))
                {
                    signals[showId] = signal;
                }
            }
        }

        progress.Report(15);
        var forYou = target.Mixed;
        var stamp = (forYou ? "p2:" : "n1:") + ShowMirror.FilesStamp(services);
        var existing = ExistingFolders(root, !target.Mixed ? null : folder => File.Exists(Path.Combine(root, folder, "tvshow.nfo")));
        var partial = target.GuardPartial && RecentPlanner.LooksPartial(current.Count, existing.Count);
        var changed = false;

        // Shows that dropped out of the list are kept while someone watches them -- or all of them, when the list looks cut
        // short -- and still refreshed (new episodes, re-signed files), dated as they were last written.
        // In "Para ti" a kept show is no longer a pick: dated after the ranked ones.
        var keptShows = existing.Keys.Where(id => !taken.Contains(id) && (partial || watched.Contains(id)))
            .Select((id, n) => (ShowId: id, Released: target.ByPlace ? RecentPlanner.RankAdded(DateTime.Now, target.ShowCap + n + 1) : WrittenAdded(Path.Combine(root, existing[id]))))
            .ToList();
        var all = current.Concat(keptShows).ToList();
        var today = DateTime.Now;

        // Only the shows with something to fetch -- new, or changed in the listing, or past their refresh -- and those a
        // few at a time; then each is written in order.
        var due = all.Where(s => mirror.IsDue(store, root, s.ShowId, stamp, signals.GetValueOrDefault(s.ShowId))).Select(s => s.ShowId).ToList();
        await mirror.PrefetchAsync(services, due, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Novedades: {Library}: {Due} of {Total} shows fetched from the portal ({UpToDate} up to date)", target.Spec.Name, due.Count, all.Count, all.Count - due.Count);
        for (var i = 0; i < all.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (showId, released) = all[i];

            // A category row names a show by one of its seasons -- the one closest to its first air date -- so it's dated by
            // its newest episode instead; a Novedades listing already names the newest season.
            Func<MirrorShow, MirrorShow> date = target.DatedByEpisodes
                ? show => show with { Added = RecentPlanner.LatestAired(show, today) ?? released ?? today.Date }
                : show => show with { Added = released ?? today.Date };
            // The mark goes on only once the show was rebuilt with the high-resolution art (the callback ran): a show
            // whose files were still fresh this run keeps no mark, so its next rebuild fetches that art.
            var artApplied = false;
            changed |= await mirror.MirrorAsync(services, writer, store, root, showId, stamp, date, cancellationToken, forYou ? async (show, ct) =>
            {
                var hd = await HdShowAsync(services, root, show, target.OwnerTag, ct).ConfigureAwait(false);
                artApplied = true;
                return hd;
            } : null, signals.GetValueOrDefault(showId)).ConfigureAwait(false);
            if (artApplied && store.Get(showId) is { } mirrored)
            {
                MarkArt(Path.Combine(root, mirrored.Folder));
            }

            // A ranked show's place moves between runs while its files stay fresh (they're rebuilt every 12 h, not on
            // every run): its date is set on disk, no portal call needed.
            if (!target.DatedByEpisodes && released is { } place && store.Get(showId) is { } written)
            {
                changed |= RecentFiles.Redate(Path.Combine(root, written.Folder), place);
            }
            progress.Report(15 + (70.0 * (i + 1) / all.Count));
        }

        var keep = all.Select(s => s.ShowId).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, folder) in existing.Where(e => !keep.Contains(e.Key)))
        {
            changed |= writer.Delete(folder);
        }

        foreach (var gone in store.All.Where(s => !keep.Contains(s.ShowId)).ToList())
        {
            store.Remove(gone.ShowId);
        }

        return new Synced(current.Count, keptShows.Count(k => watched.Contains(k.ShowId)), changed, partial);
    }

    /// <summary>The canonical show id of a season (its lowest-numbered season's contentId); null when the portal can't say right now.</summary>
    private async Task<string?> ShowOfSeasonAsync(PortalitoServices services, FollowStore store, string seasonId, CancellationToken cancellationToken)
    {
        if (store.ShowForSeason(seasonId) is { } known)
        {
            return known.ShowId;
        }

        try
        {
            return (await ShowMirror.SeasonsAsync(services, seasonId, cancellationToken).ConfigureAwait(false))[0].ContentId;
        }
        catch (PortalException ex)
        {
            _logger.LogWarning("Novedades: couldn't tell which show season {Season} belongs to ({Reason})", seasonId, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The release day a show's files were dated with (its tvshow.nfo <c>dateadded</c>), if it has any -- its own date
    /// when the rotation has it at the front for the day (<see cref="Rotation.NaturalMark"/>), not the day it was put there.
    /// </summary>
    private static DateTime? WrittenAdded(string showDir)
    {
        if (Rotation.Natural(showDir) is { } natural)
        {
            return natural;
        }

        try
        {
            var nfo = Path.Combine(showDir, "tvshow.nfo");
            return File.Exists(nfo)
                   && XDocument.Load(nfo).Root?.Element("dateadded")?.Value is { Length: >= 10 } text
                   && DateTime.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day
                : null;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- shared ----

    /// <summary>How many pages (of <see cref="CatalogBrowser.ListingSize"/>) of one year a listing reads at most.</summary>
    private const int MaxPagesPerYear = 5;

    /// <summary>
    /// The catalog's titles released since <paramref name="since"/>: this year's listing page by page (newest first) until
    /// a page reaches back past it, then last year's the same way when the window starts there. A page that fails is the
    /// end of that year (what was read is kept).
    /// </summary>
    private async Task<IReadOnlyList<JsonObject>> ListingAsync(PortalitoServices services, string catalogCode, DateTime since, CancellationToken cancellationToken)
    {
        var listing = new List<JsonObject>();
        for (var year = DateTime.Now.Year; year >= since.Year; year--)
        {
            for (var page = 1; page <= MaxPagesPerYear; page++)
            {
                IReadOnlyList<JsonObject> items;
                try
                {
                    items = await services.Catalogs.ListPageAsync(services.Portal, catalogCode, year, page, cancellationToken).ConfigureAwait(false);
                    RememberSignals(items);
                }
                catch (PortalException ex)
                {
                    _logger.LogWarning("Novedades: couldn't list page {Page} of {Year} of the catalog ({Reason})", page, year, ex.Message);
                    break;
                }

                listing.AddRange(items);
                var oldest = items.Select(RecentPlanner.Released).Where(d => d is not null).Min();
                if (items.Count < CatalogBrowser.ListingSize || oldest < since)
                {
                    break;
                }
            }
        }

        return listing;
    }

    /// <summary>The library's title folders by the contentId in their name tag (in a mixed library, those <paramref name="only"/> keeps).</summary>
    private static Dictionary<string, string> ExistingFolders(string root, Func<string, bool>? only = null)
        => Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(folder => only is null || only(folder))
            .Select(folder => (Folder: folder, Id: FollowFiles.ShowIdOfFolder(folder)))
            .Where(f => f.Id is not null)
            .GroupBy(f => f.Id!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Folder, StringComparer.Ordinal);

    /// <summary>
    /// The ids (from their folder tag) of the library's titles someone has in progress, marked favorite, or played within
    /// <see cref="FollowPlanner.ActivityWindow"/> -- kept even after they drop out of the newest. For a series library,
    /// its episodes and its series count.
    /// </summary>
    private HashSet<string> InUse(Folder library, bool shows)
    {
        var cutoff = DateTime.UtcNow - FollowPlanner.ActivityWindow;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var user in FollowLibrary.AllUsers(_users))
        {
            var items = new List<BaseItem>();
            foreach (var query in Queries(user, library.Id, shows))
            {
                items.AddRange(_library.GetItemList(query));
            }

            foreach (var item in items.DistinctBy(i => i.Id))
            {
                var data = _userData.GetUserData(user, item);
                if (data is not null && (data.IsFavorite || data.PlaybackPositionTicks > 0 || data.LastPlayedDate >= cutoff)
                    && TitleOfPath(item.Path) is { } id)
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// The ids of a "Para ti" library's titles someone is in the middle of: a movie with a resume point, a series with an
    /// episode half-watched, or one played lately that still has episodes left. Unlike <see cref="InUse"/>, a title
    /// finished (or marked watched) or only favorited isn't kept: the row is for what to watch next.
    /// </summary>
    private HashSet<string> InProgress(Folder library, Guid? owner = null)
    {
        var cutoff = DateTime.UtcNow - FollowPlanner.ActivityWindow;
        var ids = new HashSet<string>(StringComparer.Ordinal);

        // A "Para ti" library is its owner's alone: nobody else's watching counts (it was asked of all 21 users each time).
        var users = owner is { } ownerId && _users.GetUserById(ownerId) is { } only ? new[] { only } : FollowLibrary.AllUsers(_users);
        foreach (var user in users)
        {
            var resumable = new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode }, AncestorIds = new[] { library.Id }, IsResumable = true };
            foreach (var item in _library.GetItemList(resumable))
            {
                if (TitleOfPath(item.Path) is { } id)
                {
                    ids.Add(id);
                }
            }

            var recent = new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = new[] { library.Id },
                IsPlayed = true,
                OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) },
                Limit = 200,
            };
            foreach (var series in _library.GetItemList(recent)
                         .OfType<MediaBrowser.Controller.Entities.TV.Episode>()
                         .Where(e => _userData.GetUserData(user, e)?.LastPlayedDate >= cutoff)
                         .Select(e => e.Series)
                         .OfType<MediaBrowser.Controller.Entities.TV.Series>()
                         .DistinctBy(s => s.Id))
            {
                var left = new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { series.Id }, IsPlayed = false, Limit = 1 };
                if (TitleOfPath(series.Path) is { } id && _library.GetItemList(left).Count > 0)
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    private static IEnumerable<InternalItemsQuery> Queries(User user, Guid libraryId, bool shows)
    {
        var played = shows ? BaseItemKind.Episode : BaseItemKind.Movie;
        InternalItemsQuery Of(BaseItemKind kind) => new(user) { IncludeItemTypes = new[] { kind }, AncestorIds = new[] { libraryId } };
        var resumable = Of(played);
        resumable.IsResumable = true;
        var favorite = Of(shows ? BaseItemKind.Series : BaseItemKind.Movie);
        favorite.IsFavorite = true;
        var recent = Of(played);
        recent.OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending) };
        recent.Limit = 200;
        return new[] { resumable, favorite, recent };
    }

    /// <summary>The id in the name tag of the title folder holding <paramref name="path"/> (a movie's file, an episode's, or a show's folder).</summary>
    private static string? TitleOfPath(string? path)
    {
        for (var dir = path; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (FollowFiles.ShowIdOfFolder(Path.GetFileName(dir)) is { } id)
            {
                return id;
            }
        }

        return null;
    }
}
