using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Live;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Portalito.Api;

/// <summary>
/// The live channels' state for administrators: what's playing now (the "Live now" page, after the Pluto TV and
/// BBC plugins' status pages) and the channels' checks (<see cref="LiveCheckTask"/>).
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Portalito/Live")]
public class PortalitoLiveController : ControllerBase
{
    private readonly LiveCheckStore _checks;
    private readonly ISessionManager _sessions;
    private readonly IApplicationPaths _paths;
    private readonly IPortalitoServicesProvider _services;

    public PortalitoLiveController(LiveCheckStore checks, ISessionManager sessions, IApplicationPaths paths, IPortalitoServicesProvider services)
    {
        _checks = checks;
        _sessions = sessions;
        _paths = paths;
        _services = services;
    }

    /// <summary>
    /// Every checked channel by code: name, folder, failures in a row, hidden or not, when it was last checked and last
    /// worked, the last outcome and problem, and the skew; and when the portal's channels were last all checked. The
    /// automatic events read it to keep events off failing channels.
    /// </summary>
    [HttpGet("Checks")]
    public ActionResult<object> Checks()
        => Ok(new
        {
            _checks.PortalRound,
            Channels = _checks.All.OrderBy(p => p.Value.Folder, StringComparer.Ordinal).ThenBy(p => p.Value.Name, StringComparer.Ordinal)
                .Select(p => new
                {
                    Code = p.Key,
                    p.Value.Name,
                    p.Value.Folder,
                    p.Value.Failures,
                    p.Value.Hidden,
                    p.Value.Checked,
                    p.Value.Worked,
                    Last = p.Value.Last?.ToString(),
                    p.Value.Problem,
                    p.Value.Skew,
                }),
        });

    /// <summary>
    /// The live channels of the "En vivo" libraries by name (<see cref="LiveThumbs.ChannelNames"/>), and the IPTV
    /// account's as parts of names (<see cref="LiveThumbs.IptvPartNames"/>): what the settings page's channel pickers
    /// offer.
    /// </summary>
    [HttpGet("Channels")]
    public ActionResult<object> Channels()
    {
        var config = Plugin.Instance?.Configuration;
        var files = config is null ? Array.Empty<LiveChannelFile>() : CachedChannels(Recent.RecentLibraries.LiveRoot(config, _paths.DataPath));
        return Ok(new { Channels = LiveThumbs.ChannelNames(files), Iptv = LiveThumbs.IptvPartNames(files) });
    }

    private static (DateTime At, string Root, IReadOnlyList<LiveChannelFile> Files) _channels = (DateTime.MinValue, string.Empty, Array.Empty<LiveChannelFile>());

    // The libraries' channels, read at most every 30 s: the page asks every 5 s, and each read opens every channel's file.
    internal static IReadOnlyList<LiveChannelFile> CachedChannels(string root)
    {
        var cached = _channels;
        if (cached.Root == root && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(30))
        {
            return cached.Files;
        }

        var files = LiveCheckTask.Channels(root);
        _channels = (DateTime.UtcNow, root, files);
        return files;
    }

    /// <summary>
    /// What's live now: each person watching a live channel (who, device, app, how it plays, the portal identity the
    /// channel holds, its ffmpeg's CPU), the portal identities in use, the machine's CPU, the checks' totals and the
    /// latest activity (<see cref="LiveActivity"/>).
    /// </summary>
    [HttpGet("Now")]
    public ActionResult<object> Now()
    {
        var config = Plugin.Instance?.Configuration;
        var liveRoot = config is null ? null : Recent.RecentLibraries.LiveRoot(config, _paths.DataPath) + Path.DirectorySeparatorChar;
        var files = config is null ? Array.Empty<LiveChannelFile>() : CachedChannels(Recent.RecentLibraries.LiveRoot(config, _paths.DataPath));
        var checks = _checks.All;
        var names = files.GroupBy(f => f.Code).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
        foreach (var (code, entry) in checks)
        {
            names.TryAdd(code, entry.Name);
        }

        string NameOf(string code) => names.TryGetValue(code, out var n) ? n : code;

        IReadOnlyDictionary<string, int> holders = new Dictionary<string, int>();
        var identities = 0;
        try
        {
            var proxy = _services.Get().Proxy;
            holders = proxy.LiveHolders();
            identities = proxy.LiveIdentityCount;
        }
        catch (Portal.PortalException)
        {
            // Not configured: no identities to show.
        }

        var cpu = ProcCpu.LiveFfmpeg();
        var watching = _sessions.Sessions
            .Where(s => s.NowPlayingItem is { } item
                        && ((item.Path is { } path && liveRoot is not null && path.StartsWith(liveRoot, StringComparison.Ordinal))
                            || item.Type == Jellyfin.Data.Enums.BaseItemKind.TvChannel))
            .Select(s =>
            {
                var item = s.NowPlayingItem!;
                var code = FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(item.Path ?? string.Empty)) ?? item.ChannelId?.ToString("N") ?? string.Empty;
                var t = s.TranscodingInfo;
                return new
                {
                    Code = code,
                    Channel = item.Name,
                    s.UserName,
                    Device = s.DeviceName,
                    App = s.Client + (string.IsNullOrEmpty(s.ApplicationVersion) ? string.Empty : " " + s.ApplicationVersion),
                    Address = s.RemoteEndPoint,
                    Method = s.PlayState?.PlayMethod?.ToString(),
                    Paused = s.PlayState?.IsPaused == true,
                    Video = t is null ? null : (t.IsVideoDirect ? "copy " : "encode ") + (t.VideoCodec ?? "?") + (t.Width is { } w && t.Height is { } h ? $" {w}x{h}" : string.Empty),
                    Audio = t is null ? null : (t.IsAudioDirect ? "copy " : "encode ") + (t.AudioCodec ?? "?"),
                    Mbps = t?.Bitrate is { } b ? Math.Round(b / 1_000_000.0, 1) : (double?)null,
                    Identity = holders.TryGetValue(code, out var index) ? index + 1 : (int?)null,
                    Cpu = cpu.TryGetValue(code, out var percent) && percent is { } p ? Math.Round(p, 1) : (double?)null,
                };
            })
            .OrderBy(w => w.Channel, StringComparer.Ordinal)
            .ToList();

        return Ok(new
        {
            At = DateTimeOffset.UtcNow,
            Watching = watching,
            Identities = new
            {
                Count = identities,
                Holders = holders.OrderBy(h => h.Value).Select(h => new { Channel = NameOf(h.Key), Identity = h.Value + 1 }),
            },
            Cpu = new
            {
                Machine = ProcCpu.Machine() is { } m ? Math.Round(m, 1) : (double?)null,
                Live = Math.Round(cpu.Values.Sum(v => v ?? 0), 1),
            },
            Checks = new
            {
                _checks.PortalRound,
                Channels = files.Count,
                Checked = checks.Count,
                Hidden = checks.Where(c => c.Value.Hidden).Select(c => new { c.Value.Name, c.Value.Folder, c.Value.Problem, c.Value.Checked }),
                Failing = checks.Where(c => !c.Value.Hidden && c.Value.Failures > 0).Select(c => new { c.Value.Name, c.Value.Folder, c.Value.Problem, c.Value.Checked }),
                Skewed = checks.Where(c => Math.Abs(c.Value.Skew ?? 0) > 1).Select(c => new { c.Value.Name, Seconds = Math.Round(c.Value.Skew!.Value) }),
            },
            Activity = LiveActivity.Recent().Take(150).Select(a => new { a.At, Kind = a.Kind.ToString(), Channel = a.Channel.Length == 0 ? string.Empty : NameOf(a.Channel), a.Text }),
        });
    }
}
