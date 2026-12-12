using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Gets a "Siguiendo" episode ready to play before anyone presses play: its subtitle files saved beside the .strm
/// (<see cref="FollowSubtitles"/>) and the .strm probed, which Jellyfin otherwise only does in the playback-info call.
/// Clients pick the audio and subtitle tracks from the episode they already hold, before that call: an episode never
/// played has none, so it started with the default audio and no subtitles, and only a second start got the user's
/// languages (production, 2026-10-20). Used ahead of time by the sync (<see cref="FollowSyncTask"/>) and when an
/// episode's page is opened (<see cref="FollowPlaybackFilter"/>).
/// </summary>
public sealed class EpisodePreparer
{
    private readonly FollowSubtitles _subtitles;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<EpisodePreparer> _logger;

    // Clients fetch an episode several times as its page opens: one preparation each, shared.
    private readonly SingleFlight _flights = new();

    private readonly Channels.TrackStore? _tracks;
    private readonly MediaBrowser.Controller.Persistence.IMediaStreamRepository? _streams;

    public EpisodePreparer(FollowSubtitles subtitles, IFileSystem fileSystem, ILogger<EpisodePreparer> logger, Channels.TrackStore? tracks = null, MediaBrowser.Controller.Persistence.IMediaStreamRepository? streams = null)
    {
        _tracks = tracks;
        _streams = streams;
        _subtitles = subtitles;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>Whether a library episode is one of our .strm files that hasn't been probed yet (no audio track known).</summary>
    public static bool NeedsPreparing(string? path, IEnumerable<MediaStream> streams)
        => path is not null && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
            && !streams.Any(s => s.Type == MediaStreamType.Audio);

    /// <summary>
    /// Prepares <paramref name="episode"/> unless it's ready; returns whether it is ready afterwards. The preparation
    /// isn't cancelled by <paramref name="cancellationToken"/>, only the wait for it: a caller that gives up leaves it
    /// running, so the episode is ready by the next request. Never throws for a portal or probe problem.
    /// </summary>
    public async Task<bool> PrepareAsync(BaseItem episode, CancellationToken cancellationToken)
        => !NeedsPreparing(episode.Path, episode.GetMediaStreams())
            || await _flights.RunAsync(episode.Id.ToString("N"), () => RunAsync(episode), cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// <see cref="PrepareAsync(BaseItem, CancellationToken)"/>, waiting <paramref name="atMost"/>: a preparation that
    /// a silent CDN holds up is given up on (null) -- it goes on by itself -- so a task reading many titles can't hang
    /// on one. A caller that gets null should stop reading for now: starting the next title would only add another
    /// reading to a CDN that isn't answering.
    /// </summary>
    public async Task<bool?> PrepareAsync(BaseItem episode, TimeSpan atMost, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(atMost);
        try
        {
            return await PrepareAsync(episode, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Siguiendo: getting {Episode} ready took over {Seconds:0} s; left to finish by itself", episode.Path, atMost.TotalSeconds);
            return null;
        }
    }

    /// <summary>
    /// Gives the copy the tracks kept for its title (<see cref="Channels.TrackStore.LibraryFor"/>): the streams as
    /// Jellyfin saved them for another copy, its runtime, bitrate and picture size. False when nothing is kept or it
    /// couldn't be written -- the copy is then read as before.
    /// </summary>
    /// <summary>
    /// Keeps what Jellyfin has read of this copy, for the title's other copies (a start reads a copy's tracks itself,
    /// outside <see cref="PrepareAsync(BaseItem, CancellationToken)"/>): when nothing is kept for the title, what is
    /// kept is old, or its tracks are no longer these. Nothing while the copy has no tracks or runtime yet, or its
    /// subtitles weren't settled (a slow portal): a record without them would be handed to every other copy.
    /// </summary>
    public void Keep(BaseItem episode)
    {
        try
        {
            var streams = episode.GetMediaStreams();
            if (_tracks is not null && episode.Path is { } path && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)
                && !NeedsPreparing(path, streams) && PlaybackWarmUp.PortalIds(episode, mirrored: true) is { } ids
                && episode.RunTimeTicks is > 0 && _subtitles.Settled(path) && _tracks.LibraryIsStale(ids.ContentId, streams))
            {
                _tracks.SetLibrary(ids.ContentId, path, streams, episode.RunTimeTicks, episode.TotalBitrate);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Siguiendo: couldn't keep the tracks of {Episode} ({Reason})", episode.Path, ex.Message);
        }
    }

    private async Task<bool> FillFromKeptAsync(BaseItem episode, string contentId)
    {
        if (_tracks is null || _streams is null)
        {
            return false;
        }

        try
        {
            if (_tracks.LibraryFor(contentId, episode.Path) is not { } kept)
            {
                return false;
            }

            // Its subtitle files were just written beside it: Jellyfin must list the folder again to see them.
            if (kept.Streams.Any(s => s.IsExternal) && Path.GetDirectoryName(episode.Path) is { } dir)
            {
                _subtitles.Forget(dir);
            }

            _streams.SaveMediaStreams(episode.Id, kept.Streams, CancellationToken.None);
            var video = kept.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            episode.RunTimeTicks = kept.RunTimeTicks ?? episode.RunTimeTicks;
            episode.TotalBitrate = kept.Bitrate ?? episode.TotalBitrate;
            episode.Width = video?.Width ?? episode.Width;
            episode.Height = video?.Height ?? episode.Height;
            await episode.UpdateToRepositoryAsync(MediaBrowser.Controller.Library.ItemUpdateType.MetadataImport, CancellationToken.None).ConfigureAwait(false);
            return !NeedsPreparing(episode.Path, episode.GetMediaStreams());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug("Siguiendo: couldn't fill {Episode} in from the tracks kept ({Reason}); it is read", episode.Path, ex.Message);
            return false;
        }
    }

    private async Task<bool> RunAsync(BaseItem episode)
    {
        // The title's tracks as another copy had them read (or this one, before its folder was written anew): filled
        // in from disk, with no portal call and nothing read from the CDN.
        var ids = PlaybackWarmUp.PortalIds(episode, mirrored: true);
        if (ids is not null && await FillFromKeptAsync(episode, ids.Value.ContentId).ConfigureAwait(false))
        {
            return true;
        }

        await _subtitles.EnsureAsync(episode.Path, CancellationToken.None).ConfigureAwait(false);
        try
        {
            // What Jellyfin does to a .strm at playback (MediaSourceManager.GetPlaybackMediaSources); a fresh directory
            // service, so it sees the subtitle files just written.
            await episode.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(_fileSystem)) { EnableRemoteContentProbe = true, MetadataRefreshMode = MetadataRefreshMode.FullRefresh },
                CancellationToken.None).ConfigureAwait(false);
            var streams = episode.GetMediaStreams();
            if (NeedsPreparing(episode.Path, streams))
            {
                return false;
            }

            Keep(episode);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // It still plays as before, getting its tracks at the first start; the next sync or page open tries again.
            _logger.LogWarning("Siguiendo: couldn't get {Episode} ready ahead of playback ({Reason})", episode.Path, ex.Message);
            return false;
        }
    }
}
