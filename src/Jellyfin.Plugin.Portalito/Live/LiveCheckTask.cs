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

    /// <summary>
    /// How often every channel is checked. The task runs every 30 minutes; between full rounds it checks only the main
    /// feeds of <c>LiveThumbChannels</c>, whose pictures (<see cref="LiveThumbs"/>) come from those checks.
    /// </summary>
    public static readonly TimeSpan FullEvery = TimeSpan.FromHours(12) - TimeSpan.FromMinutes(15);

    /// <summary>How much of the newest segment is read for a feed whose picture is drawn: enough for a whole keyframe.</summary>
    public const int PictureBytes = 2 * 1024 * 1024;

    /// <summary>A source's round counts only with at least this many checks that said something.</summary>
    public const int SafetyMinimum = 6;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The wait after an IPTV check: a panel session lingers on the account for about a minute after its last request, so
    /// checks this far apart keep at most a couple of the account's connections.
    /// </summary>
    public static readonly TimeSpan IptvPause = TimeSpan.FromSeconds(25);

    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;
    private readonly ISessionManager _sessions;
    private readonly ITaskManager _tasks;
    private readonly LiveCheckStore _store;
    private readonly ILogger<LiveCheckTask> _logger;
    private readonly LiveChecker _checker;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly LiveThumbs _thumbs;

    public LiveCheckTask(
        IApplicationPaths paths,
        IPortalitoServicesProvider services,
        ISessionManager sessions,
        ITaskManager tasks,
        LiveCheckStore store,
        ILogger<LiveCheckTask> logger,
        MediaBrowser.Controller.Library.ILibraryManager library,
        MediaBrowser.Controller.MediaEncoding.IMediaEncoder encoder)
    {
        _thumbs = new LiveThumbs(library, services, logger, () => encoder.EncoderPath);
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

    public string Description => "Comprueba que cada canal de las bibliotecas \"En vivo\" transmita video (todos cada 12 horas; cada 30 minutos la señal principal de los canales con imagen en vivo, cuya tarjeta se actualiza). Oculta los que fallan dos veces seguidas y los vuelve a mostrar cuando funcionan.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromMinutes(30).Ticks },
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
        // The "En vivo · Eventos" library last: an IPTV feed that's also in a zone library ("DSPORTS · HD", 24/7) takes
        // that folder, not the events one, which "iptv__eventos" would win A-Z and make it EventsOnly (never a main feed,
        // never checked, no live picture).
        var events = RecentLibraries.IptvLiveFolderName(RecentLibraries.IptvEventsCategory);
        foreach (var folder in Directory.EnumerateDirectories(liveRoot)
                     .OrderBy(d => Path.GetFileName(d) == events)
                     .ThenBy(d => d, StringComparer.Ordinal))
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
                    .Where(p => p.Value.Hidden && !listed.Any(c => c.Code == p.Key))
                    .Select(p => new LiveChannelFile(p.Key, p.Value.Name, p.Value.Folder, p.Value.Url ?? string.Empty)))
                .ToList();
            var hiddenBefore = known.Where(p => p.Value.Hidden).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var full = _store.FullRound is not { } fullAt || now - fullAt >= FullEvery;
            var portalDue = full && (_store.PortalRound is not { } round || now - round >= PortalEvery);
            var mains = LiveThumbs.MainFeeds(listed, config.LiveThumbChannels, known);
            var pictured = mains.Select(m => m.Code).ToHashSet(StringComparer.Ordinal);

            // Every file of the main feeds' broadcasts (their copies and backups) shows the main feed's card.
            var files = LiveThumbs.AllFiles(RecentLibraries.LiveRoot(config, _paths.DataPath));
            var broadcasts = mains.ToDictionary(m => m.Code, m => LiveThumbs.SameBroadcast(files, m).Select(f => f.Code).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            var showing = broadcasts.Values.SelectMany(c => c).ToHashSet(StringComparer.Ordinal);

            // Between full rounds, only the main feeds; in a full one, every channel (the portal's when due).
            var todo = full
                ? channels.Where(c => !c.EventsOnly && (c.Iptv || portalDue || pictured.Contains(c.Code))).OrderBy(c => !c.Iptv).ToList()
                : mains.ToList();
            if (todo.Count == 0)
            {
                await _thumbs.RestoreAsync(files, showing, _paths.DataPath, now).ConfigureAwait(false);
                return;
            }

            var watched = WatchedCodes();
            var results = new List<(LiveChannelFile Channel, LiveCheckResult Result)>();
            var drawn = 0;
            for (var i = 0; i < todo.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var channel = todo[i];
                if (channel.Iptv && WatchedCodes().Any(IsIptvCode))
                {
                    // Someone is watching an IPTV channel: the account's connections are theirs; the rest waits for the next round.
                    progress.Report(100.0 * (i + 1) / Math.Max(todo.Count, 1));
                    continue;
                }

                if (!watched.Contains(channel.Code))
                {
                    var result = await CheckAsync(channel, cancellationToken, pictured.Contains(channel.Code) ? PictureBytes : LiveChecker.SegmentBytes).ConfigureAwait(false);
                    if (result.Segment is { } segment && pictured.Contains(channel.Code))
                    {
                        drawn += await _thumbs.DrawAsync(channel, segment, files, _paths.DataPath, cancellationToken).ConfigureAwait(false) ? 1 : 0;
                    }

                    results.Add((channel, result with { Segment = null }));
                    await Task.Delay(channel.Iptv ? IptvPause : Pause, cancellationToken).ConfigureAwait(false);
                }

                progress.Report(100.0 * (i + 1) / Math.Max(todo.Count, 1));
            }

            var applied = new List<(LiveChannelFile Channel, LiveCheckResult Result)>();
            foreach (var source in results.GroupBy(r => r.Channel.Iptv))
            {
                var name = source.Key ? "IPTV" : "portal";

                // Judged on the channels showing: the hidden ones are expected to fail. A channel that works always counts.
                if (Trusted(source.Where(r => !hiddenBefore.Contains(r.Channel.Code)).Select(r => r.Result)))
                {
                    applied.AddRange(source);
                }
                else
                {
                    applied.AddRange(source.Where(r => r.Result.Outcome == LiveCheckOutcome.Works));
                    _logger.LogWarning(
                        "Live checks: most of the {Source}'s {Count} channels failed this time ({Problems}); likely trouble on this side, so nothing changes",
                        name,
                        source.Count(),
                        string.Join("; ", source.Select(r => r.Result.Problem).OfType<string>().Distinct().Take(3)));
                }
            }

            // A short round only counts: hiding is for full rounds, whose safety net sees enough channels to tell an outage.
            _store.Apply(applied, now, mayHide: full);

            // 5: a round that learned nothing (no free identity all along) is tried again on the next run.
            if (full)
            {
                _store.SaveFullRound(now);
            }

            if (portalDue && results.Any(r => !r.Channel.Iptv && r.Result.Outcome != LiveCheckOutcome.Unknown))
            {
                _store.SavePortalRound(now);
            }
            else if (portalDue && todo.Any(c => !c.Iptv))
            {
                _logger.LogInformation("Live checks: no portal channel could be checked this time (no free portal identity); trying on the next run");
            }

            if (full)
            {
                // Only a full round sees every listed channel: a short one would forget the others' results.
                _store.Keep(listed.Select(c => c.Code).ToHashSet(StringComparer.Ordinal), now);
            }

            // A main feed someone is watching (or any IPTV one while IPTV is watched) wasn't drawn: its card stays.
            var watchedNow = WatchedCodes();
            var iptvWatched = watchedNow.Any(IsIptvCode);
            var keep = mains.Where(m => watchedNow.Contains(m.Code) || (m.Iptv && iptvWatched)).SelectMany(m => broadcasts[m.Code]).ToHashSet(StringComparer.Ordinal);
            var restored = await _thumbs.RestoreAsync(files, showing, _paths.DataPath, now, keep).ConfigureAwait(false);
            if (mains.Count > 0)
            {
                _logger.LogInformation("Live pictures: {Drawn} of {Mains} main feeds drawn{Restored}", drawn, mains.Count, restored.Count == 0 ? string.Empty : "; logo cards back for " + string.Join(", ", restored));
            }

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
                LiveActivity.Add(LiveActivityKind.Check, channel.Code, "check failed: " + result.Problem);
            }

            if (full || hidden.Count > 0 || back.Count > 0)
            {
                LiveActivity.Add(LiveActivityKind.Check, string.Empty, $"check: {results.Count} channels, {results.Count(r => r.Result.Outcome == LiveCheckOutcome.Works)} work; hidden now: {(hidden.Count == 0 ? "none" : string.Join(", ", hidden))}; back: {(back.Count == 0 ? "none" : string.Join(", ", back))}");
            }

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

            // One check can't hide an event's channel right before its match: it's only counted.
            _store.Apply(new[] { (channel, result) }, DateTimeOffset.UtcNow, mayHide: false);
            LiveActivity.Add(LiveActivityKind.Check, code, result.Outcome == LiveCheckOutcome.Works ? "checked before an event: works" : "checked before an event: " + result.Problem);
            return result;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<LiveCheckResult> CheckAsync(LiveChannelFile channel, CancellationToken cancellationToken, int segmentBytes = LiveChecker.SegmentBytes)
    {
        PortalitoServices services;
        try
        {
            services = _services.Get();
        }
        catch (Portal.PortalException ex)
        {
            return new LiveCheckResult(LiveCheckOutcome.Unknown, "the plugin is not ready: " + ex.Message);
        }

        // The address made now from the code, as the sync writes it: a stored one may carry an old signature.
        var url = new Uri(IsIptvCode(channel.Code) ? services.Signer.XtreamLivePlayUrl(IptvLive.StreamId(channel.Code)) : services.Signer.LivePlayUrl(channel.Code));
        if (IsIptvCode(channel.Code))
        {
            return await _checker.CheckAsync(url, cancellationToken, segmentBytes).ConfigureAwait(false);
        }

        // A portal channel takes a portal identity for the check: only a free one, given back right after.
        var proxy = services.Proxy;

        if (proxy.LiveHolders().ContainsKey(channel.Code))
        {
            return LiveCheckResult.Working(null); // someone is playing it
        }

        if (!proxy.HasFreeLiveIdentity())
        {
            return new LiveCheckResult(LiveCheckOutcome.Unknown, "no free portal identity");
        }

        try
        {
            return await _checker.CheckAsync(url, cancellationToken, segmentBytes).ConfigureAwait(false);
        }
        finally
        {
            // Not if someone started the channel meanwhile: the identity is theirs now.
            if (!WatchedCodes().Contains(channel.Code))
            {
                proxy.ReleaseLiveIdentity(channel.Code);
            }
        }
    }

    // An IPTV channel's code ("x" and its stream id) rather than a portal channel's.
    private static bool IsIptvCode(string code) => code.Length > 1 && code[0] == 'x' && code[1..].All(char.IsAsciiDigit);

    // The channels people are playing now, by code (an "En vivo" file's or an event card's tag).
    private HashSet<string> WatchedCodes()
        => _sessions.Sessions
            .Select(s => s.NowPlayingItem?.Path)
            .OfType<string>()
            .Select(p => FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(p)))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
}
