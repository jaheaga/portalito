using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Portal;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Gives a "Siguiendo" episode the portal's subtitles, as the channel does. The portal names an episode's subtitle files
/// only in its play call (<c>startPlayVOD</c>), one call per episode, so they're fetched when the episode is about to
/// play -- not for every mirrored episode (500 play calls for one long show) -- and saved next to its .strm as
/// <c>SxxEyy.&lt;lang&gt;.srt</c>, where Jellyfin finds external subtitles.
/// </summary>
/// <remarks>
/// Jellyfin re-probes a .strm on every playback (<c>MediaSourceManager.GetPlaybackMediaSources</c>), listing its folder
/// through a single, never-cleared <see cref="IDirectoryService"/>: once a season folder was listed, files added later
/// stay invisible and that refresh even drops subtitles a scan had found. So after writing the files the folder is
/// evicted from that cache (its private dictionaries, by reflection; if a Jellyfin version renames them the files are
/// still picked up by the next library scan).
/// </remarks>
public sealed class FollowSubtitles
{
    private static readonly TimeSpan CheckedFor = TimeSpan.FromHours(12);

    /// <summary>How long playback start waits for the subtitles at most: past it the episode starts without them.</summary>
    internal static readonly TimeSpan StartBudget = TimeSpan.FromSeconds(6);

    /// <summary>How long a failed or too-slow attempt isn't repeated: a slow portal mustn't delay every start.</summary>
    private static readonly TimeSpan FailedFor = TimeSpan.FromMinutes(10);
    private static readonly string[] CacheFields = { "_cache", "_fileCache", "_filePathCache" };

    private readonly IPortalitoServicesProvider _services;
    private readonly SubtitleFileCache _files;
    private readonly IDirectoryService _directoryService;
    private readonly ILogger<FollowSubtitles> _logger;

    // Episodes already looked at (most have no subtitles at all): one portal call per episode per 12 h, not per playback-info call.
    private readonly ConcurrentDictionary<string, DateTime> _checked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _failed = new(StringComparer.Ordinal);

    // One fetch per episode at a time, shared by every caller waiting for it.
    private readonly SingleFlight _flights = new();

    private readonly Cache.VodCacheStore? _vodCache;

    public FollowSubtitles(IPortalitoServicesProvider services, SubtitleFileCache files, IDirectoryService directoryService, ILogger<FollowSubtitles> logger, Cache.VodCacheStore? vodCache = null)
    {
        _vodCache = vodCache;
        _services = services;
        _files = files;
        _directoryService = directoryService;
        _logger = logger;
    }

    /// <summary>
    /// Logs that fetching an episode's subtitles took longer than playback start could wait. The fetch goes on (see
    /// <see cref="EnsureAsync"/>), so the next start has them: it used to be cut off and then not tried again for
    /// <see cref="FailedFor"/>, and every retry in that time started without subtitles (production, 2026-12-15).
    /// </summary>
    public void TooSlow(string strmPath)
        => _logger.LogWarning("Siguiendo: subtitles for {Episode} took over {Seconds} s; it starts without them, and they're still being fetched for the next start", strmPath, StartBudget.TotalSeconds);

    /// <summary>
    /// Makes sure the episode at <paramref name="strmPath"/> has its subtitle files beside it. Never throws for a portal
    /// or file problem. <paramref name="cancellationToken"/> only ends the wait: the fetch itself runs to its end, once
    /// at a time per episode, so a caller that gives up still leaves the files for the next one.
    /// </summary>
    public Task EnsureAsync(string strmPath, CancellationToken cancellationToken)
        => _flights.RunAsync(strmPath, async () =>
        {
            await FetchAsync(strmPath).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary><see cref="EnsureAsync"/> without waiting, for a page being opened. Never throws.</summary>
    public void EnsureInBackground(string strmPath)
        => _ = Task.Run(async () =>
        {
            try
            {
                await EnsureAsync(strmPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug("Siguiendo: subtitles for {Episode} not fetched ahead ({Reason})", strmPath, ex.Message);
            }
        });

    private async Task FetchAsync(string strmPath)
    {
        var cancellationToken = CancellationToken.None;
        // Only the plugin's own .strm files: anything else in the folder could be a whole video file.
        var now = DateTime.UtcNow;
        if (!strmPath.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            || (_checked.TryGetValue(strmPath, out var at) && now - at < CheckedFor)
            || (_failed.TryGetValue(strmPath, out var failedAt) && now - failedAt < FailedFor))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(strmPath)!;
            var stem = Path.GetFileNameWithoutExtension(strmPath);
            if (HasSubtitles(dir, stem) || FollowFiles.ParseStrm(await File.ReadAllTextAsync(strmPath, cancellationToken).ConfigureAwait(false)) is not { } ids)
            {
                _checked[strmPath] = now;
                _failed.TryRemove(strmPath, out _);
                return;
            }

            // An episode kept on disk with what the portal said about it: its subtitle list is in the note, and the
            // file is read from disk, so the portal isn't asked.
            IReadOnlyList<SubtitleFile> listed;
            if (_vodCache?.Find(ids.ContentId) is { Container: not null } kept)
            {
                listed = kept.Subtitles;

                // Asked again in the background once the note is a day old; what it brings is for a later start
                // (this episode is looked at again when its check lapses).
                var services = _services.Get();
                _ = _vodCache.AskAgain(kept, ct => services.Portal.ResolveVodAsync(ids.ContentId, ids.SeriesId, ct));
            }
            else
            {
                var services = _services.Get();
                // A session another copy of the title just left with the proxy is used as is: one portal call a title.
                var stream = services.Proxy.FreshVod(ids.ContentId, ids.SeriesId);
                if (stream is null)
                {
                    using var asking = Portal.PortalMeter.Feature is null ? Portal.PortalMeter.As("prepare") : null;
                    stream = await services.Portal.ResolveVodAsync(ids.ContentId, ids.SeriesId, cancellationToken).ConfigureAwait(false);

                    // Jellyfin's re-probe of the .strm and then ffmpeg open it through the proxy next: no second portal
                    // call. Only a session just resolved is handed over: seeding an old one again would make it look new.
                    services.Proxy.SeedVod(ids.ContentId, ids.SeriesId, stream);
                    _vodCache?.Tell(ids.ContentId, stream);
                }

                listed = stream.Subtitles ?? Array.Empty<SubtitleFile>();
            }

            var local = await _files.LocalCopiesAsync(listed, cancellationToken).ConfigureAwait(false);
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in local)
            {
                if (FollowFiles.SubtitleFileName(stem, LanguageCodes.ToIso6392(file.Language) ?? file.Language, file.Format, taken) is { } name)
                {
                    File.Copy(file.Url, Path.Combine(dir, name), overwrite: true);
                }
            }

            if (taken.Count > 0)
            {
                Evict(_directoryService, dir);
                _logger.LogInformation("Siguiendo: {Count} subtitle files saved for {Episode}", taken.Count, strmPath);
            }

            if (taken.Count == 0 && listed.Count > 0)
            {
                // Listed but none could be downloaded (a slow or failing subtitle server): tried again after FailedFor,
                // not settled as an episode without subtitles for CheckedFor.
                _failed[strmPath] = DateTime.UtcNow;
                _logger.LogWarning("Siguiendo: no subtitles for {Episode} this time (none of the {Count} listed could be downloaded)", strmPath, listed.Count);
                return;
            }

            _checked[strmPath] = now;
            _failed.TryRemove(strmPath, out _);
        }
        catch (Exception ex) when (ex is PortalException or IOException or UnauthorizedAccessException or HttpRequestException
            || ex is OperationCanceledException)
        {
            // Not remembered as checked: a playback after FailedFor tries again. The episode still plays, without subtitles.
            _failed[strmPath] = DateTime.UtcNow;
            _logger.LogWarning("Siguiendo: no subtitles for {Episode} this time ({Reason})", strmPath, ex.Message);
        }
    }

    private static bool HasSubtitles(string dir, string stem)
        => Directory.Exists(dir) && Directory.EnumerateFiles(dir, stem + ".*")
            .Any(f => Path.GetExtension(f) is ".srt" or ".vtt" or ".ass" or ".ssa");

    /// <summary>Drops <paramref name="dir"/> and everything under it from a <see cref="DirectoryService"/>'s caches.</summary>
    /// <summary>Whether the episode's subtitles were looked for and settled lately (found beside it, or fetched): not unchecked, not failed.</summary>
    public bool Settled(string strmPath)
        => _checked.TryGetValue(strmPath, out var at) && DateTime.UtcNow - at < CheckedFor && !_failed.ContainsKey(strmPath);

    /// <summary>Makes Jellyfin list the folder again: files were just written into it.</summary>
    public void Forget(string dir) => Evict(_directoryService, dir);

    internal static void Evict(IDirectoryService directoryService, string dir)
    {
        var prefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var name in CacheFields)
        {
            if (directoryService.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(directoryService) is IDictionary cache)
            {
                foreach (var key in cache.Keys.OfType<string>().Where(k => k == dir || k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    cache.Remove(key);
                }
            }
        }
    }
}
