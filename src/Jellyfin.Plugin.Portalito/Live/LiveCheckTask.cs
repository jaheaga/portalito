using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>One channel of the "En vivo" libraries, as its file says: its code, name, folder and playlist address.</summary>
public sealed record LiveChannelFile(string Code, string Name, string Folder, string Url)
{
    /// <summary>Whether it's a channel of the IPTV account (an <c>iptv_</c> folder) rather than the portal's.</summary>
    public bool Iptv => Folder.StartsWith(IptvLive.FolderPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether it's a channel that's on air only during a match (the "En vivo · Eventos" library's, or "… Solo Eventos"):
    /// off between matches, so a check says nothing about it. Never checked.
    /// </summary>
    public bool EventsOnly => Folder == RecentLibraries.IptvLiveFolderName(RecentLibraries.IptvEventsCategory)
                              || RecentLibraries.MatchKey(Name).Contains(" EVENTO", StringComparison.Ordinal);
}

/// <summary>
/// "Revisar canales en vivo": checks that each channel of the "En vivo" libraries really streams video
/// (<see cref="LiveChecker"/>), hides the ones that keep failing and brings them back when they work
/// (<see cref="LiveCheckStore"/>; the hourly "En vivo" sync leaves hidden channels out). The IPTV account's channels are
/// checked every run; the portal's at most once every <see cref="PortalEvery"/>, one at a time, each on a free portal
/// identity given back right after, so a viewer never waits for one. A channel someone is watching isn't checked.
/// <para>Safety net (from the Pluto TV plugin): when most of a source's checks fail, the trouble is likely on this side
/// (the internet, the account), and that source's results are not applied.</para>
/// </summary>
public sealed class LiveCheckTask : IScheduledTask
{
    /// <summary>How often the portal's channels are all checked.</summary>
    public static readonly TimeSpan PortalEvery = TimeSpan.FromHours(20);

    /// <summary>A source's round counts only with at least this many checks that said something.</summary>
    public const int SafetyMinimum = 6;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);

    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;
    private readonly ISessionManager _sessions;
    private readonly ITaskManager _tasks;
    private readonly LiveCheckStore _store;
    private readonly ILogger<LiveCheckTask> _logger;
    private readonly LiveChecker _checker;
    private readonly SemaphoreSlim _one = new(1, 1);

    public LiveCheckTask(IApplicationPaths paths, IPortalitoServicesProvider services, ISessionManager sessions, ITaskManager tasks, LiveCheckStore store, ILogger<LiveCheckTask> logger)
    {
        _paths = paths;
        _services = services;
        _sessions = sessions;
        _tasks = tasks;
        _store = store;
        _logger = logger;
        _checker = new LiveChecker(new HttpClient { Timeout = TimeSpan.FromSeconds(90) });
    }

    public string Name => "Revisar canales en vivo";

    public string Key => "PortalitoLiveCheck";

    public string Description => "Comprueba que cada canal de las bibliotecas \"En vivo\" transmita video. Oculta los que fallan dos veces seguidas y los vuelve a mostrar cuando funcionan.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(12).Ticks },
    };

    /// <summary>
    /// The channels of the "En vivo" libraries under <paramref name="liveRoot"/>, one per code (the first folder's, in
    /// folder order), "Hoy en vivo" left out (its files are events, copies of these). Pure apart from the listing.
    /// </summary>
    public static IReadOnlyList<LiveChannelFile> Channels(string liveRoot)
    {
        if (!Directory.Exists(liveRoot))
        {
            return Array.Empty<LiveChannelFile>();
        }

        var list = new List<LiveChannelFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(liveRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            if (name == RecentLibraries.TodayFolder)
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(folder, "*.strm").OrderBy(f => f, StringComparer.Ordinal))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (FollowFiles.ShowIdOfFolder(stem) is not { } code || !seen.Add(code))
                {
                    continue;
                }

                var url = File.ReadLines(file).FirstOrDefault()?.Trim();
                if (url is { Length: > 0 } && Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    list.Add(new LiveChannelFile(code, ChannelName(stem), name, url));
                }
            }
        }

        return list;
    }

    /// <summary>A channel's name from its file's stem: what comes before its <c>[portalito-…]</c> tag.</summary>
    public static string ChannelName(string stem)
    {
        var tag = stem.LastIndexOf(" [" + FollowFiles.ProviderKey + "-", StringComparison.Ordinal);
        return tag > 0 ? stem[..tag] : stem;
    }

    /// <summary>
    /// Whether a source's round is to be trusted: fewer than <see cref="SafetyMinimum"/> checks said something, or at most
    /// half of those that did found the channel failing.
    /// </summary>
    public static bool Trusted(IEnumerable<LiveCheckResult> results)
    {
        var said = results.Where(r => r.Outcome != LiveCheckOutcome.Unknown).ToList();
        return said.Count < SafetyMinimum || said.Count(r => r.Outcome != LiveCheckOutcome.Works) * 2 <= said.Count;
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { } config)
        {
            return;
        }

        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var listed = Channels(RecentLibraries.LiveRoot(config, _paths.DataPath));
            var known = _store.All;

            // The hidden ones too: their files are gone from the libraries, so they're checked from what the store kept.
            var channels = listed.Concat(known
                    .Where(p => p.Value.Hidden && p.Value.Url is { Length: > 0 } && !listed.Any(c => c.Code == p.Key))
                    .Select(p => new LiveChannelFile(p.Key, p.Value.Name, p.Value.Folder, p.Value.Url!)))
                .ToList();
            var portalDue = _store.PortalRound is not { } round || now - round >= PortalEvery;
            var todo = channels.Where(c => !c.EventsOnly && (c.Iptv || portalDue)).OrderBy(c => !c.Iptv).ToList();
            var watched = WatchedCodes();
            var results = new List<(LiveChannelFile Channel, LiveCheckResult Result)>();
            for (var i = 0; i < todo.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var channel = todo[i];
                if (!watched.Contains(channel.Code))
                {
                    results.Add((channel, await CheckAsync(channel, cancellationToken).ConfigureAwait(false)));
                    await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
                }

                progress.Report(100.0 * (i + 1) / Math.Max(todo.Count, 1));
            }

            var applied = new List<(LiveChannelFile Channel, LiveCheckResult Result)>();
            foreach (var source in results.GroupBy(r => r.Channel.Iptv))
            {
                var name = source.Key ? "IPTV" : "portal";
                if (Trusted(source.Select(r => r.Result)))
                {
                    applied.AddRange(source);
                }
                else
                {
                    _logger.LogWarning(
                        "Live checks: most of the {Source}'s {Count} channels failed this time ({Problems}); likely trouble on this side, so nothing changes",
                        name,
                        source.Count(),
                        string.Join("; ", source.Select(r => r.Result.Problem).OfType<string>().Distinct().Take(3)));
                }
            }

            var hiddenBefore = known.Where(p => p.Value.Hidden).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            _store.Apply(applied, now);
            if (portalDue && results.Any(r => !r.Channel.Iptv))
            {
                _store.SavePortalRound(now);
            }

            _store.Keep(channels.Select(c => c.Code).ToHashSet(StringComparer.Ordinal));
            var after = _store.All;
            var hidden = after.Where(p => p.Value.Hidden && !hiddenBefore.Contains(p.Key)).Select(p => p.Value.Name).ToList();
            var back = hiddenBefore.Where(c => after.TryGetValue(c, out var e) && !e.Hidden).Select(c => after[c].Name).ToList();
            _logger.LogInformation(
                "Live checks: {Checked} checked ({Portal} of the portal), {Works} work, {Failing} failing, {Unknown} unknown, {Watched} being watched; hidden now: {Hidden}; back: {Back}",
                results.Count,
                results.Count(r => !r.Channel.Iptv),
                results.Count(r => r.Result.Outcome == LiveCheckOutcome.Works),
                results.Count(r => r.Result.Outcome is LiveCheckOutcome.Fails or LiveCheckOutcome.Gone),
                results.Count(r => r.Result.Outcome == LiveCheckOutcome.Unknown),
                todo.Count - results.Count,
                hidden.Count == 0 ? "none" : string.Join(", ", hidden),
                back.Count == 0 ? "none" : string.Join(", ", back));
            foreach (var (channel, result) in applied.Where(r => r.Result.Outcome is LiveCheckOutcome.Fails or LiveCheckOutcome.Gone))
            {
                _logger.LogInformation("Live checks: {Channel} ({Folder}) failed: {Problem}", channel.Name, channel.Folder, result.Problem);
                LiveActivity.Add(LiveActivityKind.Check, channel.Code, "falló la revisión: " + result.Problem);
            }

            LiveActivity.Add(LiveActivityKind.Check, string.Empty, $"revisión: {results.Count} canales, {results.Count(r => r.Result.Outcome == LiveCheckOutcome.Works)} funcionan; ocultos ahora: {(hidden.Count == 0 ? "ninguno" : string.Join(", ", hidden))}; vuelven: {(back.Count == 0 ? "ninguno" : string.Join(", ", back))}");

            if ((hidden.Count > 0 || back.Count > 0)
                && _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "PortalitoLiveSync") is { State: TaskState.Idle } sync)
            {
                _tasks.QueueScheduledTask(sync.ScheduledTask, new TaskOptions());
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Checks one channel now (an event's, before it starts) and records the result, without the safety net: one check
    /// can't tell. Null when the item isn't a channel of an "En vivo" library.
    /// </summary>
    public async Task<LiveCheckResult?> CheckOneAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { } config
            || item.Path is not { Length: > 0 } path
            || !path.StartsWith(RecentLibraries.LiveRoot(config, _paths.DataPath) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(path)) is not { } code
            || !File.Exists(path)
            || File.ReadLines(path).FirstOrDefault()?.Trim() is not { Length: > 0 } url)
        {
            return null;
        }

        var channel = new LiveChannelFile(code, ChannelName(Path.GetFileNameWithoutExtension(path)), Path.GetFileName(Path.GetDirectoryName(path)!), url);
        if (channel.EventsOnly)
        {
            return null; // on air only near the match: an hour before says nothing
        }

        if (WatchedCodes().Contains(code))
        {
            return LiveCheckResult.Working(null);
        }

        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await CheckAsync(channel, cancellationToken).ConfigureAwait(false);
            _store.Apply(new[] { (channel, result) }, DateTimeOffset.UtcNow);
            LiveActivity.Add(LiveActivityKind.Check, code, result.Outcome == LiveCheckOutcome.Works ? "revisado antes de un evento: funciona" : "revisado antes de un evento: " + result.Problem);
            return result;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<LiveCheckResult> CheckAsync(LiveChannelFile channel, CancellationToken cancellationToken)
    {
        var url = new Uri(channel.Url);
        if (channel.Iptv)
        {
            return await _checker.CheckAsync(url, cancellationToken).ConfigureAwait(false);
        }

        // A portal channel takes a portal identity for the check: only a free one, given back right after.
        Proxy.PortalitoProxyService proxy;
        try
        {
            proxy = _services.Get().Proxy;
        }
        catch (Portal.PortalException ex)
        {
            return new LiveCheckResult(LiveCheckOutcome.Unknown, "el plugin no está listo: " + ex.Message);
        }

        if (proxy.LiveHolders().ContainsKey(channel.Code))
        {
            return LiveCheckResult.Working(null); // someone is playing it
        }

        if (!proxy.HasFreeLiveIdentity())
        {
            return new LiveCheckResult(LiveCheckOutcome.Unknown, "no hay identidad del portal libre");
        }

        try
        {
            return await _checker.CheckAsync(url, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            proxy.ReleaseLiveIdentity(channel.Code);
        }
    }

    // The channels people are playing now, by code (an "En vivo" file's or an event card's tag).
    private HashSet<string> WatchedCodes()
        => _sessions.Sessions
            .Select(s => s.NowPlayingItem?.Path)
            .OfType<string>()
            .Select(p => FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(p)))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
}
