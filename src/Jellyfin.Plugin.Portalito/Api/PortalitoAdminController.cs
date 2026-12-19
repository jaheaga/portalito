using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// Endpoints for the config page. Unlike the proxy endpoints these are for people, not ffmpeg, so they sit behind
/// Jellyfin's own admin policy: the connection test signs in to the portal with the saved account.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Portalito/Admin")]
public class PortalitoAdminController : ControllerBase
{
    // The last connection test's outcome, for the config page's status strip (until the server restarts).
    private static volatile TestSummary? _lastTest;

    private readonly ConnectionTester _tester;
    private readonly ITaskManager _tasks;
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly LibraryCleaner _cleaner;

    private readonly IPortalitoServicesProvider _services;
    private readonly IUserManager _users;
    private readonly ISessionManager _sessions;

    // The channel's "TV en vivo" folders, for the live-library checkboxes: they change rarely and the page asks often.
    private static volatile LiveFolderList? _liveFolders;

    private sealed record LiveFolderList(DateTime At, IReadOnlyList<string> Names);

    private static readonly TimeSpan LiveFoldersFor = TimeSpan.FromHours(1);

    private static volatile IptvLiveFolderList? _iptvLiveFolders;

    private sealed record IptvLiveFolderList(DateTime At, string Account, IReadOnlyList<IptvLiveFolderStatus>? Folders, bool Failed);

    private static readonly TimeSpan IptvLiveFoldersFor = TimeSpan.FromMinutes(10);

    private readonly Cache.VodCacheStore _vodCache;
    private readonly Channels.SubtitleFileCache _subtitles;

    public PortalitoAdminController(ConnectionTester tester, ITaskManager tasks, ILibraryManager library, IApplicationPaths paths, LibraryCleaner cleaner, IPortalitoServicesProvider services, IUserManager users, Cache.VodCacheStore vodCache, Channels.SubtitleFileCache subtitles, ISessionManager sessions)
    {
        _sessions = sessions;
        _subtitles = subtitles;
        _vodCache = vodCache;
        _users = users;
        _tester = tester;
        _tasks = tasks;
        _library = library;
        _paths = paths;
        _cleaner = cleaner;
        _services = services;
    }

    /// <summary>Tests the saved settings (see <see cref="ConnectionTester"/>); one line per check.</summary>
    [HttpPost("Test")]
    public async Task<ActionResult<IReadOnlyList<ConnectionCheck>>> Test(CancellationToken cancellationToken)
    {
        var checks = await _tester.RunAsync(cancellationToken).ConfigureAwait(false);
        _lastTest = new TestSummary(
            DateTime.UtcNow,
            checks.Any(c => c.Status == "error") ? "error" : checks.Any(c => c.Status == "warning") ? "warning" : "ok");
        return Ok(checks);
    }

    /// <summary>
    /// What the config page's status strip and library checkboxes show: the last connection test, every home-screen
    /// library the settings describe (switched on, buildable, on the server, how many titles), and the library sync's state.
    /// </summary>
    [HttpGet("Status")]
    public async Task<ActionResult<PortalitoStatus>> Status(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        // One look at the server's libraries (each read of them loads every library's settings from disk), matched by
        // marker and folder, and title counts without loading the titles: the page polls this while a sync runs.
        var existing = _cleaner.Existing();
        var folders = _library.GetVirtualFolders();
        var libraries = RecentLibraries.Plan(plugin.Configuration, _paths.DataPath, _cleaner.ForYouUsers()).Select(p =>
        {
            var match = p.Marker is { } marker && p.Root is { } root
                ? existing.FirstOrDefault(e => e.MarkerFile == marker && RecentLibraries.SamePath(e.Location, root))
                : null;
            var id = match is null ? (Guid?)null : folders.Where(f => f.Name == match.Name).Select(f => Guid.TryParse(f.ItemId, out var g) ? g : (Guid?)null).FirstOrDefault();
            int? items = id is { } libraryId
                ? _library.GetItemsResult(new InternalItemsQuery
                {
                    IncludeItemTypes = p.LiveFolder is not null ? new[] { BaseItemKind.Video }
                        : p.ForUser is not null || p.Group is LibraryGroup.Top or LibraryGroup.Personal ? new[] { BaseItemKind.Movie, BaseItemKind.Series }
                        : new[] { p.Shows ? BaseItemKind.Series : BaseItemKind.Movie },
                    AncestorIds = new[] { libraryId },
                    Recursive = true,
                    Limit = 0,
                    EnableTotalRecordCount = true,
                }).TotalRecordCount
                : null;
            return new LibraryStatus(p.Key, p.Name, p.Group.ToString(), p.Enabled, p.Active, p.Problem, id is not null, items);
        }).ToList();

        var worker = _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is RecentSyncTask);
        SyncStatus? sync = worker is null
            ? null
            : new SyncStatus(
                worker.State.ToString(),
                worker.CurrentProgress,
                worker.LastExecutionResult?.EndTimeUtc,
                worker.LastExecutionResult?.Status.ToString(),
                NextDaily(worker.Triggers, DateTime.Now));
        return Ok(new PortalitoStatus(_lastTest, libraries, sync, await LiveFolderNamesAsync(cancellationToken).ConfigureAwait(false), WithoutAccess().Select(u => u.Username).ToList(), await IptvLiveFoldersAsync(cancellationToken).ConfigureAwait(false)));
    }

    /// <summary>
    /// Whether the server can be restarted without cutting anyone off: who is playing something (sessions active in the
    /// last 5 minutes, as the dashboard counts them), and who of them isn't in <c>RestartAllowedUsers</c>. Quiet when
    /// that second list is empty. For the operator's restart and update scripts; nothing here restarts anything.
    /// </summary>
    [HttpGet("Quiet")]
    public ActionResult<QuietStatus> Quiet()
    {
        var since = DateTime.UtcNow.AddMinutes(-5);
        var watching = _sessions.Sessions
            .Where(s => s.NowPlayingItem is not null && s.LastActivityDate >= since && !string.IsNullOrEmpty(s.UserName))
            .Select(s => s.UserName);
        return Ok(QuietCheck(watching, Plugin.Instance?.Configuration.RestartAllowedUsers));
    }

    /// <summary>
    /// The people in <paramref name="watching"/> (once each, A-Z) and those of them not named in
    /// <paramref name="allowed"/> (<c>,</c> or <c>;</c> separated, any case).
    /// </summary>
    public static QuietStatus QuietCheck(IEnumerable<string> watching, string? allowed)
    {
        var ok = (allowed ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var people = watching.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var others = people.Where(p => !ok.Contains(p)).ToList();
        return new QuietStatus(others.Count == 0, people, others);
    }

    /// <summary>
    /// Enabled users who can't open the Portalito channel: every Portalito library looks empty to them (its titles are
    /// the channel's). What a user created with only some libraries and no channels ends up with.
    /// </summary>
    private List<Jellyfin.Database.Implementations.Entities.User> WithoutAccess()
    {
        var known = _cleaner.ForYouUsers().Select(u => u.Id).ToHashSet();
        return Following.FollowLibrary.AllUsers(_users)
            .Where(u => !u.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled) && !known.Contains(u.Id))
            .ToList();
    }

    /// <summary>
    /// Gives the users who can't open the Portalito channel every library and channel, without live TV (as a new user
    /// gets with <c>NewUserSetup</c>), and builds their "Para ti". Returns their names.
    /// </summary>
    [HttpPost("FixUsers")]
    public async Task<ActionResult<IReadOnlyList<string>>> FixUsers()
    {
        var fixedUsers = new List<string>();
        foreach (var user in WithoutAccess())
        {
            if (Users.UserSetup.GiveAccess(user))
            {
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
                fixedUsers.Add(user.Username);
            }
        }

        if (fixedUsers.Count > 0)
        {
            Recent.ForYouSyncTask.RequestEveryone();
            Recent.ForYouSyncTask.Queue(_tasks);
        }

        return Ok(fixedUsers);
    }

    /// <summary>The channel's "TV en vivo" folder names (cached an hour); null when the portal can't say right now.</summary>
    private async Task<IReadOnlyList<string>?> LiveFolderNamesAsync(CancellationToken cancellationToken)
    {
        if (_liveFolders is { } cached && DateTime.UtcNow - cached.At < LiveFoldersFor)
        {
            return cached.Names;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var names = (await Live.LiveFolders.ListAsync(_services.Get(), timeout.Token).ConfigureAwait(false)).Select(f => f.Name).ToList();
            _liveFolders = new LiveFolderList(DateTime.UtcNow, names);
            return names;
        }
        catch (Exception ex) when (ex is Portal.PortalException or HttpRequestException or OperationCanceledException)
        {
            return _liveFolders?.Names;
        }
    }

    /// <summary>
    /// The IPTV account's live categories with how many channels each holds (the catalog caches the listing); null when
    /// there's no IPTV source or it can't say right now.
    /// </summary>
    private async Task<IReadOnlyList<IptvLiveFolderStatus>?> IptvLiveFoldersAsync(CancellationToken cancellationToken)
    {
        Xtream.XtreamCatalog? xtream;
        try
        {
            xtream = _services.Get().Xtream;
        }
        catch (Portal.PortalException)
        {
            return null; // the plugin isn't configured yet
        }

        if (xtream is null)
        {
            return null;
        }

        // Kept per account, and a failed read isn't repeated for a minute: the page asks every few seconds while a sync runs.
        var account = xtream.Client.LiveUrl(0).AbsoluteUri; // the panel and the account on it
        var held = _iptvLiveFolders;
        if (held is not null && held.Account == account && DateTime.UtcNow - held.At < (held.Failed ? TimeSpan.FromMinutes(1) : IptvLiveFoldersFor))
        {
            return held.Folders;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var folders = new List<IptvLiveFolderStatus>();
            foreach (var category in await xtream.LiveCategoriesAsync(timeout.Token).ConfigureAwait(false))
            {
                folders.Add(new IptvLiveFolderStatus(category.Name.Trim(), (await xtream.LiveChannelsAsync(category.Id, timeout.Token).ConfigureAwait(false)).Count));
            }

            _iptvLiveFolders = new IptvLiveFolderList(DateTime.UtcNow, account, folders, false);
            return folders;
        }
        catch (Exception ex) when (ex is Xtream.XtreamException or HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var last = held is not null && held.Account == account ? held.Folders : null;
            _iptvLiveFolders = new IptvLiveFolderList(DateTime.UtcNow, account, last, true);
            return last;
        }
    }

    /// <summary>What the video cache holds (setting <c>VodCache</c>): its folder, limit, use, titles and downloads running.</summary>
    [HttpGet("VideoCache")]
    public ActionResult<VideoCacheStatus> VideoCache()
        => new VideoCacheStatus(
            _vodCache.Enabled,
            _vodCache.Root,
            _vodCache.MaxBytes,
            _vodCache.UsedBytes(),
            _vodCache.Entries().OrderByDescending(e => e.LastUsed).Select(e => new VideoCacheTitle(e.ContentId, e.SeriesId, e.Length, e.SavedAt, e.LastUsed, e.Reason)).ToList(),
            _vodCache.Saving.ToList());

    /// <summary>
    /// Starts keeping one title's whole file: a Portalito movie or episode, by its Jellyfin item id. Answers at once
    /// (202); the download goes on in the background and shows in <see cref="VideoCache"/>.
    /// </summary>
    [HttpPost("VideoCache/Save")]
    public IActionResult VideoCacheSave([FromQuery] Guid itemId)
    {
        if (!_vodCache.Enabled)
        {
            return Conflict("The video cache is off.");
        }

        var item = _library.GetItemById(itemId);
        if (item is null || (Following.PlaybackWarmUp.PortalIds(item, mirrored: true) ?? Following.PlaybackWarmUp.PortalIds(item, mirrored: false)) is not { } ids)
        {
            return NotFound("Not a Portalito movie or episode.");
        }

        // Not the request's token: the download outlives this call.
        _ = Cache.VodCacheTask.SaveAsync(_vodCache, _services.Get(), _subtitles, new Cache.WantedVod(ids.ContentId, ids.SeriesId, Cache.VodCachePlan.Asked), CancellationToken.None);
        return Accepted(new { ids.ContentId });
    }

    /// <summary>Deletes one kept title (<paramref name="contentId"/>), or all of them when none is given.</summary>
    [HttpDelete("VideoCache")]
    public ActionResult<int> VideoCacheDelete([FromQuery] string? contentId)
        => string.IsNullOrEmpty(contentId) ? _vodCache.Clear() : (_vodCache.Remove(contentId) ? 1 : 0);

    /// <summary>Runs the library sync now (it fills libraries switched on and removes ones switched off).</summary>
    [HttpPost("SyncLibraries")]
    public IActionResult SyncLibraries()
    {
        _tasks.QueueScheduledTask<RecentSyncTask>();
        return NoContent();
    }

    /// <summary>
    /// Gives a user's "Para ti" library a head start: their watch history from elsewhere (another server), as a JSON array
    /// of <c>{tmdbId, isSeries, title, year, lastPlayed, favorite, finished}</c>, merged with what they watch here. An empty
    /// array removes it. The "Para ti" refresh is queued right away.
    /// </summary>
    [HttpPost("ForYouSeeds")]
    public async Task<IActionResult> ForYouSeeds([FromQuery] string user, CancellationToken cancellationToken)
    {
        if (_cleaner.ForYouUsers().FirstOrDefault(u => string.Equals(u.Name, user, StringComparison.OrdinalIgnoreCase)) is not { } who)
        {
            return NotFound($"No user called \"{user}\" gets a \"Para ti\" library (they must exist, be enabled and see the Portalito channel).");
        }

        string body;
        using (var reader = new StreamReader(Request.Body))
        {
            body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<ForYouSeed> seeds;
        try
        {
            seeds = ForYou.ParseImported(string.IsNullOrWhiteSpace(body) ? "[]" : body);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return BadRequest("Not a JSON array of titles: " + ex.Message);
        }

        var path = ForYou.ImportedPath(_paths.DataPath, who.Id);
        if (seeds.Count == 0)
        {
            System.IO.File.Delete(path);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await System.IO.File.WriteAllTextAsync(path, ForYou.SerializeImported(seeds), cancellationToken).ConfigureAwait(false);
        }

        Recent.ForYouSyncTask.Request(new[] { who.Id });
        Recent.ForYouSyncTask.Queue(_tasks);
        return Ok(new { User = who.Name, Titles = seeds.Count });
    }

    /// <summary>
    /// The offline check of the "Para ti" scoring: hides each user's latest watched titles and counts how many the
    /// current and the previous scoring recommend back (<see cref="RecentSyncTask.CheckForYouAsync"/>). Only reads; one
    /// TMDB call per title watched, cached. <paramref name="user"/> limits it to one person.
    /// </summary>
    [HttpGet("ForYouCheck")]
    public async Task<ActionResult<ForYouCheckReport>> ForYouCheck([FromQuery] string? user, CancellationToken cancellationToken)
    {
        if (_tasks.ScheduledTasks.Select(t => t.ScheduledTask).OfType<RecentSyncTask>().FirstOrDefault() is not { } sync)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "The Novedades sync isn't registered.");
        }

        var only = string.IsNullOrWhiteSpace(user) ? null : user.Trim();
        if (only is not null && !_cleaner.ForYouUsers().Any(u => string.Equals(u.Name, only, StringComparison.OrdinalIgnoreCase)))
        {
            return NotFound($"No user called \"{only}\" gets a \"Para ti\" library (they must exist, be enabled and see the Portalito channel).");
        }

        return await sync.CheckForYouAsync(only, cancellationToken).ConfigureAwait(false) is { } report
            ? Ok(report)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, "The check needs the plugin configured: the portal account and a TMDB key.");
    }

    /// <summary>The next time a daily trigger fires after <paramref name="now"/> (server-local), as UTC; null without one.</summary>
    internal static DateTime? NextDaily(IEnumerable<TaskTriggerInfo> triggers, DateTime now)
        => triggers
            .Where(t => t.Type == TaskTriggerInfoType.DailyTrigger && t.TimeOfDayTicks is not null)
            .Select(t =>
            {
                var at = now.Date.AddTicks(t.TimeOfDayTicks!.Value);
                return (at <= now ? at.AddDays(1) : at).ToUniversalTime();
            })
            .OrderBy(t => t)
            .Select(t => (DateTime?)t)
            .FirstOrDefault();

    /// <summary>
    /// Replaces the secret that signs every proxy URL, revoking them all: the 12-hour VOD and 7-day live URLs Jellyfin
    /// handed out, and the never-expiring ones in the "Siguiendo" .strm files (anyone who copied one could otherwise
    /// stream the portal account without signing in to Jellyfin). Running playback stops; the Siguiendo and Novedades
    /// syncs are queued so their files are rewritten with the new signature right away.
    /// </summary>
    [HttpPost("RotateSecret")]
    public IActionResult RotateSecret()
    {
        if (Plugin.Instance is not { } plugin)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        plugin.Configuration.ProxySigningSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        plugin.SaveConfiguration();
        _tasks.QueueScheduledTask<Following.FollowSyncTask>();
        _tasks.QueueScheduledTask<Recent.RecentSyncTask>();
        return NoContent();
    }
}

/// <summary>The last connection test: when (UTC) and its worst outcome (<c>ok</c>, <c>warning</c>, <c>error</c>).</summary>
public sealed record TestSummary(DateTime At, string Status);

/// <summary>Whether a restart cuts nobody off (<see cref="PortalitoAdminController.Quiet"/>): who is watching, and who of them may not be.</summary>
public sealed record QuietStatus(bool Quiet, IReadOnlyList<string> Watching, IReadOnlyList<string> Others);

/// <summary>One home-screen library for the config page (see <see cref="PlannedLibrary"/>), with its title count when it exists.</summary>
public sealed record LibraryStatus(string Key, string Name, string Group, bool Enabled, bool Active, string? Problem, bool Exists, int? Items);

/// <summary>The library sync task: its state, progress while running, last run (UTC) and outcome, and next scheduled run (UTC).</summary>
public sealed record SyncStatus(string State, double? Progress, DateTime? LastEnd, string? LastResult, DateTime? NextRun);

/// <summary>
/// Everything the config page's status strip and library cards show, with the channel's "TV en vivo" folders (null if
/// unknown) and the IPTV account's live categories (null without an IPTV source, or if unknown).
/// </summary>
public sealed record PortalitoStatus(TestSummary? LastTest, IReadOnlyList<LibraryStatus> Libraries, SyncStatus? Sync, IReadOnlyList<string>? LiveFolders, IReadOnlyList<string>? UsersWithoutAccess = null, IReadOnlyList<IptvLiveFolderStatus>? IptvLiveFolders = null);

/// <summary>One live category of the IPTV account for the config page: its name and how many channels it holds.</summary>
public sealed record IptvLiveFolderStatus(string Name, int Channels);

/// <summary>The video cache, for the settings page.</summary>
public sealed record VideoCacheStatus(bool Enabled, string Folder, long MaxBytes, long UsedBytes, IReadOnlyList<VideoCacheTitle> Titles, IReadOnlyList<string> Saving);

/// <summary>One kept title.</summary>
public sealed record VideoCacheTitle(string ContentId, string SeriesId, long Bytes, DateTimeOffset SavedAt, DateTimeOffset LastUsed, string Reason);
