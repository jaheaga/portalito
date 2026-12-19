using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Collage;
using Jellyfin.Plugin.Portalito.Live;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using Jellyfin.Plugin.Portalito.Xtream;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Channels;

/// <summary>
/// The portal as a Jellyfin channel. The root holds two folders: "Descubrir" (Portalito's own full, paginated catalog) and
/// "TV en vivo" (the live channels). Playback goes through the plugin's own signed proxy URLs.
/// </summary>
public sealed class PortalitoVodChannel : IChannel, IRequiresMediaInfoCallback, IHasCacheKey
{
    /// <summary>Portal page size; also the channel's <c>MaxPageSize</c> so a Jellyfin window spans at most two portal pages.</summary>
    internal const int PageSize = 30;

    // program types the reference client treats as "a series of episodes"; anything else plays directly as a movie.
    private static readonly HashSet<string> SeriesTypes = new(StringComparer.OrdinalIgnoreCase) { "teleplay", "series", "variety" };

    // A "Destacado" row built from a TMDB list: VodItemId.Row(DiscoveryBrowser.RowKey(label), TmdbRowMode).
    private const string TmdbRowMode = "tmdb";

    /// <summary>How long a title's probe may run in all before it is given up (it carries on past <see cref="ProbeWait"/>).</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// ffmpeg's analysis window for a probed mp4 title: its index (moov) lists every track up front, so ffmpeg needn't
    /// read Jellyfin's 200 s default before writing the first segment.
    /// </summary>
    internal const int ProbedAnalyzeDurationMs = 3_000;

    /// <summary>
    /// ffmpeg's analysis window for a probed title, or null to keep Jellyfin's 200 s default (no tracks probed). An mp4
    /// gets <see cref="ProbedAnalyzeDurationMs"/>. Anything else (TS) gets the probe's own window: a TS track is only found
    /// once its packets turn up, and Jellyfin maps the tracks the probe saw by index, so ffmpeg reads just as far as the
    /// probe did -- the 200 s default cost a TS title 8.9 s before its first segment (measured locally 2026-12-07).
    /// </summary>
    internal static int? AnalysisWindowMs(string? container, ProbedTracks tracks)
        => tracks.Streams.Count == 0 ? null
            : container is "mp4" or "m4v" or "mov" ? ProbedAnalyzeDurationMs
            : JellyfinVodTrackProbe.ProbeAnalyzeDurationMs;

    /// <summary>The longest a playback start waits for the title's subtitle files; the rest finish in the background.</summary>
    internal static readonly TimeSpan SubtitleWait = TimeSpan.FromSeconds(3);

    // Playback starts this slow are logged with each stage's time, to tell a slow portal from a slow CDN.
    private static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(5);

    // Probes still running, one per title, so a start that stopped waiting and the next one share the same probe.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<ProbedTracks?>>> _probing = new(StringComparer.Ordinal);

    // The IPTV tab's root thumbnail is a nicety, so building it (one Xtream live-list fetch on a cold cache, plus a
    // collage render on first open) must never hold the channel's root listing open: past this it just shows no
    // thumbnail this time, and a warm cache makes the next open instant.
    private static readonly TimeSpan RootCollageTimeout = TimeSpan.FromSeconds(4);

    // How long one TV IPTV listing may spend backfilling missing channel logos from the community set. The first cold
    // open fetches the community database (then every lookup is an in-memory hit); past this, channels not yet resolved
    // get a name tile and are retried on a later open, so a slow source never holds the listing open indefinitely.
    private static readonly TimeSpan LogoResolveBudget = TimeSpan.FromSeconds(8);

    /// <summary>How long one listing may spend filling blanks from TMDB.</summary>
    internal static readonly TimeSpan TmdbBudget = TimeSpan.FromSeconds(5);

    internal const int TmdbConcurrency = 8;

    private readonly IPortalitoServicesProvider _services;
    private readonly IVodTrackProbe _probe;
    private readonly Cache.VodCacheStore? _vodCache;
    private readonly SubtitleFileCache _subtitles;
    private readonly CollageService _collages;
    private readonly ILogger<PortalitoVodChannel> _logger;
    private readonly RuntimeStore _runtimes;
    private readonly ShowIndex _shows;
    private readonly ChannelLogoStore _channelLogos;
    private readonly CommunityLogoResolver? _logoResolver;
    private readonly ILibraryManager? _library;

    // A title's tracks never change, so each is probed once; only the first playback of a title pays for it.
    private readonly TrackStore _probed;

    // A live category's first channel logos, for its collage thumbnail.
    private readonly TtlCache<IReadOnlyList<CollageImage>> _liveLogos = new(TimeProvider.System, TimeSpan.FromHours(24), capacity: 200);

    // Portal calls for collage candidates, across every listing at once: opening the root plans all four catalogs'
    // genres plus every live category, and the portal has returned incomplete listings under bursts (2026-09-21).
    private readonly SemaphoreSlim _thumbnailFetches = new(6);

    // Collage renders (four poster downloads each), across every listing at once.
    private readonly SemaphoreSlim _collageRenders = new(4);

    private readonly LatinNames _latinNames;

    /// <param name="runtimes">Known title runtimes (see <see cref="RuntimeStore"/>); in-memory only when not given.</param>
    /// <param name="library">Jellyfin's library, to give a playing item its runtime right away; optional (tests).</param>
    /// <param name="shows">The name-keyed show ids (see <see cref="ShowIndex"/>); in-memory only when not given.</param>
    /// <param name="channelLogos">The durable TV IPTV channel-logo backfill map; in-memory only when not given.</param>
    /// <param name="logoResolver">Looks up a missing channel logo in a community set; off (no backfill) when not given.</param>
    /// <param name="latinNames">The kept Latin American names (see <see cref="LatinNames"/>); in-memory only when not given.</param>
    public PortalitoVodChannel(
        IPortalitoServicesProvider services,
        IVodTrackProbe probe,
        SubtitleFileCache subtitles,
        CollageService collages,
        ILogger<PortalitoVodChannel> logger,
        RuntimeStore? runtimes = null,
        ILibraryManager? library = null,
        ShowIndex? shows = null,
        ChannelLogoStore? channelLogos = null,
        CommunityLogoResolver? logoResolver = null,
        LatinNames? latinNames = null,
        Cache.VodCacheStore? vodCache = null,
        TrackStore? tracks = null)
    {
        _probed = tracks ?? new TrackStore(null);
        _vodCache = vodCache;
        _latinNames = latinNames ?? new LatinNames(null);
        _runtimes = runtimes ?? new RuntimeStore(null);
        _shows = shows ?? new ShowIndex(null);
        _channelLogos = channelLogos ?? new ChannelLogoStore(null);
        _logoResolver = logoResolver;
        _library = library;
        _services = services;
        _probe = probe;
        _subtitles = subtitles;
        _collages = collages;
        _logger = logger;
    }

    /// <summary>
    /// How long a playback start waits for a title's first probe: past it the title starts without its track list (ffmpeg
    /// takes the default audio) while the probe finishes in the background, so the next start has the tracks. Settable
    /// for tests.
    /// </summary>
    internal TimeSpan ProbeWait { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>The channel's name, which Jellyfin derives its channel id from (see <see cref="FeaturedSortFilter"/>).</summary>
    internal const string ChannelName = "Portalito VOD";

    public string Name => ChannelName;

    /// <summary>
    /// Part of the file name Jellyfin caches each folder listing under (for 3 hours, alongside <see cref="DataVersion"/>).
    /// It changes whenever the configuration does, so saving a setting -- the Destacado rows, the catalogs, the TMDB key --
    /// shows up in the very next listing. Measured 2026-09-30: without it, changed rows stayed hidden behind the cached
    /// listing. See <see cref="PortalitoRuntime.CacheStamp"/> for why it isn't a hash of the configuration.
    /// </summary>
    public string? GetCacheKey(string? userId) => _services.CacheStamp();

    public string Description => "Movies and series from a configurable IPTV portal.";

    /// <summary>
    /// Jellyfin persists channel item listings keyed by (channel, folder, DataVersion), with its own further
    /// server-side cache on top (Jellyfin.LiveTv/Channels/ChannelManager.cs). Bucketing by UTC day forces at
    /// least a daily re-fetch without a manual bump each time; bump the prefix for any change to the id scheme,
    /// the mapping, or the shelf/catalog-fetch logic -- including a per-item field, not just the folder tree
    /// shape (confirmed live repeatedly 2026-09-21/23: neither redeploying code nor restarting Jellyfin changes
    /// what a folder already cached under today's key serves; only the key itself changing does).
    /// "v10" -> "v11" (2026-09-23): replaced the TMDB/AniList "Descubrir" layer (picked titles that often weren't
    /// even in Portalito) with Portalito's own full catalog via <c>v3/filterByContent</c> (see <see cref="DiscoverCatalogFoldersAsync"/>),
    /// and added real metadata (overview, year, rating, genres, cast) to every item from fields the portal already
    /// sends but were previously ignored.
    /// "v11" -> "v11b" (2026-09-23): a show's season folders were reusing the native <c>ser:</c> id for the same
    /// content id, so Jellyfin served the native shelf's already-persisted raw title/no-IndexNumber for that GUID
    /// instead of this listing's "Temporada N"/IndexNumber (see <see cref="VodItemKind.ShowSeason"/>); "v11a" was a
    /// throwaway diagnostic-only bump used to confirm the raw <c>sameSeasonSeriesList</c> shape before landing the fix.
    /// "v11b" -> "v12" (2026-09-23): posters now go through the plugin's own image proxy (<see cref="ProxyUrlSigner.ImageUrl"/>)
    /// instead of hotlinking Portalito's CDN directly (its non-standard <c>image/jpg</c> Content-Type broke every poster
    /// in Jellyfin's own image cache/converter), and catalog/genre/year folders now carry a representative thumbnail
    /// where a native shelf or filtered listing previously left them blank.
    /// "v12" -> "v13" (2026-09-23): a show's season folders (<see cref="ShowSeasonsAsync"/>) were tagged
    /// <c>ChannelFolderType.Series</c> instead of <c>.Season</c> -- a Series folder nested directly inside the show's
    /// own Series folder confused Jellyfin's own SeriesMetadataService, which synthesized a bogus "Season Unknown"
    /// (confirmed live: a real episode's <c>SeasonId</c> came back null) and, at least once, crashed
    /// <c>ChannelManager.GetChannelItemsInternal</c> with a NullReferenceException. Reported by the owner as
    /// "series don't play" -- episodes listed fine but playback failed. Bumping alone does not repair a BaseItem
    /// Jellyfin already corrupted under the old FolderType; those still need cleaning up (see PROGRESS.md).
    /// "v13" -> "v14" (2026-09-23): the root no longer lists the native portal shelves (10 items each, a hard portal
    /// cap); it is just "Descubrir" plus a new "TV en vivo" folder of live channels.
    /// "v14" -> "v15" (2026-09-23): "TV en vivo" lists the portal's own live categories (by country, by theme)
    /// instead of one flat list of 800+ channels.
    /// "v15" -> "v16" (2026-09-24): "Por año" folders list the whole year (paged), not only its newest 200.
    /// "v16" -> "v17" (2026-09-24): Descubrir listings fill blank synopses/missing posters from TMDB when a key is set.
    /// "v17" -> "v18" (2026-09-24): every folder (root, catalogs, genres, years, live categories) gets a collage
    /// thumbnail of its own titles/channel logos with its name (see <see cref="CollageRenderer"/>).
    /// "v18" -> "v19" (2026-09-24): collages picked most-specific-first so siblings and parents stop repeating the
    /// same newest titles (see <see cref="CollagePlanner"/>).
    /// "v19" -> "v20" (2026-09-24): folder images are rendered collage files, not URLs -- Jellyfin's folder image
    /// provider was replacing downloaded collages with a single child's poster (see <see cref="CollageService"/>).
    /// "v20" -> "v21" (2026-09-24): collages pick by show, not poster URL, so a series' seasons ("The Simpsons" in
    /// every 1990s year) count once (see <see cref="CollageImage"/>).
    /// "v21" -> "v22" (2026-09-28): a new "Destacado" root of curated rows (Estrenos, Mejor valoradas) leads the tree.
    /// "v22" -> "v23" (2026-09-30): "Destacado" rows can come from TMDB lists (the FeaturedRows setting), reconciled
    /// with the portal (see <see cref="DiscoveryBrowser"/>).
    /// "v23" -> "v24" (2026-10-01): movies and episodes carry their runtime once known, and episodes their season and
    /// show name -- what Jellyfin needs to keep playback positions (Continue Watching) and order episodes.
    /// "v24" -> "v25" (2026-10-01): TMDB Destacado rows are identified by their label, not their position (see
    /// <see cref="DiscoveryBrowser.RowKey"/>).
    /// "v25" -> "v26" (2026-10-02): show folders are identified by their name (see <see cref="ShowIndex"/>), not by the
    /// season a listing happened to show first.
    /// "v26" -> "v27" (2026-10-02): TMDB Destacado rows rate their titles with TMDB's vote average, and every Destacado
    /// row writes its ratings onto the titles Jellyfin already saved -- the rows are ordered by rating (see
    /// <see cref="FeaturedSortFilter"/>).
    /// "v31" -> "v32" (2026-11-23): TV IPTV logo backfill now joins the community set's channel and logo lists and
    /// matches decorated channel names, and the backfilled logos feed the category collages -- so folder/item images change.
    /// "v30" -> "v31" (2026-11-23): TV IPTV category folders now show a 4-up logo collage (not one channel's logo), and
    /// channels without a panel logo get a backfilled community logo or a name tile -- both change per-folder/item images.
    /// "v29" -> "v30" (2026-11-20): an optional "TV IPTV" root tab lists the Xtream account's own live channels (new
    /// xliv/xlcat/xlch item ids), so the root and its folders change when the tab is enabled.
    /// "v28" -> "v29" (2026-11-12): Destacado rows can resolve to the IPTV (Xtream) source (new xmov/xshw/xssn/xepi
    /// item ids) when the playback source is IPTV or the portal is down, so a row's items change with the source.
    /// "v27" -> "v28" (2026-10-28): series folders carry their year ("One Piece (1999)" vs "One Piece (2023)") so a show
    /// and its remake/live-action adaptation are told apart in browse and global search (see <see cref="SeasonGrouping.WithYear"/>).
    /// </summary>
    // "v33" -> "v34" (2026-11-23): TV IPTV live-channel names are cleaned for display (country/quality/operator
    // moved into a "· AR HD" suffix; confusable glyphs and leetspeak fixed), so saved listings must re-render.
    // "v36" -> "v37" (2026-12-06): the TitleNames setting renames channel titles without a TMDB key too.
    public string DataVersion => $"v39:{DateTime.UtcNow:yyyyMMdd}:{_latinNames.Generation}";

    public string HomePageUrl => string.Empty;

    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <summary>Hides the channel until the plugin is configured, rather than offering a channel that only errors.</summary>
    public bool IsEnabledFor(string userId)
    {
        try
        {
            _services.Get();
            return true;
        }
        catch (PortalException)
        {
            return false;
        }
    }

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Movie, ChannelMediaContentType.Episode },
        MaxPageSize = PageSize,
    };

    // This is the CHANNEL's own icon (Jellyfin's channel-list entry for "Portalito VOD" itself), not a per-item
    // poster -- those are set directly on each ChannelItemInfo.ImageUrl. No source has a logo for the channel as
    // a whole, so this stays empty.
    /// <summary>
    /// The channel's own images: the configured <c>ChannelImageUrl</c> when set, otherwise the built-in Portalito logo
    /// (square, for Primary) and banner (16:9, for Thumb and Backdrop), embedded from <c>assets/branding</c>. Works even
    /// before the portal is configured, so the channel never shows a blank tile.
    /// </summary>
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
    {
        string? url = null;
        try
        {
            url = _services.Get().ChannelImageUrl;
        }
        catch (PortalException)
        {
            // Not configured yet: the built-in image still applies.
        }

        if (url is not null)
        {
            return Task.FromResult(new DynamicImageResponse { HasImage = true, Path = url, Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http });
        }

        var resource = type == ImageType.Primary ? "icon.png" : "banner.png";
        var stream = typeof(PortalitoVodChannel).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Portalito.Branding." + resource);
        return Task.FromResult(stream is null
            ? new DynamicImageResponse { HasImage = false }
            : new DynamicImageResponse { HasImage = true, Stream = stream, Format = MediaBrowser.Model.Drawing.ImageFormat.Png });
    }

    public IEnumerable<ImageType> GetSupportedChannelImages() => new[] { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop };

    /// <summary>
    /// Jellyfin 10.11's ChannelManager calls this ONCE per folder with no StartIndex/Limit at all, caches the whole
    /// result to disk, and pages that cached list itself -- TotalRecordCount is never used to ask for more. So a
    /// missing Limit means "everything": defaulting it to <see cref="PageSize"/> silently caps a folder at 30 items.
    /// </summary>
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        var services = _services.Get();
        var window = PageWindow.Create(query.StartIndex, query.Limit ?? int.MaxValue, PageSize);

        if (string.IsNullOrEmpty(query.FolderId))
        {
            return Slice(await RootFoldersAsync(services, cancellationToken).ConfigureAwait(false), window);
        }

        if (!VodItemId.TryParse(query.FolderId, out var folder))
        {
            throw new ArgumentException($"Unrecognised folder id '{query.FolderId}'.", nameof(query));
        }

        switch (folder.Kind)
        {
            case VodItemKind.LiveRoot:
                return Slice(await LiveCategoryFoldersAsync(services, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.LiveCategory:
                return Slice(await LiveChannelsAsync(services, long.Parse(folder.Primary, CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.ShowSeason:
                var season = await services.Portal.SeasonAsync(folder.Primary, cancellationToken).ConfigureAwait(false);
                return Slice(season.Episodes.Select(e => EpisodeItem(services.Signer, folder.Primary, e, season, _runtimes)).OfType<ChannelItemInfo>().ToList(), window);
            case VodItemKind.Featured:
                return Slice(await DestacadoFoldersAsync(services, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.Row when folder.Secondary == TmdbRowMode:
                return await TmdbRowItemsAsync(services, ParseCatalogIndex(folder.Primary), window, cancellationToken).ConfigureAwait(false);
            case VodItemKind.Row or VodItemKind.Catalog or VodItemKind.Filter when !HasCatalog(services, folder.Primary):
                // A folder saved before the catalog list shrank: nothing to list, rather than an error.
                return Slice(Array.Empty<ChannelItemInfo>(), window);
            case VodItemKind.Row:
                return await RowItemsAsync(services, ParseCatalogIndex(folder.Primary), folder.Secondary!, window, cancellationToken).ConfigureAwait(false);
            case VodItemKind.Discover:
                return Slice(await DiscoverCatalogFoldersAsync(services, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.Catalog:
                var catalogIndex = ParseCatalogIndex(folder.Primary);
                return Slice(await CatalogFoldersAsync(services, catalogIndex, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.Filter:
                return await FilterItemsAsync(services, ParseCatalogIndex(folder.Primary), folder.Secondary!, window, cancellationToken).ConfigureAwait(false);
            case VodItemKind.Show:
                return await ShowSeasonsAsync(services, folder.Primary, window, cancellationToken).ConfigureAwait(false);
            case VodItemKind.XtreamShow:
                return Slice(await XtreamShowSeasonsAsync(services, folder.Primary, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.XtreamSeason:
                return Slice(await XtreamSeasonEpisodesAsync(services, folder.Primary, folder.Secondary!, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.XtreamLiveRoot:
                return Slice(await XtreamLiveCategoryFoldersAsync(services, cancellationToken).ConfigureAwait(false), window);
            case VodItemKind.XtreamLiveCategory:
                return Slice(await XtreamLiveChannelsAsync(services, folder.Primary, cancellationToken).ConfigureAwait(false), window);
            default:
                throw new ArgumentException($"'{query.FolderId}' is not a folder.", nameof(query));
        }
    }

    /// <summary>
    /// Resolves through the portal (unlike browsing, which never calls it) because the real container -- "ts" or
    /// "mp4", from the portal's own videoFormat -- has to be known before ffmpeg opens the proxy URL: requesting the
    /// wrong CDN extension serves a different, invalid file (measured live 2026-09-21). A session the proxy already
    /// holds for the title (from a warm-up when its page opened, or an earlier start) is used instead of a new portal
    /// call, and a new one is handed to the proxy, so ffprobe and ffmpeg don't ask the portal again.
    /// </summary>
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (!VodItemId.TryParse(id, out var item))
        {
            throw new ArgumentException($"Unrecognised item id '{id}'.", nameof(id));
        }

        var services = _services.Get();
        if (item.Kind == VodItemKind.LiveChannel)
        {
            // Same signed HLS proxy source Jellyfin's Live TV section plays; no portal call until ffmpeg fetches it.
            // Its source takes the library item's id, as a title's does below: otherwise Android TV opens it and stays black.
            var live = MediaSources.Live(item.Primary, services.Signer.LivePlaylistUrl(item.Primary, MediaSources.LiveUrlValidity));
            live.Id = (LibraryItemId(id, item.Kind) ?? Guid.Parse(MediaSources.SourceIdFor(id))).ToString("N");
            return new[] { live };
        }

        if (item.Kind == VodItemKind.XtreamLiveChannel)
        {
            // The id already carries the Xtream stream id, so there's no listing call here. The panel serves live as
            // HLS, so this is the signed HLS-playlist proxy source (the proxy fetches the account's m3u8 and rewrites
            // its segments), same shape as the portal's live channels. Infinite stream, so no runtime probe.
            if (services.Xtream is null)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            var live = MediaSources.Live(item.Primary, services.Signer.XtreamLivePlaylistUrl(item.Primary, MediaSources.LiveUrlValidity));
            live.Id = (LibraryItemId(id, item.Kind) ?? Guid.Parse(MediaSources.SourceIdFor(id))).ToString("N");
            return new[] { live };
        }

        // IPTV-native items (from Destacado built on the IPTV source): the id already carries the stream ids, so there's
        // no portal call and no matching -- build the proxied IPTV source straight away.
        if (item.Kind is VodItemKind.XtreamMovie or VodItemKind.XtreamEpisode)
        {
            return await XtreamItemSourceAsync(services, id, item, cancellationToken).ConfigureAwait(false);
        }

        var (contentId, seriesId) = item.Kind switch
        {
            VodItemKind.Movie => (item.Primary, string.Empty),
            VodItemKind.Episode => (item.Secondary!, item.Primary),
            _ => throw new ArgumentException($"'{id}' is not playable.", nameof(id)),
        };

        // Which source plays is decided by the config here, never at playback (Jellyfin is handed exactly one source).
        var mode = services.PlaybackSource;
        if (mode is Configuration.PlaybackSourceMode.IptvOnly or Configuration.PlaybackSourceMode.IptvThenPortal)
        {
            if (await BuildIptvSourceAsync(services, id, item, cancellationToken).ConfigureAwait(false) is { } iptvSource)
            {
                return new[] { iptvSource };
            }

            if (mode == Configuration.PlaybackSourceMode.IptvOnly)
            {
                // Only the IPTV source is allowed and it doesn't carry this title: nothing to play.
                return Array.Empty<MediaSourceInfo>();
            }

            // IptvThenPortal: fall through to the portal below.
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        // A title whose whole file is on this server's disk, kept with what the portal said about it: the proxy reads
        // the file from disk, so nothing here needs the portal either -- it starts the same with the portal down.
        var kept = _vodCache?.Find(contentId) is { Container: not null } onDisk ? onDisk : null;
        Portal.VodStream? stream = null;
        try
        {
            // A session the warm-up (page opened) or an earlier start left with the proxy is used as is: no portal wait.
            using var asking = Portal.PortalMeter.As("start");
            stream = kept is not null
                ? null
                : services.Proxy.FreshVod(contentId, seriesId)
                    ?? await services.Portal.ResolveVodAsync(contentId, seriesId, cancellationToken).ConfigureAwait(false);
        }
        catch (Portal.PortalException) when (mode is Configuration.PlaybackSourceMode.PortalThenIptv or Configuration.PlaybackSourceMode.Auto)
        {
            // The portal couldn't resolve the stream (down, or the version gate): silently fall back to IPTV.
            if (await BuildIptvSourceAsync(services, id, item, cancellationToken).ConfigureAwait(false) is { } fallback)
            {
                return new[] { fallback };
            }

            throw;
        }
        var resolved = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        // The probe and ffmpeg open this title through the proxy next: hand it the session just resolved, so neither
        // asks the portal again.
        if (stream is not null)
        {
            services.Proxy.SeedVod(contentId, seriesId, stream);

            // A file kept without what the portal says about it gets it now, for its next start.
            _vodCache?.Tell(contentId, stream);
        }
        else if (kept is not null)
        {
            // The portal may list subtitles it didn't have when the file was saved: asked again in the background
            // once the note is a day old, for the next start. This one doesn't wait for it.
            _vodCache?.AskAgain(
                kept,
                ct => services.Portal.ResolveVodAsync(contentId, seriesId, ct),
                (told, ct) => _subtitles.LocalCopiesAsync(told.Subtitles ?? Array.Empty<SubtitleFile>(), ct));
        }

        var url = item.Kind == VodItemKind.Movie
            ? services.Signer.VodUrl(item.Primary, string.Empty, MediaSources.UrlValidity)
            : services.Signer.VodUrl(item.Secondary!, item.Primary, MediaSources.UrlValidity);
        var container = kept?.Container ?? (stream?.VideoFormat == "ts" ? "ts" : "mp4");

        var source = MediaSources.Vod(id, url, container);

        // Clients that take the media source id from the item (Jellyfin's Android TV app) send the library item's own
        // id as PlaybackInfo's MediaSourceId; Jellyfin keeps only the sources with that id, so any other id leaves none
        // and the answer is NoCompatibleStream -- the player opens and never starts (measured live 2026-10-16).
        if (LibraryItemId(id, item.Kind) is { } libraryId)
        {
            source.Id = libraryId.ToString("N");
        }
        var cachedTracks = _probed.TryGet(contentId, out _);
        var probeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        // Starting before the probe is done is only safe with a runtime from an earlier play: Jellyfin can't cut an HLS
        // playlist for a source with none ("Invalid segment length or runtime ticks (0)", measured locally 2026-12-07).
        var probing = ProbeCachedAsync(contentId, source, _runtimes.TryGet(contentId, out _), cancellationToken);
        var subtitles = await _subtitles.LocalCopiesWithinAsync(kept?.Subtitles ?? stream?.Subtitles ?? Array.Empty<SubtitleFile>(), SubtitleWait, cancellationToken).ConfigureAwait(false);
        var subtitlesTook = System.Diagnostics.Stopwatch.GetElapsedTime(probeStarted);
        var tracks = await probing.ConfigureAwait(false);
        var probeTook = System.Diagnostics.Stopwatch.GetElapsedTime(probeStarted);
        if (tracks is not null)
        {
            source.RunTimeTicks = tracks.RunTimeTicks;
            source.Bitrate = tracks.Bitrate;
            source.MediaStreams = VodTracks.Assemble(tracks.Streams, subtitles);
            source.AnalyzeDurationMs = AnalysisWindowMs(container, tracks);
        }
        else
        {
            // Unprobed, the source plays as before -- ffmpeg picks the default track -- and the subtitles are still offered.
            source.MediaStreams = VodTracks.Assemble(Array.Empty<MediaStream>(), subtitles);
        }

        // Remember the runtime, and fall back to a remembered one when this probe failed.
        if (tracks?.RunTimeTicks is > 0 and var probed)
        {
            source.RunTimeTicks = _runtimes.Learn(contentId, probed, DateTime.UtcNow, estimated: container == "ts");
        }
        else if (_runtimes.TryGet(contentId, out var known))
        {
            source.RunTimeTicks = known.Ticks;
        }

        if (source.RunTimeTicks is > 0 and var runtime)
        {
            await GiveItemRuntimeAsync(id, item.Kind, runtime, cancellationToken).ConfigureAwait(false);
        }

        var total = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        var from = kept is null ? "portal" : "disk";
        Metrics.PortalitoMetrics.Count("portalito_playback_starts_total", ("from", from));
        Metrics.PortalitoMetrics.Add("portalito_playback_start_seconds_total", total.TotalSeconds, ("from", from));
        Metrics.PortalitoMetrics.Add("portalito_playback_start_portal_seconds_total", resolved.TotalSeconds, ("from", from));
        Metrics.PortalitoMetrics.Add("portalito_playback_start_tracks_seconds_total", probeTook.TotalSeconds, ("from", from));
        Metrics.PortalitoMetrics.Add("portalito_playback_start_subtitles_seconds_total", subtitlesTook.TotalSeconds, ("from", from));
        if (total >= SlowStart)
        {
            Metrics.PortalitoMetrics.Count("portalito_playback_starts_slow_total", ("from", from));
        }

        _logger.Log(
            total >= SlowStart ? LogLevel.Information : LogLevel.Debug,
            "Playback start: {Item} took {Total:0.0} s (" + (kept is null ? "portal" : "on disk, portal") + " {Portal:0.0} s, tracks {Tracks:0.0} s{Cached}, subtitles {Subtitles:0.0} s)",
            id,
            total.TotalSeconds,
            resolved.TotalSeconds,
            probeTook.TotalSeconds,
            cachedTracks ? ", cached" : tracks is null ? ", none yet" : string.Empty,
            subtitlesTook.TotalSeconds);

        return new[] { source };
    }

    private static readonly HashSet<string> KnownContainers = new(StringComparer.Ordinal) { "mp4", "ts" };

    /// <summary>
    /// The IPTV (Xtream) source for this item, or null when it isn't configured, the title can't be matched, or the
    /// saved metadata needed to match it isn't there. Match keys come from Jellyfin's own saved item (no portal call):
    /// a movie by title + year, an episode by its series name + season/episode numbers.
    /// </summary>
    private async Task<MediaSourceInfo?> BuildIptvSourceAsync(PortalitoServices services, string id, VodItemId item, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream
            || LibraryItemId(id, item.Kind) is not { } libraryId
            || _library?.GetItemById(libraryId) is not { } entity)
        {
            return null;
        }

        string kind;
        string streamId;
        string? ext;
        if (item.Kind == VodItemKind.Movie)
        {
            if (await xtream.FindMovieAsync(entity.Name, entity.ProductionYear, cancellationToken).ConfigureAwait(false) is not { } movie)
            {
                return null;
            }

            kind = "movie";
            streamId = movie.StreamId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ext = movie.ContainerExtension;
        }
        else if (item.Kind == VodItemKind.Episode
                 && entity is MediaBrowser.Controller.Entities.TV.Episode episode
                 && !string.IsNullOrWhiteSpace(episode.SeriesName)
                 && episode.ParentIndexNumber is { } season
                 && episode.IndexNumber is { } number)
        {
            // The series year isn't reliably on the episode item (an episode's own year drifts from the show's), so the
            // series is matched by name alone: a name unique on the source resolves, an ambiguous one is skipped.
            if (await xtream.FindEpisodeByNameAsync(episode.SeriesName, null, season, number, cancellationToken).ConfigureAwait(false) is not { } matched)
            {
                return null;
            }

            kind = "series";
            streamId = matched.EpisodeId;
            ext = matched.ContainerExtension;
        }
        else
        {
            return null;
        }

        var normalizedExt = NormalizeExt(ext);
        var url = services.Signer.XtreamUrl(kind, streamId, normalizedExt, MediaSources.UrlValidity);
        var source = MediaSources.Direct(id, url, KnownContainers.Contains(normalizedExt) ? normalizedExt : null);
        source.Id = libraryId.ToString("N");
        return source;
    }

    /// <summary>The container extension for the stream URL path: lower-cased, dot-stripped, defaulting to mp4.</summary>
    private static string NormalizeExt(string? ext)
    {
        var e = (ext ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        return e.Length == 0 ? "mp4" : e;
    }

    /// <summary>Builds the proxied source for an IPTV-native item (xmov/xepi): the id already holds the stream ids.</summary>
    private async Task<IEnumerable<MediaSourceInfo>> XtreamItemSourceAsync(PortalitoServices services, string id, VodItemId item, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            return Array.Empty<MediaSourceInfo>();
        }

        string kind;
        string streamId;
        string? ext;
        if (item.Kind == VodItemKind.XtreamMovie)
        {
            kind = "movie";
            streamId = item.Primary;
            ext = item.Secondary;
        }
        else
        {
            // XtreamEpisode: Primary = series id, Secondary = episode id; the extension comes from the series info.
            if (!int.TryParse(item.Primary, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seriesId)
                || await xtream.EpisodeByIdAsync(seriesId, item.Secondary!, cancellationToken).ConfigureAwait(false) is not { } episode)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            kind = "series";
            streamId = item.Secondary!;
            ext = episode.ContainerExtension;
        }

        var normalizedExt = NormalizeExt(ext);
        var url = services.Signer.XtreamUrl(kind, streamId, normalizedExt, MediaSources.UrlValidity);
        var source = MediaSources.Direct(id, url, KnownContainers.Contains(normalizedExt) ? normalizedExt : null);
        if (LibraryItemId(id, item.Kind) is { } libraryId)
        {
            source.Id = libraryId.ToString("N");
        }

        // Probe the stream for its runtime and its embedded audio/subtitle tracks. The IPTV source has no external
        // subtitle files (unlike the portal), so the tracks offered are exactly what's muxed into the file -- every
        // audio language and every subtitle track ffprobe finds. The runtime is what lets Jellyfin keep playback
        // positions and show the title in Continue Watching (without it a title is marked Played and the position lost).
        var probeKey = "x:" + kind + ":" + streamId;
        var tracks = await ProbeCachedAsync(probeKey, source, mayStartWithout: false, cancellationToken).ConfigureAwait(false);
        source.MediaStreams = VodTracks.Assemble(tracks?.Streams ?? Array.Empty<MediaStream>(), Array.Empty<SubtitleFile>());
        if (tracks is not null)
        {
            source.RunTimeTicks = tracks.RunTimeTicks;
            source.Bitrate = tracks.Bitrate;
            source.AnalyzeDurationMs = AnalysisWindowMs(normalizedExt, tracks);
        }

        if (source.RunTimeTicks is > 0 and var probed)
        {
            var runtime = _runtimes.Learn(probeKey, probed, DateTime.UtcNow, estimated: normalizedExt is not ("mp4" or "mkv" or "m4v" or "mov"));
            source.RunTimeTicks = runtime;
            await GiveItemRuntimeAsync(id, item.Kind, runtime, cancellationToken).ConfigureAwait(false);
        }

        return new[] { source };
    }

    /// <summary>
    /// Sets the playing item's runtime in Jellyfin's library now -- this callback runs before playback starts, so the
    /// first progress report already finds it and the position is kept. Jellyfin names a channel item
    /// <c>GetNewItemId(externalId + channelName + "16", type)</c> (v10.11 <c>ChannelManager.GetIdToHash</c>).
    /// A failure here only means this one playback isn't resumable; it never stops playback.
    /// </summary>
    private async Task GiveItemRuntimeAsync(string channelItemId, VodItemKind kind, long ticks, CancellationToken cancellationToken)
    {
        if (_library is null)
        {
            return;
        }

        try
        {
            var libraryId = LibraryItemId(channelItemId, kind)!.Value;
            if (_library.GetItemById(libraryId) is { } entity && entity.RunTimeTicks != ticks)
            {
                entity.RunTimeTicks = ticks;
                await entity.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Couldn't give {Item} its runtime; this playback won't be resumable", channelItemId);
        }
    }

    /// <summary>
    /// The id Jellyfin gives a playable channel item in its library, <c>GetNewItemId(externalId + channelName + "16",
    /// type)</c> (v10.11 <c>ChannelManager.GetIdToHash</c>); a GUID, as a media source id must be (see
    /// <see cref="MediaSources.SourceIdFor"/>). Null without a library (tests).
    /// </summary>
    private Guid? LibraryItemId(string channelItemId, VodItemKind kind)
    {
        if (_library is null)
        {
            return null;
        }

        // The type Jellyfin files the item under: a live channel has no content type, so it's a plain Video.
        var type = kind switch
        {
            VodItemKind.Episode or VodItemKind.XtreamEpisode => typeof(MediaBrowser.Controller.Entities.TV.Episode),
            VodItemKind.LiveChannel or VodItemKind.XtreamLiveChannel => typeof(MediaBrowser.Controller.Entities.Video),
            _ => typeof(MediaBrowser.Controller.Entities.Movies.Movie),
        };
        return _library.GetNewItemId(channelItemId + Name + "16", type);
    }

    /// <summary>
    /// The title's probed tracks, or null if probing failed (within <see cref="ProbeTimeout"/>) -- a broken probe must
    /// not stop playback. When <paramref name="mayStartWithout"/> (the runtime is known from an earlier play), a probe
    /// still running after <see cref="ProbeWait"/> is not waited for either: it carries on in the background and fills
    /// the cache for the next start. Failures are not cached, so the next start tries again.
    /// </summary>
    private async Task<ProbedTracks?> ProbeCachedAsync(string contentId, MediaSourceInfo source, bool mayStartWithout, CancellationToken cancellationToken)
    {
        if (_probed.TryGet(contentId, out var cached))
        {
            return cached;
        }

        // The probe gets its own copy: the caller goes on filling in its source while a probe it stopped waiting for runs.
        var probeSource = new MediaSourceInfo { Id = source.Id, Path = source.Path, Protocol = source.Protocol, Container = source.Container, IsRemote = source.IsRemote };
        var flight = _probing.GetOrAdd(contentId, key => new Lazy<Task<ProbedTracks?>>(() => ProbeDetachedAsync(key, probeSource)));
        var probe = flight.Value;

        // However it ends -- awaited here or finished in the background -- it leaves the table once done.
        _ = probe.ContinueWith(
            _ => _probing.TryRemove(new KeyValuePair<string, Lazy<Task<ProbedTracks?>>>(contentId, flight)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var wait = mayStartWithout ? ProbeWait : ProbeTimeout + TimeSpan.FromSeconds(1);
        // The delay owns its own CTS so that, when the probe wins the race, the timer and its token registration are
        // released at once instead of lingering (with a live request-token registration) until `wait` elapses.
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var finished = await Task.WhenAny(probe, Task.Delay(wait, waitCts.Token)).ConfigureAwait(false);
        waitCts.Cancel();
        if (finished != probe)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogInformation(
                mayStartWithout
                    ? "Probing {ContentId} took over {Seconds} s; it starts with its known runtime and no track list while the probe finishes"
                    : "Probing {ContentId} didn't finish in {Seconds} s; it starts without a track list",
                contentId,
                wait.TotalSeconds);
            return null;
        }

        // Done: let the next start probe again if this one failed (a success is in _probed by now).
        _probing.TryRemove(new KeyValuePair<string, Lazy<Task<ProbedTracks?>>>(contentId, flight));
        return await probe.ConfigureAwait(false);
    }

    /// <summary>One probe, not tied to any request: it outlives a start that stopped waiting for it. Never throws.</summary>
    private async Task<ProbedTracks?> ProbeDetachedAsync(string contentId, MediaSourceInfo source)
    {
        await Task.Yield();
        using var timeout = new CancellationTokenSource(ProbeTimeout);
        try
        {
            var tracks = await _probe.ProbeAsync(source, timeout.Token).ConfigureAwait(false);
            if (tracks.Streams.Count > 0)
            {
                _probed.Set(contentId, tracks);
            }

            return tracks;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Probing {ContentId} for its audio/subtitle tracks failed; playing it without a track list", contentId);
            return null;
        }
    }

    // The portal's own home-screen shelves are deliberately not listed: every one is hard-capped at 10 items
    // (measured live 2026-09-21 -- no endpoint pages deeper), while Descubrir browses the real, paginated catalog.
    // The root collages are the most general of all, so they pick last: Descubrir takes what the four catalogs' own
    // folders left over (about one title per catalog), TV en vivo what the live categories left.
    private async Task<IReadOnlyList<ChannelItemInfo>> RootFoldersAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        // Kicked off up front so it overlaps the portal collages below instead of adding its latency after them; it is
        // self-bounded by RootCollageTimeout, so a slow IPTV panel can't delay the channel opening.
        var iptvImageTask = services.ShowIptvLiveTab
            ? XtreamLiveRootCollageAsync(services, cancellationToken)
            : Task.FromResult<string?>(null);

        var catalogsTask = AllCatalogCollagesAsync(services, cancellationToken);
        var liveTask = LiveRootCollageAsync(services, cancellationToken);
        var catalogs = await catalogsTask.ConfigureAwait(false);
        var liveRoot = await liveTask.ConfigureAwait(false);

        var usedBelow = new HashSet<string>(catalogs.SelectMany(c => c.Used), StringComparer.Ordinal);
        var newestAcross = CollagePlanner.Interleave(catalogs.Select(c => c.Newest).ToList());
        // "Destacado" (the curated rows) leads; its tile is the freshest titles across catalogs the folders below
        // didn't already show, picked before the more general Descubrir tile -- through the same used set -- so the
        // two roots don't show the same posters either.
        var featured = CollagePlanner.Pick(newestAcross, usedBelow);
        var discover = CollagePlanner.Pick(newestAcross, usedBelow);
        var images = await Task.WhenAll(
            CollageAsync(services, "Destacado", CollageFit.Cover, featured, cancellationToken),
            CollageAsync(services, "Descubrir", CollageFit.Cover, discover, cancellationToken),
            CollageAsync(services, "TV en vivo", CollageFit.Contain, liveRoot, cancellationToken)).ConfigureAwait(false);
        var folders = new List<ChannelItemInfo>
        {
            Folder(VodItemId.Featured().ToString(), "Destacado", ChannelFolderType.Container, images[0]),
            Folder(VodItemId.Discover().ToString(), "Descubrir", ChannelFolderType.Container, images[1]),
            Folder(VodItemId.LiveRoot().ToString(), "TV en vivo", ChannelFolderType.Container, images[2]),
        };

        // The optional IPTV live tab comes last, after the portal's own tabs; only when configured and enabled.
        if (services.ShowIptvLiveTab)
        {
            folders.Add(Folder(VodItemId.XtreamLiveRoot().ToString(), "TV IPTV", ChannelFolderType.Container, await iptvImageTask.ConfigureAwait(false)));
        }

        return folders;
    }

    /// <summary>
    /// A folder thumbnail: <paramref name="label"/> over up to four images (see <see cref="CollageRenderer"/>), as the
    /// path of its rendered file (see <see cref="CollageService"/> for why a file); null if it can't be rendered.
    /// </summary>
    private async Task<string?> CollageAsync(PortalitoServices services, string label, CollageFit fit, IReadOnlyList<string> images, CancellationToken cancellationToken)
    {
        await _collageRenders.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _collages.FileAsync(label, fit, images.Take(CollagePlanner.PerCollage).ToList(), services.Proxy.OpenImageAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "Collage for {Label} couldn't be rendered; the folder gets no thumbnail", label);
            return null;
        }
        finally
        {
            _collageRenders.Release();
        }
    }

    /// <summary>A folder's collage candidates, or none if the portal won't give them -- a thumbnail must not break a listing.</summary>
    private async Task<IReadOnlyList<CollageImage>> PostersOrNoneAsync(PortalitoServices services, string catalogCode, string? tag, int? year, CancellationToken cancellationToken)
    {
        await _thumbnailFetches.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await services.Catalogs.PostersAsync(services.Portal, catalogCode, tag, year, cancellationToken).ConfigureAwait(false);
        }
        catch (PortalException ex)
        {
            _logger.LogDebug("No collage posters for {Catalog}/{Tag}/{Year} ({Reason})", catalogCode, tag, year, ex.Message);
            return Array.Empty<CollageImage>();
        }
        finally
        {
            _thumbnailFetches.Release();
        }
    }

    /// <summary>
    /// One live category's channel logos as collage candidates, best first; none if the portal won't give them. Keyed
    /// by show: the portal lists the same show under several channels ("La Casa de los Famosos 1".."4",
    /// "El Chapulin Colorado T1-3"/"T4-7") with different logo URLs of the same picture.
    /// </summary>
    private async Task<IReadOnlyList<CollageImage>> LiveLogosAsync(PortalitoServices services, long columnId, CancellationToken cancellationToken)
    {
        var key = columnId.ToString(CultureInfo.InvariantCulture);
        if (_liveLogos.TryGet(key, out var cached))
        {
            return cached;
        }

        await _thumbnailFetches.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var payload = (await services.Portal.LiveDataAsync(columnId, size: CatalogBrowser.CollageCandidates, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
            var logos = LiveChannelList.Parse(payload)
                .Where(c => c.PosterUrl is not null)
                .Select(c => new CollageImage(CollageImage.KeyFor(c.Name), c.PosterUrl!))
                .DistinctBy(c => c.Url, StringComparer.Ordinal)
                .ToList();
            _liveLogos.Set(key, logos);
            return logos;
        }
        catch (PortalException ex)
        {
            _logger.LogDebug("No collage logos for live category {ColumnId} ({Reason})", columnId, ex.Message);
            return Array.Empty<CollageImage>();
        }
        finally
        {
            _thumbnailFetches.Release();
        }
    }

    /// <summary>The live categories as the portal lists them, "Todos los canales" first when it doesn't; null if unavailable.</summary>
    private async Task<IReadOnlyList<(long Id, string Name)>?> LiveCategoryListAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        try
        {
            return await LiveFolders.ListAsync(services, cancellationToken).ConfigureAwait(false);
        }
        catch (PortalException ex)
        {
            _logger.LogWarning("Live categories unavailable, listing every channel instead ({Reason})", ex.Message);
            return null;
        }
    }

    /// <summary>The TV en vivo root's collage: all-channel logos the categories didn't take.</summary>
    private async Task<IReadOnlyList<string>> LiveRootCollageAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        var categories = await LiveCategoryListAsync(services, cancellationToken).ConfigureAwait(false) ?? Array.Empty<(long, string)>();
        return (await LiveCollagesAsync(services, categories, cancellationToken).ConfigureAwait(false)).Root;
    }

    /// <summary>
    /// TV en vivo's collages, most specific first: the countries/themes, then the all-channels category (general: it
    /// holds them all), then the TV en vivo root from what's left of all channels.
    /// </summary>
    private async Task<(IReadOnlyList<IReadOnlyList<string>> Logos, IReadOnlyList<string> Root)> LiveCollagesAsync(PortalitoServices services, IReadOnlyList<(long Id, string Name)> categories, CancellationToken cancellationToken)
    {
        var all = await LiveLogosAsync(services, services.Portal.AllChannelsColumnId, cancellationToken).ConfigureAwait(false);
        var candidates = await Task.WhenAll(categories.Select(c => c.Id == services.Portal.AllChannelsColumnId
            ? Task.FromResult(all)
            : LiveLogosAsync(services, c.Id, cancellationToken))).ConfigureAwait(false);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var specific = Enumerable.Range(0, categories.Count).Where(i => categories[i].Id != services.Portal.AllChannelsColumnId).ToList();
        var specificPicks = CollagePlanner.PickAll(specific.Select(i => candidates[i]).ToList(), used);
        var logos = new IReadOnlyList<string>[categories.Count];
        for (var k = 0; k < specific.Count; k++)
        {
            logos[specific[k]] = specificPicks[k];
        }

        for (var i = 0; i < categories.Count; i++)
        {
            logos[i] ??= CollagePlanner.Pick(candidates[i], used);
        }

        return (logos, CollagePlanner.Pick(all, used));
    }

    /// <summary>
    /// "TV en vivo": the live categories exactly as the portal serves them (<c>getNextColumns("live")</c> --
    /// countries like Colombia/México/Perú plus themes like Deportes or 24/7; the reference client's live menu reads the same list),
    /// in its order, with "Todos los canales" first when the portal doesn't list it. If the category list can't be
    /// had, falls back to every channel in one flat list rather than an empty folder.
    /// </summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> LiveCategoryFoldersAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        var categories = await LiveCategoryListAsync(services, cancellationToken).ConfigureAwait(false);
        if (categories is null || categories.Count == 0)
        {
            return await LiveChannelsAsync(services, services.Portal.AllChannelsColumnId, cancellationToken).ConfigureAwait(false);
        }

        var live = await LiveCollagesAsync(services, categories, cancellationToken).ConfigureAwait(false);
        var images = await Task.WhenAll(categories.Select((c, i) => CollageAsync(services, c.Name, CollageFit.Contain, live.Logos[i], cancellationToken))).ConfigureAwait(false);
        return categories
            .Select((c, i) => Folder(VodItemId.LiveCategory(c.Id).ToString(), c.Name, ChannelFolderType.Container, images[i]))
            .ToList();
    }

    /// <summary>One live category's channels, as playable items (a channel code that doesn't fit the id charset is skipped).</summary>
    private static async Task<IReadOnlyList<ChannelItemInfo>> LiveChannelsAsync(PortalitoServices services, long columnId, CancellationToken cancellationToken)
    {
        var payload = (await services.Portal.LiveDataAsync(columnId, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        return LiveChannelList.Parse(payload)
            .Where(c => VodItemId.IsSafePart(c.Code))
            .Select(c => new ChannelItemInfo
            {
                Id = VodItemId.LiveChannel(c.Code).ToString(),
                Name = c.Name,
                Type = ChannelItemType.Media,
                MediaType = ChannelMediaType.Video,
                IsLiveStream = true,
                ImageUrl = c.PosterUrl is { } poster ? services.Signer.ImageUrl(poster, MediaSources.ImageUrlValidity) : null,
            })
            .ToList();
    }

    /// <summary>
    /// "TV IPTV": the Xtream account's own live categories (in panel order, only those with channels), each a folder of
    /// channels. Unlike "TV en vivo" this never touches the portal; the listing is read from the cached live index.
    /// Each folder's thumbnail is its first channel's logo -- no collage render, so the tab opens fast.
    /// </summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> XtreamLiveCategoryFoldersAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        IReadOnlyList<XtreamCategory> categories;
        try
        {
            categories = await xtream.LiveCategoriesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (XtreamException ex)
        {
            _logger.LogWarning("TV IPTV categories unavailable ({Reason})", ex.Message);
            return Array.Empty<ChannelItemInfo>();
        }

        // One folder per category with a safe id, each a 4-up collage of its channels' logos -- the same shape as the
        // portal's "TV en vivo" folders (see LiveCategoryFoldersAsync), with one shared "used" set so sibling folders
        // don't repeat the same logo. Channels without a panel logo are backfilled from the community set (bounded by
        // one shared budget across all categories), so a category of mostly-logoless channels isn't four of one logo.
        var safeCategories = categories.Where(c => VodItemId.IsSafePart(c.Id)).ToList();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(LogoResolveBudget);
        var candidates = new List<IReadOnlyList<CollageImage>>(safeCategories.Count);
        foreach (var category in safeCategories)
        {
            // A dictionary lookup against the index LiveCategoriesAsync warmed; guarded only because its 30-min TTL
            // could expire mid-loop, so a re-fetch here can throw -- which must leave the folder, not break the listing.
            IReadOnlyList<XtreamLiveItem> channels;
            try
            {
                channels = await xtream.LiveChannelsAsync(category.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (XtreamException ex)
            {
                _logger.LogDebug("No TV IPTV thumbnail candidates for category {Category} ({Reason})", category.Id, ex.Message);
                channels = Array.Empty<XtreamLiveItem>();
            }

            candidates.Add(await XtreamLogoCandidatesAsync(services, channels, budget.Token).ConfigureAwait(false));
        }

        var picks = CollagePlanner.PickAll(candidates, new HashSet<string>(StringComparer.Ordinal));
        var images = await Task.WhenAll(safeCategories.Select((c, i) =>
            CollageAsync(services, c.Name, CollageFit.Contain, picks[i], cancellationToken))).ConfigureAwait(false);
        return safeCategories
            .Select((c, i) => Folder(VodItemId.XtreamLiveCategory(c.Id).ToString(), c.Name, ChannelFolderType.Container, images[i]))
            .ToList();
    }

    /// <summary>
    /// A category's collage candidates: each channel's panel logo, or one backfilled from the community set, keyed by
    /// name so one show's channels count once. Stops once it has enough distinct logos for the picker, so it resolves
    /// only a handful per category rather than the whole list.
    /// </summary>
    private async Task<IReadOnlyList<CollageImage>> XtreamLogoCandidatesAsync(PortalitoServices services, IReadOnlyList<XtreamLiveItem> channels, CancellationToken budget)
    {
        var candidates = new List<CollageImage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            var url = await BestLogoUrlAsync(services, channel, budget).ConfigureAwait(false);
            if (url is null)
            {
                continue;
            }

            if (seen.Add(CollageImage.KeyFor(channel.Name)))
            {
                candidates.Add(new CollageImage(CollageImage.KeyFor(channel.Name), url));
            }

            if (candidates.Count >= CollagePlanner.PerCollage * 2)
            {
                break;
            }
        }

        return candidates;
    }

    /// <summary>A channel's own panel logo as a raw http(s) URL (for a collage, which fetches it server-side), or null.</summary>
    private static string? RawIconUrl(string? icon)
        => icon is { Length: > 0 } && Uri.TryCreate(icon, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? icon : null;

    /// <summary>One Xtream live category's channels, as playable live items (a stream id that doesn't fit the id charset is skipped).</summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> XtreamLiveChannelsAsync(PortalitoServices services, string categoryId, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        IReadOnlyList<XtreamLiveItem> channels;
        try
        {
            channels = await xtream.LiveChannelsAsync(categoryId, cancellationToken).ConfigureAwait(false);
        }
        catch (XtreamException ex)
        {
            _logger.LogWarning("TV IPTV channels unavailable for category {Category} ({Reason})", categoryId, ex.Message);
            return Array.Empty<ChannelItemInfo>();
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(LogoResolveBudget);
        var items = await Task.WhenAll(channels
            .Select(c => (Code: c.StreamId.ToString(CultureInfo.InvariantCulture), Channel: c))
            .Where(c => VodItemId.IsSafePart(c.Code))
            .Select(async c =>
            {
                // The panel name is decorated (country prefix, confusable glyphs, quality/operator tags, emoji);
                // show a cleaned version, but resolve the logo from the raw name (the community matcher and the
                // 24/7 loop-title parser do their own normalization on it).
                var display = ChannelDisplayName.Clean(c.Channel.Name);
                return new ChannelItemInfo
                {
                    Id = VodItemId.XtreamLiveChannel(c.Code).ToString(),
                    Name = display,
                    Type = ChannelItemType.Media,
                    MediaType = ChannelMediaType.Video,
                    IsLiveStream = true,
                    ImageUrl = await ChannelImageAsync(services, c.Channel, display, budget.Token, cancellationToken).ConfigureAwait(false),
                };
            })).ConfigureAwait(false);
        return items;
    }

    /// <summary>
    /// A live channel's thumbnail: the panel's own logo when it has one; otherwise a logo backfilled from the community
    /// set (through the signed image proxy), or a generated name tile when nothing matches. Backfill is off (channels
    /// without a panel logo stay blank) when no resolver was supplied (tests).
    /// </summary>
    private async Task<string?> ChannelImageAsync(PortalitoServices services, XtreamLiveItem channel, string display, CancellationToken budget, CancellationToken cancellationToken)
    {
        return await BestLogoUrlAsync(services, channel, budget).ConfigureAwait(false) is { } url
            ? services.Signer.ImageUrl(url, MediaSources.ImageUrlValidity)
            : await NameTileAsync(services, display, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The best raw logo URL for a channel: a community/TMDB match first, then the panel's own icon -- but only when the
    /// icon's host actually resolves, because many panel icons are on dead addresses (the image proxy 502s on them and
    /// Jellyfin then shows a broken image). A community/TMDB image is clean and reachable. Null when none is usable (the
    /// caller draws a name tile, which looks intentional rather than broken).
    /// </summary>
    private async Task<string?> BestLogoUrlAsync(PortalitoServices services, XtreamLiveItem channel, CancellationToken budget)
        => await ResolveLogoUrlAsync(services, channel.Name, budget).ConfigureAwait(false)
           ?? await UsableIconAsync(services, channel.Icon).ConfigureAwait(false);

    // Which icon hosts actually serve an image, cached for the process lifetime: many panel icons sit on hosts that are
    // down (they resolve in DNS but answer 502/refuse/time out), and showing their URL leaves a broken image. One real
    // fetch per host decides it; a host that only later comes back is re-checked on the next restart.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _iconHostReachable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The panel icon as a raw http(s) URL, but only if its host actually serves it; null otherwise (so the channel gets a name tile, not a broken image).</summary>
    private async Task<string?> UsableIconAsync(PortalitoServices services, string? icon)
    {
        if (RawIconUrl(icon) is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!_iconHostReachable.TryGetValue(uri.Host, out var reachable))
        {
            reachable = await IconHostServesAsync(services, uri).ConfigureAwait(false);
            _iconHostReachable[uri.Host] = reachable;
        }

        return reachable ? url : null;
    }

    private static async Task<bool> IconHostServesAsync(PortalitoServices services, Uri uri)
    {
        try
        {
            // The same path that actually serves the image, so a host that 502s or times out there is caught here.
            // ResponseHeadersRead means only the status is read, not the image body.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var response = await services.Proxy.OpenImageAsync(uri, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ArgumentException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>A label-only collage tile with the channel's name (the folder-collage renderer's zero-image case); file-cached.</summary>
    private Task<string?> NameTileAsync(PortalitoServices services, string name, CancellationToken cancellationToken)
        => CollageAsync(services, name, CollageFit.Contain, Array.Empty<string>(), cancellationToken);

    /// <summary>
    /// The backfilled logo URL for a channel name (the raw image URL, not proxied): from the durable store when it's
    /// already known (including a remembered no-match -> null), otherwise looked up once and recorded. A real broadcast
    /// channel is matched in the community set; a "24/7 &lt;show&gt;" VOD-loop channel (which no channel-logo set has)
    /// falls back to the show/movie's TMDB poster. A budget timeout or a transient failure returns null without
    /// recording, so it's retried on a later open rather than poisoned.
    /// </summary>
    private async Task<string?> ResolveLogoUrlAsync(PortalitoServices services, string name, CancellationToken budget)
    {
        if (_channelLogos.TryGet(name, out var known))
        {
            return known.Url;
        }

        try
        {
            var url = _logoResolver is null ? null : await _logoResolver.FindLogoAsync(name, budget).ConfigureAwait(false);
            url ??= await LoopPosterAsync(services, name, budget).ConfigureAwait(false);
            _channelLogos.Record(name, url, DateTime.UtcNow);
            return url;
        }
        catch (OperationCanceledException)
        {
            return null; // hit the budget: not recorded, so a later open retries
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Logo lookup for {Channel} failed; will retry later", name);
            return null; // an outage: not recorded
        }
    }

    // Trailing quality/variant tags to drop from a VOD-loop channel's title before searching TMDB.
    private static readonly HashSet<string> LoopQualityTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "hd", "sd", "fhd", "uhd", "4k", "fullhd", "opc", "alt",
    };

    /// <summary>
    /// The TMDB poster for a "24/7 &lt;show&gt;" loop channel, or null when it isn't a loop channel, TMDB isn't
    /// configured, or TMDB has no confident match. The title is read from the channel name after the "24/7" marker; a
    /// TV show is tried before a movie.
    /// </summary>
    private static async Task<string?> LoopPosterAsync(PortalitoServices services, string channelName, CancellationToken budget)
    {
        if (services.Tmdb is not { } tmdb || LoopTitle(channelName) is not { } title)
        {
            return null;
        }

        foreach (var isSeries in new[] { true, false })
        {
            var info = await tmdb.LookupAsync(new Metadata.TitleQuery(title, null, null, isSeries), budget).ConfigureAwait(false);
            if (info?.PosterUrl is { } poster)
            {
                return poster;
            }
        }

        return null;
    }

    /// <summary>The show/movie title in a "24/7 ..." loop channel name (e.g. "24/7 ll EL CHAVO" -> "EL CHAVO"), or null if the name isn't one.</summary>
    internal static string? LoopTitle(string channelName)
    {
        var match = System.Text.RegularExpressions.Regex.Match(channelName, @"^\s*24\s*[/|\-]?\s*7\b(.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var tokens = match.Groups[1].Value
            .Split(new[] { ' ', '|', '\t', '•', '·', '.', '*' }, StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        // Drop a leading separator left over from the marker ("ll", "l", "I"), then any trailing quality tag.
        while (tokens.Count > 0 && tokens[0] is "l" or "ll" or "I" or "i" or "il" or "-")
        {
            tokens.RemoveAt(0);
        }

        while (tokens.Count > 0 && LoopQualityTags.Contains(tokens[^1]))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        var title = string.Join(' ', tokens).Trim();
        return title.Length >= 2 ? title : null;
    }

    /// <summary>The "TV IPTV" tab's own thumbnail: a collage of the first live-channel logos, or none if unavailable.</summary>
    private async Task<string?> XtreamLiveRootCollageAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            return null;
        }

        // Self-bounded: the live-list fetch and the first-open logo downloads must not hold the root listing open. The
        // token is passed all the way down so the timeout actually interrupts the network work, not just the await.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RootCollageTimeout);
        try
        {
            var icons = new List<string>();
            foreach (var category in await xtream.LiveCategoriesAsync(timeout.Token).ConfigureAwait(false))
            {
                foreach (var channel in await xtream.LiveChannelsAsync(category.Id, timeout.Token).ConfigureAwait(false))
                {
                    if (channel.Icon is { Length: > 0 } icon
                        && Uri.TryCreate(icon, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                    {
                        icons.Add(icon);
                    }

                    if (icons.Count >= CollagePlanner.PerCollage)
                    {
                        break;
                    }
                }

                if (icons.Count >= CollagePlanner.PerCollage)
                {
                    break;
                }
            }

            return await CollageAsync(services, "TV IPTV", CollageFit.Contain, icons, timeout.Token).ConfigureAwait(false);
        }
        catch (XtreamException ex)
        {
            _logger.LogDebug("No TV IPTV tab collage ({Reason})", ex.Message);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Hit RootCollageTimeout: the tab opens with no thumbnail this time; a warm cache makes the next open instant.
            _logger.LogDebug("TV IPTV tab thumbnail timed out after {Seconds}s; opening the tab without it", RootCollageTimeout.TotalSeconds);
            return null;
        }
    }

    /// <summary>One catalog's collages, most specific first (see <see cref="CollagePlanner"/>).</summary>
    private sealed record CatalogCollages(
        IReadOnlyList<CollageImage> Newest,
        IReadOnlyList<IReadOnlyList<string>> Genres,
        IReadOnlyList<string> Todo,
        IReadOnlyList<string> Years,
        IReadOnlyList<string> Catalog,
        IReadOnlySet<string> Used);

    /// <summary>
    /// Genres pick first (the least-shared ones before "Animación"-like catch-alls), then "Todo", then "Por año",
    /// then the catalog's own tile in Descubrir -- each from its own candidates, skipping what a more specific folder
    /// took. "Por año" draws on the newest titles rather than its year folders: those would be ~37 more portal calls
    /// per catalog on every Descubrir open.
    /// </summary>
    private async Task<CatalogCollages> CatalogCollagesAsync(PortalitoServices services, int catalogIndex, CancellationToken cancellationToken)
    {
        var catalogCode = services.Catalogs.Entries[catalogIndex].Code;
        var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
        var newestTask = PostersOrNoneAsync(services, catalogCode, null, null, cancellationToken);
        var byGenre = await Task.WhenAll(vocabulary.Tags.Select(t => PostersOrNoneAsync(services, catalogCode, t, null, cancellationToken))).ConfigureAwait(false);
        var newest = await newestTask.ConfigureAwait(false);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var genres = CollagePlanner.PickAll(byGenre, used);
        var todo = CollagePlanner.Pick(newest, used);
        var years = CollagePlanner.Pick(newest, used);
        var catalog = CollagePlanner.Pick(newest, used);
        return new CatalogCollages(newest, genres, todo, years, catalog, used);
    }

    /// <summary>Every catalog's collages; a catalog the portal won't plan (no filter vocabulary) gets name-only tiles.</summary>
    private Task<CatalogCollages[]> AllCatalogCollagesAsync(PortalitoServices services, CancellationToken cancellationToken)
        => Task.WhenAll(Enumerable.Range(0, services.Catalogs.Entries.Count).Select(async i =>
        {
            try
            {
                return await CatalogCollagesAsync(services, i, cancellationToken).ConfigureAwait(false);
            }
            catch (PortalException ex)
            {
                _logger.LogDebug("No collages for catalog {Catalog} ({Reason})", services.Catalogs.Entries[i].Code, ex.Message);
                var none = Array.Empty<string>();
                return new CatalogCollages(Array.Empty<CollageImage>(), Array.Empty<IReadOnlyList<string>>(), none, none, none, new HashSet<string>());
            }
        }));

    /// <summary>The "Descubrir" root: one folder per Portalito catalog (Películas/Series/Infantil/Anime), each a collage
    /// of that catalog's own titles not already shown by its genres.</summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> DiscoverCatalogFoldersAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        var plans = await AllCatalogCollagesAsync(services, cancellationToken).ConfigureAwait(false);
        var images = await Task.WhenAll(services.Catalogs.Entries.Select((c, i) => CollageAsync(services, c.Label, CollageFit.Cover, plans[i].Catalog, cancellationToken))).ConfigureAwait(false);
        return services.Catalogs.Entries
            .Select((c, i) => Folder(VodItemId.Catalog(i).ToString(), c.Label, ChannelFolderType.Container, images[i]))
            .ToList();
    }

    /// <summary>One catalog's own folders: "Todo", one per genre, and "Por año" -- each a collage of its own titles.</summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> CatalogFoldersAsync(PortalitoServices services, int catalogIndex, CancellationToken cancellationToken)
    {
        var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
        var plan = await CatalogCollagesAsync(services, catalogIndex, cancellationToken).ConfigureAwait(false);

        var entries = new List<(string Id, string Label, IReadOnlyList<string> Images)> { (VodItemId.FilterAll(catalogIndex).ToString(), "Todo", plan.Todo) };
        for (var i = 0; i < vocabulary.Tags.Count; i++)
        {
            entries.Add((VodItemId.FilterGenre(catalogIndex, i).ToString(), GenreLabels.ToSpanish(vocabulary.Tags[i]), plan.Genres[i]));
        }

        entries.Add((VodItemId.FilterYears(catalogIndex).ToString(), "Por año", plan.Years));
        var images = await Task.WhenAll(entries.Select(e => CollageAsync(services, e.Label, CollageFit.Cover, e.Images, cancellationToken))).ConfigureAwait(false);
        return entries.Select((e, i) => Folder(e.Id, e.Label, ChannelFolderType.Container, images[i])).ToList();
    }

    /// <summary>
    /// A filtered listing: "years" lists one folder per year (from the shared filter vocabulary); anything else
    /// ("all", "g&lt;tag index&gt;", "y&lt;year&gt;") fetches that one filtered page from Portalito's own catalog and
    /// maps it -- movies play directly; series-type entries (one per season, e.g. "Reacher T4") are grouped by
    /// show so the listing shows one folder per show, not one per season (see <see cref="GroupCatalogItems"/>).
    /// </summary>
    private async Task<ChannelItemResult> FilterItemsAsync(PortalitoServices services, int catalogIndex, string filter, PageWindow window, CancellationToken cancellationToken)
    {
        if (filter == "years")
        {
            var yearsCatalogCode = services.Catalogs.Entries[catalogIndex].Code;
            var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
            var candidates = await Task.WhenAll(vocabulary.Years.Select(y => PostersOrNoneAsync(services, yearsCatalogCode, null, y, cancellationToken))).ConfigureAwait(false);
            var byYear = CollagePlanner.PickAll(candidates, new HashSet<string>(StringComparer.Ordinal));
            var labels = vocabulary.Years.Select(y => y.ToString(CultureInfo.InvariantCulture)).ToList();
            var images = await Task.WhenAll(labels.Select((label, i) => CollageAsync(services, label, CollageFit.Cover, byYear[i], cancellationToken))).ConfigureAwait(false);
            var years = vocabulary.Years
                .Select((y, i) => Folder(VodItemId.FilterYear(catalogIndex, y).ToString(), labels[i], ChannelFolderType.Container, images[i]))
                .ToArray();
            return Slice(years, window);
        }

        string? tag = null;
        int? year = null;
        if (filter.Length > 1 && filter[0] == 'y' && int.TryParse(filter.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear))
        {
            year = parsedYear;
        }
        else if (filter.Length > 1 && filter[0] == 'g' && int.TryParse(filter.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var tagIndex))
        {
            var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
            tag = tagIndex >= 0 && tagIndex < vocabulary.Tags.Count ? vocabulary.Tags[tagIndex] : null;
        }
        else if (filter != "all")
        {
            throw new ArgumentException($"Unrecognised filter selector '{filter}'.", nameof(filter));
        }

        var catalogCode = services.Catalogs.Entries[catalogIndex].Code;
        // A year folder lists the whole year (and is what the search index walks); "Todo" and genres stay at the
        // newest 200 -- the whole catalog in one folder would be tens of thousands of items.
        var content = year is not null
            ? await services.Catalogs.ListAllAsync(services.Portal, catalogCode, tag, year, cancellationToken).ConfigureAwait(false)
            : await services.Catalogs.ListAsync(services.Portal, catalogCode, tag, year, cancellationToken).ConfigureAwait(false);
        return await MapListingAsync(services, content, window, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Maps raw portal items to playable movies and per-show folders, fills blanks from TMDB, and pages.</summary>
    private async Task<ChannelItemResult> MapListingAsync(PortalitoServices services, IReadOnlyList<JsonObject> content, PageWindow window, CancellationToken cancellationToken)
        => Slice(await MapAsync(services, content, null, cancellationToken).ConfigureAwait(false), window);

    /// <summary>
    /// A Destacado row's listing: mapped like any other, then its ratings written onto the titles Jellyfin already saved
    /// (see <see cref="SaveRatingsAsync"/>), since the row is ordered by them.
    /// </summary>
    private async Task<ChannelItemResult> FeaturedListingAsync(PortalitoServices services, IReadOnlyList<JsonObject> content, IReadOnlyList<double?>? ratings, PageWindow window, CancellationToken cancellationToken)
    {
        var items = await MapAsync(services, content, ratings, cancellationToken).ConfigureAwait(false);
        await SaveRatingsAsync(items, cancellationToken).ConfigureAwait(false);
        return Slice(items, window);
    }

    /// <param name="ratings">Ratings that win over the portal's own score, parallel to <paramref name="content"/>; null for none.</param>
    private async Task<IReadOnlyList<ChannelItemInfo>> MapAsync(PortalitoServices services, IReadOnlyList<JsonObject> content, IReadOnlyList<double?>? ratings, CancellationToken cancellationToken)
    {
        var grouped = GroupCatalogItems(content, services.Signer, _runtimes, _shows, ratings);
        IReadOnlyCollection<ChannelItemInfo> renamed = Array.Empty<ChannelItemInfo>();
        if (services.Tmdb is { } tmdb)
        {
            await FillBlanksFromTmdbAsync(tmdb, grouped, cancellationToken).ConfigureAwait(false);
        }

        // The TitleNames setting applies with or without a TMDB key; TMDB lookups only with one.
        (grouped, renamed) = await WithLatinNamesAsync(services.Tmdb, grouped, cancellationToken).ConfigureAwait(false);

        // Done after the TMDB fill so a year it supplied counts too. Only series: the portal carries a show and its
        // remake or live-action adaptation under the same title (the 1999 "One Piece" anime and the 2023 Netflix
        // live-action both list as "One Piece"), and the year on the folder is what tells them apart in browse and in
        // Jellyfin's global search. The name used for TMDB matching was already captured in each row's TitleQuery, so
        // the suffix is display-only. Movies keep their bare title.
        foreach (var (item, query) in grouped)
        {
            if (query.IsSeries && item.ProductionYear is { } year)
            {
                item.Name = SeasonGrouping.WithYear(item.Name, year);
            }
        }

        // A renamed series left out of the listing for its Spanish twin gets its year too, as the twin did.
        var listed = grouped.Select(g => g.Item).ToHashSet();
        foreach (var item in renamed.Where(r => !listed.Contains(r) && r.Type == ChannelItemType.Folder))
        {
            if (item.ProductionYear is { } year)
            {
                item.Name = SeasonGrouping.WithYear(item.Name, year);
            }
        }

        // Their final names (a series' with its year) onto the titles Jellyfin already saved.
        if (renamed.Count > 0)
        {
            await SaveNamesAsync(renamed, cancellationToken).ConfigureAwait(false);
        }

        return grouped.Select(g => g.Item).ToList();
    }

    /// <summary>
    /// Gives the titles Jellyfin already saved the ratings this listing has for them. Jellyfin copies a channel item's
    /// <c>CommunityRating</c> only when it first creates the item (v10.11 <c>ChannelManager.GetChannelItemEntityAsync</c>),
    /// and Destacado rows are sorted by it: a title first saved without a score -- the portal often sends none -- would
    /// otherwise sort last for good, and one whose TMDB rating moved would keep the old one. Only changed titles are
    /// written; a failure leaves that title's order as it was and never breaks the listing.
    /// </summary>
    private async Task SaveRatingsAsync(IReadOnlyList<ChannelItemInfo> items, CancellationToken cancellationToken)
    {
        if (_library is null)
        {
            return;
        }

        var failed = 0;
        foreach (var item in items)
        {
            if (item.CommunityRating is not { } rating)
            {
                continue;
            }

            try
            {
                // Same id Jellyfin gives the item (see GiveItemRuntimeAsync); a row lists movies and show folders.
                var type = item.Type == ChannelItemType.Folder ? typeof(MediaBrowser.Controller.Entities.TV.Series) : typeof(MediaBrowser.Controller.Entities.Movies.Movie);
                if (_library.GetItemById(_library.GetNewItemId(item.Id + Name + "16", type)) is { } saved && saved.CommunityRating != rating)
                {
                    saved.CommunityRating = rating;
                    await saved.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (failed++ == 0)
                {
                    _logger.LogWarning(ex, "Couldn't save the rating of {Item}; it keeps its old place in its Destacado row", item.Id);
                }
            }
        }
    }

    /// <summary>
    /// The "Destacado" root's curated rows: Estrenos of the newest year (Películas, Series, Anime del momento) and
    /// Mejor valoradas (Películas, Series, Anime). Each is a folder that opens to a grid -- Jellyfin channels can't
    /// draw horizontal rails. The score-sorted "Mejor valoradas" listings aren't fetched here (that's several portal
    /// pages); the row's own collage uses the catalog's newest posters, and the ranking happens when it's opened.
    /// </summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> DestacadoFoldersAsync(PortalitoServices services, CancellationToken cancellationToken)
    {
        if (services.Discovery is { } discovery)
        {
            return await TmdbRowFoldersAsync(services, discovery, cancellationToken).ConfigureAwait(false);
        }

        var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
        var year = vocabulary.Years.DefaultIfEmpty(DateTime.UtcNow.Year).Max();

        // (catalog index, mode, label). Anime uses friendlier labels than "Estrenos {year} · Anime". Only the rows whose
        // catalog is configured: these assume the movies/series/kids/anime order, and with fewer than four catalogs the
        // anime rows used to throw and take the whole Destacado folder down.
        var rows = new[]
        {
            (Catalog: 0, Mode: "estrenos", Label: $"Estrenos {year} · Películas"),
            (Catalog: 1, Mode: "estrenos", Label: $"Estrenos {year} · Series"),
            (Catalog: 3, Mode: "estrenos", Label: "Anime del momento"),
            (Catalog: 0, Mode: "top", Label: "Películas mejor valoradas"),
            (Catalog: 1, Mode: "top", Label: "Series mejor valoradas"),
            (Catalog: 3, Mode: "top", Label: "Anime mejor valorado"),
        }.Where(r => r.Catalog < services.Catalogs.Entries.Count).ToArray();

        // Collage posters: an "estrenos" row shows its own newest-year titles; a "top" row uses the catalog's newest
        // (the real ranking is deferred to opening the row), both one small cached call. Those overlap heavily (this
        // year's titles ARE the catalog's newest), so the rows are planned together like any sibling folders: each
        // takes titles the others haven't, and a show counts once within a collage.
        var posters = await Task.WhenAll(rows.Select(r =>
            PostersOrNoneAsync(services, services.Catalogs.Entries[r.Catalog].Code, null, r.Mode == "estrenos" ? year : (int?)null, cancellationToken))).ConfigureAwait(false);
        var picks = CollagePlanner.PickAll(posters, new HashSet<string>(StringComparer.Ordinal));
        var images = await Task.WhenAll(rows.Select((r, i) =>
            CollageAsync(services, r.Label, CollageFit.Cover, picks[i], cancellationToken))).ConfigureAwait(false);

        return rows.Select((r, i) => Folder(VodItemId.Row(r.Catalog, r.Mode).ToString(), r.Label, ChannelFolderType.Container, images[i])).ToList();
    }

    /// <summary>
    /// The configured TMDB rows as "Destacado" folders. Their collages use the TMDB list's own posters (cheap: no portal
    /// search needed just for a thumbnail); opening a row is what reconciles it with the portal.
    /// </summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> TmdbRowFoldersAsync(PortalitoServices services, DiscoveryBrowser discovery, CancellationToken cancellationToken)
    {
        var entries = await Task.WhenAll(discovery.Rows.Select((_, i) => TmdbEntriesOrNoneAsync(discovery, i, cancellationToken))).ConfigureAwait(false);
        var posters = entries
            .Select(list => (IReadOnlyList<CollageImage>)list
                .Where(e => e.PosterUrl is not null)
                .Select(e => new CollageImage(CollageImage.KeyFor(e.Title ?? e.EnglishTitle ?? e.Id), e.PosterUrl!))
                .ToList())
            .ToList();
        var picks = CollagePlanner.PickAll(posters, new HashSet<string>(StringComparer.Ordinal));
        var images = await Task.WhenAll(discovery.Rows.Select((r, i) =>
            CollageAsync(services, r.Label, CollageFit.Cover, picks[i], cancellationToken))).ConfigureAwait(false);

        return discovery.Rows.Select((r, i) => Folder(VodItemId.Row(DiscoveryBrowser.RowKey(r.Label), TmdbRowMode).ToString(), r.Label, ChannelFolderType.Container, images[i])).ToList();
    }

    /// <summary>A row's TMDB list, or none if TMDB won't answer -- a thumbnail must not break the listing.</summary>
    private async Task<IReadOnlyList<TmdbEntry>> TmdbEntriesOrNoneAsync(DiscoveryBrowser discovery, int rowIndex, CancellationToken cancellationToken)
    {
        try
        {
            return await discovery.EntriesAsync(rowIndex, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug("No TMDB list for row {Row} ({Reason})", discovery.Rows[rowIndex].Label, ex.Message);
            return Array.Empty<TmdbEntry>();
        }
    }

    /// <summary>A TMDB row's portal titles; empty (not an error) when the row no longer exists or TMDB is unreachable.</summary>
    private async Task<ChannelItemResult> TmdbRowItemsAsync(PortalitoServices services, int rowKey, PageWindow window, CancellationToken cancellationToken)
    {
        if (services.Discovery is not { } discovery || discovery.IndexOfRow(rowKey) is not (>= 0 and var rowIndex))
        {
            return Slice(Array.Empty<ChannelItemInfo>(), window);
        }

        var mode = services.PlaybackSource;

        // IPTV-first (IptvOnly / IptvThenPortal): build the row from the IPTV source. IptvOnly keeps the IPTV result
        // even when empty; IptvThenPortal falls through to the portal when nothing matched.
        if (mode is Configuration.PlaybackSourceMode.IptvOnly or Configuration.PlaybackSourceMode.IptvThenPortal && services.Xtream is not null)
        {
            var iptv = await XtreamRowItemsAsync(services, discovery, rowIndex, cancellationToken).ConfigureAwait(false);
            if (iptv.Count > 0 || mode == Configuration.PlaybackSourceMode.IptvOnly)
            {
                return Slice(iptv, window);
            }
        }

        IReadOnlyList<RowTitle> titles = Array.Empty<RowTitle>();
        var portalFailed = false;
        try
        {
            titles = await discovery.RowAsync(services.Portal, rowIndex, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Portal.PortalException or HttpRequestException or System.Text.Json.JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Includes the portal being down / version-gated (PortalException): don't error the row, fall back to IPTV below.
            portalFailed = true;
            _logger.LogWarning("TMDB row {Row} couldn't be built from the portal ({Reason})", discovery.Rows[rowIndex].Label, ex.Message);
        }

        // The portal returned nothing (or failed) and IPTV is allowed as a backup: fill the row from IPTV instead.
        if ((titles.Count == 0 || portalFailed)
            && mode is Configuration.PlaybackSourceMode.PortalThenIptv or Configuration.PlaybackSourceMode.Auto or Configuration.PlaybackSourceMode.IptvThenPortal
            && services.Xtream is not null)
        {
            var iptv = await XtreamRowItemsAsync(services, discovery, rowIndex, cancellationToken).ConfigureAwait(false);
            if (iptv.Count > 0)
            {
                return Slice(iptv, window);
            }
        }

        // TMDB's rating wins over the portal's score, so most of a row sorts on the one scale.
        return await FeaturedListingAsync(services, titles.Select(t => t.Item).ToList(), titles.Select(t => t.Rating).ToList(), window, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds a Destacado row from the IPTV source: each TMDB title matched to an IPTV movie or series.</summary>
    private async Task<IReadOnlyList<ChannelItemInfo>> XtreamRowItemsAsync(PortalitoServices services, DiscoveryBrowser discovery, int rowIndex, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream)
        {
            return Array.Empty<ChannelItemInfo>();
        }

        IReadOnlyList<Metadata.TmdbEntry> entries;
        try
        {
            entries = await discovery.EntriesAsync(rowIndex, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning("IPTV row {Row}: TMDB list couldn't be read ({Reason})", discovery.Rows[rowIndex].Label, ex.Message);
            return Array.Empty<ChannelItemInfo>();
        }

        // Matching is dictionary lookups against the (cached) IPTV indexes -- no per-title network call -- so a simple
        // sequential pass is fine. The first access builds the indexes once (shared via SingleFlight).
        var items = new List<ChannelItemInfo>(entries.Count);
        foreach (var entry in entries)
        {
            if (await XtreamItemForEntryAsync(xtream, entry, cancellationToken).ConfigureAwait(false) is { } item)
            {
                items.Add(item);
            }

            if (items.Count >= DiscoveryBrowser.RowCap)
            {
                break;
            }
        }

        return items;
    }

    /// <summary>A playable IPTV item (movie) or a show folder for a TMDB row entry, or null when the IPTV source lacks it.</summary>
    private static async Task<ChannelItemInfo?> XtreamItemForEntryAsync(XtreamCatalog xtream, Metadata.TmdbEntry entry, CancellationToken cancellationToken)
    {
        if (entry.IsSeries)
        {
            if (!int.TryParse(entry.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var tmdbId)
                || await xtream.FindSeriesIdByTmdbAsync(tmdbId, cancellationToken).ConfigureAwait(false) is not { } seriesId)
            {
                return null;
            }

            var name = entry.Title ?? entry.EnglishTitle ?? entry.OriginalTitle ?? entry.Id;
            var item = new ChannelItemInfo
            {
                Id = VodItemId.XtreamShow(seriesId.ToString(CultureInfo.InvariantCulture)).ToString(),
                Name = entry.Year is { } y ? SeasonGrouping.WithYear(name, y) : name,
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
            };
            ApplyTmdbEntry(item, entry);
            return item;
        }

        var title = entry.Title ?? entry.EnglishTitle ?? entry.OriginalTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var match = await xtream.FindMovieAsync(title, entry.Year, cancellationToken).ConfigureAwait(false)
                    ?? (entry.EnglishTitle is { } en ? await xtream.FindMovieAsync(en, entry.Year, cancellationToken).ConfigureAwait(false) : null)
                    ?? (entry.OriginalTitle is { } og ? await xtream.FindMovieAsync(og, entry.Year, cancellationToken).ConfigureAwait(false) : null);
        if (match is null)
        {
            return null;
        }

        var movie = new ChannelItemInfo
        {
            Id = VodItemId.XtreamMovie(match.StreamId.ToString(CultureInfo.InvariantCulture), NormalizeExt(match.ContainerExtension)).ToString(),
            Name = title,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Movie,
            ProductionYear = entry.Year,
        };
        ApplyTmdbEntry(movie, entry);
        return movie;
    }

    /// <summary>Puts the TMDB entry's poster and rating on an item (TMDB posters hotlink fine, unlike the portal CDN's).</summary>
    private static void ApplyTmdbEntry(ChannelItemInfo item, Metadata.TmdbEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.PosterUrl))
        {
            item.ImageUrl = entry.PosterUrl;
        }

        if (entry.Rating is { } rating and > 0)
        {
            item.CommunityRating = (float)rating;
        }
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> XtreamShowSeasonsAsync(PortalitoServices services, string seriesIdText, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream || !int.TryParse(seriesIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var seriesId))
        {
            return Array.Empty<ChannelItemInfo>();
        }

        var episodes = await xtream.EpisodesAsync(seriesId, cancellationToken).ConfigureAwait(false);
        return episodes
            .Select(e => e.Season)
            .Distinct()
            .OrderBy(s => s)
            .Select(s => new ChannelItemInfo
            {
                Id = VodItemId.XtreamSeason(seriesIdText, s).ToString(),
                Name = $"Temporada {s.ToString(CultureInfo.InvariantCulture)}",
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
                IndexNumber = s,
            })
            .ToList();
    }

    private async Task<IReadOnlyList<ChannelItemInfo>> XtreamSeasonEpisodesAsync(PortalitoServices services, string seriesIdText, string seasonText, CancellationToken cancellationToken)
    {
        if (services.Xtream is not { } xtream
            || !int.TryParse(seriesIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var seriesId)
            || !int.TryParse(seasonText, NumberStyles.None, CultureInfo.InvariantCulture, out var season))
        {
            return Array.Empty<ChannelItemInfo>();
        }

        var episodes = await xtream.EpisodesAsync(seriesId, cancellationToken).ConfigureAwait(false);
        return episodes
            .Where(e => e.Season == season)
            .OrderBy(e => e.Episode)
            .Select(e => new ChannelItemInfo
            {
                Id = VodItemId.XtreamEpisode(seriesIdText, e.Id).ToString(),
                Name = string.IsNullOrWhiteSpace(e.Title) ? $"Episodio {e.Episode.ToString(CultureInfo.InvariantCulture)}" : e.Title,
                Type = ChannelItemType.Media,
                MediaType = ChannelMediaType.Video,
                ContentType = ChannelMediaContentType.Episode,
                IndexNumber = e.Episode,
                ParentIndexNumber = season,
            })
            .ToList();
    }

    /// <summary>One curated row's titles: "estrenos" = the newest of the newest year; "top" = the best-rated recent.</summary>
    private async Task<ChannelItemResult> RowItemsAsync(PortalitoServices services, int catalogIndex, string mode, PageWindow window, CancellationToken cancellationToken)
    {
        var code = services.Catalogs.Entries[catalogIndex].Code;
        IReadOnlyList<JsonObject> content;
        if (mode == "top")
        {
            content = await services.Catalogs.TopRatedAsync(services.Portal, code, cancellationToken).ConfigureAwait(false);
        }
        else if (mode == "estrenos")
        {
            var vocabulary = await services.Catalogs.VocabularyAsync(services.Portal, cancellationToken).ConfigureAwait(false);
            var year = vocabulary.Years.DefaultIfEmpty(DateTime.UtcNow.Year).Max();
            content = await services.Catalogs.ListAsync(services.Portal, code, tag: null, year: year, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new ArgumentException($"Unrecognised row mode '{mode}'.", nameof(mode));
        }

        return await FeaturedListingAsync(services, content, null, window, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Shows titles the portal files under a Portuguese name by their Latin American one (<see cref="LatinNames"/>):
    /// known ones at once, new ones looked up within <see cref="TmdbBudget"/> (the rest on a later listing). A renamed
    /// title whose Spanish-named copy is in the same listing is left out, so the title shows once.
    /// </summary>
    private async Task<(IReadOnlyList<(ChannelItemInfo Item, TitleQuery Query)> Listing, IReadOnlyCollection<ChannelItemInfo> Renamed)> WithLatinNamesAsync(TmdbClient? tmdb, IReadOnlyList<(ChannelItemInfo Item, TitleQuery Query)> listing, CancellationToken cancellationToken)
    {
        var overrides = LatinNames.CurrentOverrides();
        var unknown = listing
            .Where(g => LatinNames.Override(overrides, g.Query.Title) is null)
            .Where(g => LatinNames.MaybePortuguese(g.Query.Title) && !_latinNames.TryGet(LatinNames.KeyFor(g.Query.IsSeries, g.Query.Title, g.Query.Year), out _))
            .Select(g => g.Query)
            .ToList();
        if (tmdb is not null && unknown.Count > 0)
        {
            // Waited for up to TMDB's budget; what's left goes on in the background and reaches the next listing.
            var lookups = _latinNames.LookUpAsync(unknown, query => LatinNameAsync(tmdb, query));
            await Task.WhenAny(lookups, Task.Delay(TmdbBudget, cancellationToken)).ConfigureAwait(false);
        }

        var renamed = new HashSet<ChannelItemInfo>();
        foreach (var (item, query) in listing)
        {
            // The TitleNames setting first, then what TMDB gave.
            var shown = LatinNames.Override(overrides, query.Title);
            if (shown is null && _latinNames.TryGet(LatinNames.KeyFor(query.IsSeries, query.Title, query.Year), out var learned))
            {
                shown = learned;
            }

            if (shown is not null && shown != item.Name)
            {
                item.Name = shown;
                renamed.Add(item);
            }
        }

        if (renamed.Count == 0)
        {
            return (listing, renamed);
        }

        // The portal's Spanish-named copy of a renamed title, when it's in the listing too, is the one kept.
        string Key((ChannelItemInfo Item, TitleQuery Query) g) => (g.Query.IsSeries ? "s|" : "m|") + TmdbMatching.Normalize(g.Item.Name) + "|" + (g.Item.ProductionYear ?? g.Query.Year);
        var spanish = listing.Where(g => !renamed.Contains(g.Item)).Select(Key).ToHashSet(StringComparer.Ordinal);
        return (listing.Where(g => !renamed.Contains(g.Item) || !spanish.Contains(Key(g))).ToList(), renamed);
    }

    /// <summary>
    /// Gives the titles Jellyfin already saved their Latin American name: it copies a channel item's name only when it
    /// first creates it (folders aside), so a title saved under its Portuguese name -- in search, "Continuar viendo" --
    /// would keep it. Includes a copy left out of the listing for its Spanish twin, which search can still find.
    /// </summary>
    private async Task SaveNamesAsync(IEnumerable<ChannelItemInfo> items, CancellationToken cancellationToken)
    {
        if (_library is null)
        {
            return;
        }

        var failed = 0;
        foreach (var item in items)
        {
            try
            {
                // Same id Jellyfin gives the item (see SaveRatingsAsync).
                var type = item.Type == ChannelItemType.Folder ? typeof(MediaBrowser.Controller.Entities.TV.Series) : typeof(MediaBrowser.Controller.Entities.Movies.Movie);
                if (_library.GetItemById(_library.GetNewItemId(item.Id + Name + "16", type)) is { } saved && !string.Equals(saved.Name, item.Name, StringComparison.Ordinal))
                {
                    saved.Name = item.Name;
                    saved.ForcedSortName = null;
                    await saved.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (failed++ == 0)
                {
                    _logger.LogWarning(ex, "Couldn't save the Latin American name of {Item}; it keeps the portal's for now", item.Id);
                }
            }
        }
    }

    /// <summary>A title's Latin American name, or null to keep the portal's (see <see cref="TmdbClient.LatinTitle"/>).</summary>
    private static async Task<string?> LatinNameAsync(TmdbClient tmdb, TitleQuery query)
    {
        var info = await tmdb.LookupAsync(query, CancellationToken.None).ConfigureAwait(false);
        var portuguese = info?.Id is { } id && TmdbClient.NeedsPortuguese(query.Title, info)
            ? await tmdb.PortugueseTitleAsync(id, query.IsSeries, CancellationToken.None).ConfigureAwait(false)
            : null;
        var latin = TmdbClient.LatinTitle(query.Title, info, portuguese);

        // Not matched in Spanish (or matched as the same name): found by its Portuguese name instead, which it then is.
        if (latin == query.Title && await tmdb.LookupByPortugueseAsync(query, CancellationToken.None).ConfigureAwait(false) is { } found)
        {
            latin = TmdbClient.LatinTitle(query.Title, found, query.Title);
        }

        return latin == query.Title ? null : latin;
    }

    /// <summary>
    /// Fills a listing's blank synopses and missing posters from TMDB, never touching a field Portalito did send. Bounded:
    /// at most <see cref="TmdbConcurrency"/> lookups at a time and <see cref="TmdbBudget"/> per listing -- whatever
    /// isn't looked up in time stays blank for now (TMDB answers are cached, so the next listing gets further).
    /// </summary>
    private async Task FillBlanksFromTmdbAsync(TmdbClient tmdb, IReadOnlyList<(ChannelItemInfo Item, TitleQuery Query)> listing, CancellationToken cancellationToken)
    {
        // Only a blank synopsis or missing poster is worth a lookup (the portal leaves those blank most often). Year
        // and rating are filled opportunistically when we're already looking one up, never on their own -- the portal
        // omits score constantly, and triggering a lookup for that alone would blow the budget.
        var wanting = listing.Where(g => g.Item.Overview is null || g.Item.ImageUrl is null).ToList();
        if (wanting.Count == 0)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TmdbBudget);
        using var slots = new SemaphoreSlim(TmdbConcurrency);
        var failures = 0;
        await Task.WhenAll(wanting.Select(async g =>
        {
            try
            {
                await slots.WaitAsync(budget.Token).ConfigureAwait(false);
                try
                {
                    if (await tmdb.LookupAsync(g.Query, budget.Token).ConfigureAwait(false) is { } info)
                    {
                        g.Item.Overview ??= info.Overview;
                        g.Item.ImageUrl ??= info.PosterUrl;
                        g.Item.ProductionYear ??= info.Year;
                        g.Item.CommunityRating ??= (float?)info.Rating;
                    }
                }
                finally
                {
                    slots.Release();
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Out of budget: this one stays blank for now.
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
            {
                Interlocked.Increment(ref failures);
            }
        })).ConfigureAwait(false);

        if (failures > 0)
        {
            _logger.LogWarning("TMDB fallback: {Failures} of {Count} lookups failed", failures, wanting.Count);
        }
    }

    /// <summary>
    /// Movies map straight to a playable item; series-type entries (one raw item per season) are grouped by
    /// <see cref="SeasonGrouping.WithoutSeason"/> so the listing shows one folder per SHOW, in first-seen (i.e.
    /// portal, newest-first) order -- not one per season. The show folder's own seasons are resolved separately,
    /// from the authoritative <c>sameSeasonSeriesList</c> (see <see cref="ShowSeasonsAsync"/>), not from whatever
    /// happened to appear in this one filtered/paged listing.
    /// </summary>
    /// <param name="ratings">Ratings that win over the portal's own score, parallel to <paramref name="content"/>; null for none.</param>
    private static IReadOnlyList<(ChannelItemInfo Item, TitleQuery Query)> GroupCatalogItems(IReadOnlyList<JsonObject> content, ProxyUrlSigner signer, RuntimeStore runtimes, ShowIndex shows, IReadOnlyList<double?>? ratings)
    {
        var items = new List<(ChannelItemInfo Item, TitleQuery Query)>();
        var seenShows = new HashSet<string>();
        for (var i = 0; i < content.Count; i++)
        {
            var c = content[i];
            var rating = ratings?[i] is { } r ? (float)r : (float?)null;
            var contentId = PortalJson.Str(c["contentId"]);
            if (!VodItemId.IsSafePart(contentId))
            {
                continue;
            }

            var name = PortalJson.Str(c["name"]) ?? contentId!;
            var programType = PortalJson.Str(c["programType"]) ?? string.Empty;
            // keyWords carries the IMDb id on the payloads that include it (reliably on v4/getItemData detail; the
            // filterByContent listing may omit it, in which case ImdbId is null and TMDB matching falls back to title).
            var imdb = PortalJson.ImdbId(c["keyWords"]);
            if (!SeriesTypes.Contains(programType))
            {
                var movie = new ChannelItemInfo
                {
                    Id = VodItemId.Movie(contentId!).ToString(),
                    Name = name,
                    Type = ChannelItemType.Media,
                    MediaType = ChannelMediaType.Video,
                    ContentType = ChannelMediaContentType.Movie,
                };
                ApplyMetadata(movie, c, signer);
                movie.CommunityRating = rating ?? movie.CommunityRating;
                ApplyRuntime(movie, contentId!, c, runtimes);
                items.Add((movie, new TitleQuery(name, PortalJson.NonBlank(c["alias"]), movie.ProductionYear, IsSeries: false, imdb)));
                continue;
            }

            // Every season is remembered under the show's name key, the show's id in every listing (see ShowIndex).
            var showKey = shows.Remember(name, contentId!);
            if (!seenShows.Add(showKey))
            {
                continue;
            }

            var show = Folder(VodItemId.Show(showKey).ToString(), SeasonGrouping.StripSeasonForDisplay(name), ChannelFolderType.Series);
            ApplyMetadata(show, c, signer);
            show.CommunityRating = rating ?? show.CommunityRating;

            // A season's name and alias carry its season marker ("... T2", "... S2"); TMDB knows the show.
            var alias = PortalJson.NonBlank(c["alias"]) is { } a ? SeasonGrouping.StripSeasonForDisplay(a) : null;
            items.Add((show, new TitleQuery(show.Name, alias, show.ProductionYear, IsSeries: true, imdb)));
        }

        return items;
    }

    /// <summary>
    /// A show's seasons, from the authoritative <c>sameSeasonSeriesList</c> (every season's own contentId --
    /// measured live 2026-09-23) rather than from whichever seasons happened to appear in a filtered listing.
    /// Each season is a <see cref="VodItemKind.ShowSeason"/> folder listing its episodes.
    /// </summary>
    private async Task<ChannelItemResult> ShowSeasonsAsync(PortalitoServices services, string showId, PageWindow window, CancellationToken cancellationToken)
    {
        // A name key (the current ids) opens through any season the listings saw; a legacy id is itself a season.
        string contentId;
        if (!ShowIndex.IsKey(showId))
        {
            contentId = showId;
        }
        else if (_shows.TryGet(showId, out var known) && known.SeasonIds.Count > 0)
        {
            contentId = known.SeasonIds[0];
        }
        else
        {
            _logger.LogInformation("Show {Show} isn't in the show index (yet); listing it empty", showId);
            return Slice(Array.Empty<ChannelItemInfo>(), window);
        }

        var detail = (await services.Portal.DetailAsync(contentId, type: "0", cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var asset = detail["assetData"] as JsonObject ?? detail;
        var seasons = PortalJson.Objects(asset["sameSeasonSeriesList"])
            .Select(s => (ContentId: PortalJson.Str(s["contentId"]), SeasonNumber: PortalJson.Int(s["seasonNumber"])))
            .Where(s => VodItemId.IsSafePart(s.ContentId))
            .OrderBy(s => s.SeasonNumber ?? int.MaxValue)
            .ToList();

        if (seasons.Count == 0)
        {
            // No sameSeasonSeriesList (a single-season show, or the field is simply absent): fall back to this
            // content id being the only season, same as a native series folder.
            seasons.Add((contentId, 1));
        }

        var folders = seasons
            .Select(s => Folder(
                VodItemId.ShowSeason(s.ContentId!).ToString(),
                s.SeasonNumber is { } n ? $"Temporada {n}" : "Temporada",
                ChannelFolderType.Season))
            .ToList();
        for (var i = 0; i < folders.Count; i++)
        {
            folders[i].IndexNumber = seasons[i].SeasonNumber;
        }

        return Slice(folders, window);
    }

    private static int ParseCatalogIndex(string primary)
        => int.Parse(primary, NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool HasCatalog(PortalitoServices services, string primary)
        => int.TryParse(primary, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < services.Catalogs.Entries.Count;

    private static ChannelItemInfo? EpisodeItem(ProxyUrlSigner signer, string seriesId, JsonObject episode, SeasonListing season, RuntimeStore runtimes)
    {
        var episodeId = PortalJson.Str(episode["contentId"]);
        if (!VodItemId.IsSafePart(episodeId))
        {
            return null;
        }

        var item = new ChannelItemInfo
        {
            Id = VodItemId.Episode(seriesId, episodeId!).ToString(),
            Name = PortalJson.Str(episode["name"]) ?? episodeId,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Episode,
            IndexNumber = PortalJson.Int(episode["seriesNumber"]),

            // Next Up and episode ordering need the season; Jellyfin only reads these when it first creates the item,
            // so items created before this was set are filled in by SeriesRepairTask.
            ParentIndexNumber = season.SeasonNumber,
            SeriesName = season.ShowName,
        };
        ApplyMetadata(item, episode, signer);
        ApplyRuntime(item, episodeId!, episode, runtimes);
        return item;
    }

    /// <summary>
    /// Gives a movie/episode its runtime, so Jellyfin keeps playback positions (without one it marks the title Played
    /// and drops the position: UserDataManager.UpdatePlayState). Known from an earlier playback's probe, or from the
    /// portal's <c>duration</c> when it sends one (rarely). <c>DateModified</c> = when the runtime was learned: a newer
    /// value is what makes Jellyfin save a changed runtime on an item it already has (ChannelManager forceUpdate).
    /// </summary>
    private static void ApplyRuntime(ChannelItemInfo item, string contentId, JsonObject content, RuntimeStore runtimes)
    {
        if (!runtimes.TryGet(contentId, out var known)
            && RuntimeStore.ParseDuration(PortalJson.Str(content["duration"])) is { } portalTicks
            && runtimes.Set(contentId, portalTicks, DateTime.UtcNow))
        {
            runtimes.TryGet(contentId, out known);
        }

        if (known is not null)
        {
            item.RunTimeTicks = known.Ticks;
            item.DateModified = known.LearnedUtc;
        }
    }

    /// <summary>
    /// Fills in what the portal already sends on every content/episode payload but was previously left blank:
    /// synopsis, year, rating, genres and cast. Absent/blank fields are left null rather than set to an empty
    /// placeholder. <c>description</c> is often empty on the portal's own data (measured live 2026-09-23).
    /// </summary>
    private static void ApplyMetadata(ChannelItemInfo item, JsonObject content, ProxyUrlSigner signer)
    {
        item.ImageUrl = PortalJson.PosterUrl(content) is { } poster ? signer.ImageUrl(poster, MediaSources.ImageUrlValidity) : null;
        item.Overview = PortalJson.NonBlank(content["description"]);
        item.OriginalTitle = PortalJson.NonBlank(content["alias"]);
        item.ProductionYear = PortalJson.Year(content["releaseTime"]);
        if (PortalJson.Str(content["releaseTime"]) is { } releaseTime && DateTime.TryParse(releaseTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var premiere))
        {
            item.PremiereDate = premiere;
        }

        if (PortalJson.Str(content["score"]) is { } scoreText && double.TryParse(scoreText, NumberStyles.Float, CultureInfo.InvariantCulture, out var score) && score > 0)
        {
            item.CommunityRating = (float)score;
        }

        var tags = PortalJson.CommaList(content["tags"]);
        if (tags.Count > 0)
        {
            item.Genres = tags.Select(GenreLabels.ToSpanish).ToList();
        }

        var people = new List<PersonInfo>();
        AddPeople(people, PortalJson.NonBlank(content["director"]), PersonKind.Director);
        AddPeople(people, PortalJson.NonBlank(content["actorDisplay"]), PersonKind.Actor);
        if (people.Count > 0)
        {
            item.People = people;
        }
    }

    private static void AddPeople(List<PersonInfo> people, string? commaSeparatedNames, PersonKind kind)
    {
        if (commaSeparatedNames is null)
        {
            return;
        }

        foreach (var name in commaSeparatedNames.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            people.Add(new PersonInfo { Name = name, Type = kind });
        }
    }

    private static ChannelItemInfo Folder(string id, string name, ChannelFolderType folderType, string? imageUrl = null) => new()
    {
        Id = id,
        Name = name,
        Type = ChannelItemType.Folder,
        FolderType = folderType,
        ImageUrl = imageUrl,
    };

    private static ChannelItemResult Slice(IReadOnlyList<ChannelItemInfo> all, PageWindow window)
        => new()
        {
            Items = all.Skip(window.Start).Take(window.Limit).ToList(),
            TotalRecordCount = all.Count,
        };
}
