using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Portal;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Writes one portal show into a library folder the plugin owns: its metadata, every season's episodes, TMDB art, and
/// the bookkeeping in a <see cref="FollowStore"/>. Shared by the hidden "Siguiendo" library (<see cref="FollowSyncTask"/>)
/// and the visible "Novedades" ones (<see cref="Recent.RecentSyncTask"/>).
/// </summary>
public sealed class ShowMirror
{
    /// <summary>How often a mirrored show's episode list is refetched from the portal (new episodes, new seasons).</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(12);

    /// <summary>
    /// Bumped when what the files hold changes. "2": tvshow.nfo carries a Custom id and the hidden tag (0.1.1.6). "4":
    /// shows are named by their Latin American title (1.2.2.0).
    /// </summary>
    private const string FilesFormat = "4";

    private readonly RuntimeStore _runtimes;
    private readonly ILogger _logger;
    private readonly string _label;
    private readonly TimeSpan _refresh;

    // Shows already built by this instance: one sync writes a show into several libraries (Novedades and categories
    // overlap) with one fetch. An instance lives for one sync run, so nothing here goes stale.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (MirrorShow Show, IReadOnlyList<string> SeasonIds, IReadOnlyList<int> EmptySeasons)> _built = new(StringComparer.Ordinal);

    /// <summary>
    /// How long a show whose listing fingerprint (<see cref="Signal"/>) hasn't changed is trusted without fetching it
    /// again: a weekly safety refetch catches what the fingerprint can't show (an episode replaced, a season added to a
    /// show the row names by another season).
    /// </summary>
    public static readonly TimeSpan SignalTrust = TimeSpan.FromDays(7);

    /// <summary>How many shows are fetched from the portal at once (each fetch is several calls in a row).</summary>
    public const int FetchConcurrency = 3;

    /// <summary>
    /// A season's fingerprint from a portal listing or search item: its episodes uploaded, the episodes it'll have, and
    /// when it last changed (<c>updateCount</c>, <c>volumnCount</c>, <c>updateTime</c> -- measured 2026-12-06 on the
    /// listing and search answers). Null when the item carries none of them.
    /// </summary>
    public static string? Signal(JsonObject item)
    {
        var uploaded = PortalJson.Str(item["updateCount"]);
        var total = PortalJson.Str(item["volumnCount"]);
        var changed = PortalJson.Str(item["updateTime"]);
        return uploaded is null && total is null && changed is null ? null : $"{PortalJson.Str(item["contentId"])}|{uploaded}|{total}|{changed}";
    }

    /// <summary>
    /// Whether a show must be fetched from the portal this run: never written, written under another stamp, its folder
    /// gone, or older than the refresh interval -- unless the listing's fingerprint is the one it was fetched with and
    /// that was less than <see cref="SignalTrust"/> ago.
    /// </summary>
    public bool IsDue(FollowStore store, string root, string showId, string stamp, string? signal)
    {
        var known = store.Get(showId);
        if (known is null || known.Stamp != stamp || !Directory.Exists(Path.Combine(root, known.Folder)))
        {
            return true;
        }

        var age = DateTime.UtcNow - known.RefreshedUtc;
        return age >= _refresh && !(signal is not null && known.Signal == signal && age < SignalTrust);
    }

    /// <summary>
    /// Fetches the shows from the portal a few at a time (<see cref="FetchConcurrency"/>) ahead of writing them, which
    /// happens one by one: the fetch -- a detail call and one call per season -- is what took the nightly sync tens of
    /// minutes when done in a row. A show that fails here is tried again, and logged, when it's written.
    /// </summary>
    public async Task PrefetchAsync(PortalitoServices services, IEnumerable<string> showIds, CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(FetchConcurrency);
        await Task.WhenAll(showIds.Distinct(StringComparer.Ordinal).Where(id => !_built.ContainsKey(id)).Select(async id =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _built[id] = await BuildAsync(services, id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PortalException or IOException or HttpRequestException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Left for MirrorAsync, which fetches it again and logs why it couldn't.
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <param name="label">How the log names the library ("Siguiendo", "Novedades").</param>
    /// <param name="refresh">How old a show's files may get before its episodes are refetched; <see cref="RefreshEvery"/> by default.</param>
    public ShowMirror(RuntimeStore runtimes, ILogger logger, string label, TimeSpan? refresh = null)
    {
        _runtimes = runtimes;
        _logger = logger;
        _label = label;
        _refresh = refresh ?? RefreshEvery;
    }

    /// <summary>
    /// What the files of a show depend on besides the portal's data: the file format and how the .strm URLs are signed
    /// (secret and base URL). A show written under another stamp is rewritten on the next run, not up to
    /// <see cref="RefreshEvery"/> later -- with a new signing secret or address every old .strm would fail until then.
    /// </summary>
    public static string FilesStamp(PortalitoServices services)
        => FilesFormat + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(services.Signer.PlayUrl("stamp", string.Empty))))[..16];

    /// <summary>A show's seasons, lowest number first (the first one's contentId is the show's id); just the given one when the portal lists none.</summary>
    public static async Task<IReadOnlyList<(string ContentId, int? Number)>> SeasonsAsync(PortalitoServices services, string contentId, CancellationToken cancellationToken)
    {
        var detail = (await services.Portal.DetailAsync(contentId, type: "0", cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        return SeasonsOf(detail["assetData"] as JsonObject ?? detail, contentId);
    }

    /// <summary>The seasons a detail answer lists (see <see cref="SeasonsAsync"/>), from an answer already in hand.</summary>
    private static IReadOnlyList<(string ContentId, int? Number)> SeasonsOf(JsonObject asset, string contentId)
    {
        var seasons = PortalJson.Objects(asset["sameSeasonSeriesList"])
            .Select(s => (ContentId: PortalJson.Str(s["contentId"]), Number: PortalJson.Int(s["seasonNumber"])))
            .Where(s => VodItemId.IsSafePart(s.ContentId))
            .Select(s => (ContentId: s.ContentId!, s.Number))
            .DistinctBy(s => s.ContentId)
            .OrderBy(s => s.Number ?? int.MaxValue)
            .ThenBy(s => s.ContentId, StringComparer.Ordinal)
            .ToList();
        return seasons.Count > 0 ? seasons : new[] { (contentId, (int?)null) };
    }

    /// <summary>
    /// Writes (or refreshes) one show's files under <paramref name="root"/>; returns whether any file changed. A show
    /// written under the same <paramref name="stamp"/> less than <see cref="RefreshEvery"/> ago is left alone.
    /// <paramref name="adjust"/> may change the show before it's written (the Novedades libraries date it).
    /// </summary>
    public async Task<bool> MirrorAsync(
        PortalitoServices services,
        FollowWriter writer,
        FollowStore store,
        string root,
        string showId,
        string stamp,
        Func<MirrorShow, MirrorShow>? adjust,
        CancellationToken cancellationToken,
        Func<MirrorShow, CancellationToken, Task<MirrorShow>>? art = null,
        string? signal = null)
    {
        var known = store.Get(showId);
        if (!IsDue(store, root, showId, stamp, signal))
        {
            return false;
        }

        try
        {
            if (!_built.TryGetValue(showId, out var built))
            {
                _built[showId] = built = await BuildAsync(services, showId, cancellationToken).ConfigureAwait(false);
            }

            var (show, seasonIds, emptySeasons) = built;
            if (show.Episodes.Count == 0)
            {
                _logger.LogWarning("{Label}: the portal lists no episodes for {Show} right now; leaving it as it was", _label, show.Name);
                return false;
            }

            // A season that has episodes on disk but none in this answer is a portal glitch far more often than a removal:
            // writing it would delete that season's files, and the next scan its episodes (and their place in Next Up).
            if (known is not null && emptySeasons.FirstOrDefault(n => SeasonHasFiles(root, known.Folder, n)) is var lost and > 0)
            {
                _logger.LogWarning("{Label}: the portal lists no episodes for season {Season} of {Show} right now; leaving the show as it was", _label, lost, show.Name);
                return false;
            }

            show = adjust?.Invoke(show) ?? show;
            if (art is not null)
            {
                show = await art(show, cancellationToken).ConfigureAwait(false);
            }

            var changed = await writer.WriteAsync(show, services.Signer.PlayUrl, known?.Folder, cancellationToken).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            store.Set(new FollowedShow(showId, show.Name, FollowFiles.ShowFolder(show.Name, showId), seasonIds, known?.AddedUtc ?? now, now, stamp, signal));
            if (known is null)
            {
                _logger.LogInformation("{Label}: now mirroring {Show} ({Episodes} episodes)", _label, show.Name, show.Episodes.Count);
            }

            return changed;
        }
        catch (Exception ex) when (ex is PortalException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "{Label}: couldn't mirror show {Show}; trying again on the next run", _label, known?.Name ?? showId);
            return false;
        }
    }

    private static bool SeasonHasFiles(string root, string folder, int season)
    {
        var dir = Path.Combine(root, folder, FollowFiles.SeasonFolder(season));
        return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.strm").Any();
    }

    /// <summary>
    /// A show as the library files describe it: its metadata from the first season, and every season's episodes; plus the
    /// numbers of the seasons the portal listed with no episodes.
    /// </summary>
    private async Task<(MirrorShow Show, IReadOnlyList<string> SeasonIds, IReadOnlyList<int> EmptySeasons)> BuildAsync(PortalitoServices services, string showId, CancellationToken cancellationToken)
    {
        var detail = (await services.Portal.DetailAsync(showId, type: "0", cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var asset = detail["assetData"] as JsonObject ?? detail;
        var seasons = SeasonsOf(asset, showId); // the same detail answer: no second call for it
        var name = SeasonGrouping.StripSeasonForDisplay(PortalJson.NonBlank(asset["name"]) ?? showId);
        if (name.Length == 0)
        {
            name = showId;
        }

        var poster = PortalJson.PosterUrl(asset);
        string? tmdbPoster = null;
        var plot = PortalJson.NonBlank(asset["description"]);
        var year = PortalJson.Year(asset["releaseTime"]);
        var artwork = TmdbArtwork.None;
        int? tmdbId = null;
        string? shownName = null;
        if (services.Tmdb is { } tmdb)
        {
            // TMDB fills what the portal leaves blank, and gives the show the landscape art and episode stills a local
            // library's series has. Looked up for every show (both calls are cached).
            var alias = PortalJson.NonBlank(asset["alias"]) is { } a ? SeasonGrouping.StripSeasonForDisplay(a) : null;
            try
            {
                if (await tmdb.LookupAsync(new TitleQuery(name, alias, year, IsSeries: true, PortalJson.ImdbId(asset["keyWords"])), cancellationToken).ConfigureAwait(false) is { } info)
                {
                    tmdbPoster = info.PosterUrl;
                    poster ??= info.PosterUrl;
                    plot ??= info.Overview;
                    tmdbId = info.Id;
                    if (info.Id is { } id)
                    {
                        artwork = await tmdb.ArtworkAsync(id, cancellationToken).ConfigureAwait(false);
                        var portuguese = TmdbClient.NeedsPortuguese(name, info) ? await tmdb.TryPortugueseTitleAsync(id, true, cancellationToken).ConfigureAwait(false) : null;
                        var latin = TmdbClient.LatinTitle(name, info, portuguese);
                        shownName = latin == name ? null : latin;
                    }
                }
            }
            catch (Exception ex) when (IsTmdbFailure(ex, cancellationToken))
            {
                _logger.LogDebug("{Label}: no TMDB fallback for {Show} ({Reason})", _label, name, ex.Message);
            }
        }

        // The TitleNames setting wins over TMDB's name.
        shownName = LatinNames.Override(LatinNames.CurrentOverrides(), name) ?? shownName;
        var backdrop = artwork.BackdropUrl ?? PortalJson.BackdropUrl(asset);

        var episodes = new List<MirrorEpisode>();
        var emptySeasons = new List<int>();
        var taken = new HashSet<(int, int)>();
        foreach (var (seasonId, _) in seasons)
        {
            var listing = await services.Portal.SeasonAsync(seasonId, cancellationToken).ConfigureAwait(false);
            if (listing.Episodes.Count == 0)
            {
                emptySeasons.Add(listing.SeasonNumber);
            }

            var tmdbSeason = TmdbSeason.None;
            if (tmdbId is { } tvId && listing.Episodes.Count > 0 && services.Tmdb is { } client)
            {
                try
                {
                    tmdbSeason = await client.SeasonAsync(tvId, listing.SeasonNumber, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTmdbFailure(ex, cancellationToken))
                {
                    _logger.LogDebug("{Label}: no TMDB stills for {Show} season {Season} ({Reason})", _label, name, listing.SeasonNumber, ex.Message);
                }
            }

            for (var i = 0; i < listing.Episodes.Count; i++)
            {
                var e = listing.Episodes[i];
                var episodeId = PortalJson.Str(e["contentId"]);
                var number = PortalJson.Int(e["seriesNumber"]) is > 0 and var n ? n : i + 1;
                if (!VodItemId.IsSafePart(episodeId) || !taken.Add((listing.SeasonNumber, number)))
                {
                    continue;
                }

                long? runtime = _runtimes.TryGet(episodeId!, out var knownRuntime) ? knownRuntime.Ticks : RuntimeStore.ParseDuration(PortalJson.Str(e["duration"]));
                DateTime? aired = PortalJson.Str(e["releaseTime"]) is { } released && DateTime.TryParse(released, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
                episodes.Add(new MirrorEpisode(
                    seasonId,
                    episodeId!,
                    listing.SeasonNumber,
                    number,
                    FollowFiles.EpisodeTitle(PortalJson.Str(e["name"]), listing.ShowName ?? name, number),
                    PortalJson.NonBlank(e["description"]),
                    runtime,
                    PortalJson.PosterUrl(e) ?? FollowFiles.StillFor(number, listing.Episodes.Count, tmdbSeason.EpisodeCount, tmdbSeason.Stills),
                    aired));
            }
        }

        var genres = PortalJson.CommaList(asset["tags"]).Select(GenreLabels.ToSpanish).ToList();
        var show = new MirrorShow(showId, name, episodes, plot, year, genres, poster, backdrop, artwork.ThumbUrl ?? backdrop, artwork.LogoUrl, TmdbId: tmdbId, TmdbPosterUrl: tmdbPoster, ShownName: shownName);
        return (show, seasons.Select(s => s.ContentId).ToList(), emptySeasons);
    }

    /// <summary>A TMDB failure the sync carries on through without art (never the sync's own cancellation).</summary>
    private static bool IsTmdbFailure(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>
    /// An image for a library folder: from the images kept on disk (<see cref="ImageStore"/>) when it was downloaded
    /// before, for this or any other folder; else through the plugin's proxy (the portal CDN needs its headers). Null
    /// when it answers an error.
    /// </summary>
    public static Task<byte[]?> DownloadAsync(PortalitoServices services, string url, CancellationToken cancellationToken)
        => ImageStore.Shared is { } store
            ? store.GetAsync(url, ct => FetchAsync(services, url, ct), cancellationToken)
            : FetchAsync(services, url, cancellationToken);

    private static async Task<byte[]?> FetchAsync(PortalitoServices services, string url, CancellationToken cancellationToken)
    {
        using var response = await services.Proxy.OpenImageAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false) : null;
    }
}
