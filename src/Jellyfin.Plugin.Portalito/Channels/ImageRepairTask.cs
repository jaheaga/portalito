using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Collage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Channels;

/// <summary>Which saved Portalito items the image repair touches.</summary>
public static class ImageRepair
{
    /// <summary>The folders the plugin draws a collage for: the roots, catalogs, genre/year filters, curated rows, and live categories.</summary>
    public static bool IsCollageFolder(string? externalId)
        => VodItemId.TryParse(externalId, out var id)
            && id.Kind is VodItemKind.Featured or VodItemKind.Row or VodItemKind.Discover or VodItemKind.Catalog or VodItemKind.Filter
                or VodItemKind.LiveRoot or VodItemKind.LiveCategory or VodItemKind.XtreamLiveRoot or VodItemKind.XtreamLiveCategory;

    /// <summary>
    /// A title still pointing straight at a portal CDN instead of through <c>/Portalito/img</c>: those predate the proxy
    /// and Jellyfin can't fetch them. Cleared, so the next listing of its folder sets the proxied one. A TMDB poster (the
    /// fallback for titles the portal sends without one) is fine as it is: treating it as broken deleted every one of
    /// them weekly.
    /// </summary>
    public static bool IsBrokenTitlePoster(string? externalId, string? primaryImagePath)
        => !string.IsNullOrEmpty(primaryImagePath)
            && VodItemId.TryParse(externalId, out _)
            && !IsCollageFolder(externalId)
            && primaryImagePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && !primaryImagePath.Contains("/Portalito/", StringComparison.Ordinal)
            && !primaryImagePath.StartsWith(Metadata.TmdbClient.PosterBase, StringComparison.OrdinalIgnoreCase);

    /// <summary>A live channel whose logo the repair re-applies (an Xtream channel's backfilled logo, or a portal live channel's).</summary>
    public static bool IsLiveChannel(string? externalId)
        => VodItemId.TryParse(externalId, out var id) && id.Kind is VodItemKind.XtreamLiveChannel or VodItemKind.LiveChannel;

    /// <summary>
    /// A saved portal title (movie, show folder, season, episode) whose poster goes through the plugin's own image
    /// proxy (<c>/Portalito/img?u=…</c>). The portal rotates its image CDN domains over time, and Jellyfin copies a
    /// title's poster only when it first saves the item, so a poster saved months ago keeps pointing at a now-retired
    /// host while the same image still lives at <c>/public/images/&lt;id&gt;</c> on the current one. Because the saved
    /// URL is non-null, the TMDB blank-filler never looks at it (it only fills a <em>missing</em> poster), so these
    /// stay broken until this repair re-points them. The upstream URL embedded in the proxy link is returned so the
    /// repair can test its host and, if dead, rewrite it onto a live host (see <see cref="RewriteHost"/>).
    /// </summary>
    public static bool IsHealableTitlePoster(string? externalId, string? primaryImagePath, out Uri upstream)
    {
        upstream = null!;
        return VodItemId.TryParse(externalId, out var id)
            && id.Kind is VodItemKind.Movie or VodItemKind.Show or VodItemKind.ShowSeason or VodItemKind.Episode
            && TryProxiedUpstream(primaryImagePath, out upstream);
    }

    /// <summary>
    /// The upstream CDN URL carried in a <c>/Portalito/img?u=…</c> proxy link's <c>u</c> parameter, or false when the
    /// path is not such a link (a raw hotlink, a TMDB poster, a local file) or carries no valid http(s) <c>u</c>.
    /// </summary>
    public static bool TryProxiedUpstream(string? primaryImagePath, out Uri upstream)
    {
        upstream = null!;
        if (string.IsNullOrEmpty(primaryImagePath)
            || !Uri.TryCreate(primaryImagePath, UriKind.Absolute, out var proxy)
            || !proxy.AbsolutePath.EndsWith("/Portalito/img", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var pair in proxy.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (pair.StartsWith("u=", StringComparison.Ordinal)
                && Uri.TryCreate(Uri.UnescapeDataString(pair[2..]), UriKind.Absolute, out var u)
                && u.Scheme is "http" or "https")
            {
                upstream = u;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The same upstream image URL with its host (and, when present, non-default port) swapped for <paramref name="liveHost"/>.
    /// The portal serves one image at the same <c>/public/images/&lt;id&gt;</c> path on whichever domain is current
    /// (verified live 2026-12-07: ids from a dead host return 200 on the live one), so only the authority changes.
    /// </summary>
    public static Uri RewriteHost(Uri upstream, string liveHost)
        => new UriBuilder(upstream) { Host = liveHost, Port = upstream.IsDefaultPort ? -1 : upstream.Port }.Uri;

    /// <summary>
    /// Whether an exception from one network call is a failure to absorb (try the next item) rather than the run being
    /// stopped. An HttpClient timeout or a linked timeout token surfaces as <see cref="OperationCanceledException"/>
    /// too, so the exception type alone can't tell a stalled CDN from a stop request: only the run's own token can.
    /// </summary>
    public static bool IsFailureNotStop(Exception ex, CancellationToken runToken)
        => ex is not OperationCanceledException || !runToken.IsCancellationRequested;

    /// <summary>
    /// The folders walked to learn every collage folder's and live channel's current image. Besides the collage-folder
    /// roots it descends into the live-category folders (portal and Xtream) to reach the channels themselves, whose logos
    /// are backfilled over time and so drift from the image Jellyfin saved on first browse.
    /// </summary>
    public static bool ShouldOpen(string? externalId)
        => VodItemId.TryParse(externalId, out var id) && id.Kind switch
        {
            VodItemKind.Featured or VodItemKind.Discover or VodItemKind.Catalog
                or VodItemKind.LiveRoot or VodItemKind.LiveCategory
                or VodItemKind.XtreamLiveRoot or VodItemKind.XtreamLiveCategory => true,
            VodItemKind.Filter => id.Secondary == "years",
            _ => false,
        };
}

/// <summary>
/// Puts the current collage on every Portalito folder Jellyfin already saved. Jellyfin's ChannelManager only applies a
/// listed item's image when the saved item has none, so a folder browsed before its thumbnail changed keeps the old
/// one forever -- or, worse, the single child poster Jellyfin's own folder image provider put there (see
/// <see cref="CollageService"/>). Weekly too: a folder's collage follows its newest titles.
/// <para>
/// It swaps each image in one step rather than clearing and re-listing: a folder left without an image, even for the
/// seconds a re-list takes, gets a child's poster from that provider on any refresh that lands in between, and a
/// re-list then leaves it be (measured 2026-09-24: "Anime" reverted that way during a clear-then-re-list repair).
/// </para>
/// </summary>
public sealed class ImageRepairTask : IScheduledTask
{
    private static readonly TimeSpan PauseBetweenFolders = TimeSpan.FromMilliseconds(300);

    // Poster healing fetches only response headers per candidate (OpenImageAsync uses ResponseHeadersRead), so a
    // modest fan-out keeps the CDN happy without the repair dragging. DB writes are serialised afterwards.
    private const int HealConcurrency = 8;

    // How many live hosts a broken poster may be rewritten onto, and how many sample posters confirm a host serves
    // images. Both small: the portal runs essentially one current image CDN, so a broken poster needs one probe and a
    // host is confirmed quickly -- bounding the cost when a candidate host turns out to be unreachable.
    private const int HealTargetHosts = 3;
    private const int HostProbeSamples = 6;

    private readonly IChannelManager _channelManager;
    private readonly IEnumerable<IChannel> _channels;
    private readonly ILibraryManager _libraryManager;
    private readonly IApplicationPaths _paths;
    private readonly CollageService _collages;
    private readonly IPortalitoServicesProvider _services;
    private readonly ILogger<ImageRepairTask> _logger;

    public ImageRepairTask(IChannelManager channelManager, IEnumerable<IChannel> channels, ILibraryManager libraryManager, IApplicationPaths paths, CollageService collages, IPortalitoServicesProvider services, ILogger<ImageRepairTask> logger)
    {
        _channelManager = channelManager;
        _channels = channels;
        _libraryManager = libraryManager;
        _paths = paths;
        _collages = collages;
        _services = services;
        _logger = logger;
    }

    public string Name => "Reparar imágenes Portalito";

    public string Key => "PortalitoImageRepair";

    public string Description => "Vuelve a poner las miniaturas de las carpetas de Portalito (Descubrir, categorías, géneros, años y TV en vivo), los logos de los canales de TV IPTV y quita imágenes rotas.";

    public string Category => "Portalito";

    // Sunday 03:30, just before the catalog index (04:00).
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = new TimeSpan(3, 30, 0).Ticks },
    };

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var channels = await _channelManager.GetChannelsInternalAsync(new ChannelQuery()).ConfigureAwait(false);
        var channel = channels.Items.FirstOrDefault(c => c.Name == "Portalito VOD");
        var vodChannel = _channels.OfType<PortalitoVodChannel>().FirstOrDefault();
        if (channel is null || vodChannel is null)
        {
            _logger.LogWarning("Image repair: the Portalito VOD channel isn't registered (is the plugin configured?)");
            return;
        }

        var (desired, names) = await CurrentImagesAsync(vodChannel, progress, cancellationToken).ConfigureAwait(false);

        var items = _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { channel.Id } });
        int swapped = 0, cleared = 0, renamed = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var primary = item.GetImageInfo(ImageType.Primary, 0);
            var externalId = item.ExternalId;
            var update = ItemUpdateType.None;

            if (externalId is not null && desired.TryGetValue(externalId, out var image) && primary?.Path != image)
            {
                if (primary is not null)
                {
                    // A local copy in the item's metadata folder (a downloaded image, or a child poster Jellyfin's
                    // folder provider made) goes too, or Jellyfin finds it on the next refresh and puts it back. A
                    // collage file stays: other folders may share it, and unused ones are pruned below.
                    if (primary.IsLocalFile && !IsCollageFile(primary.Path) && File.Exists(primary.Path))
                    {
                        TryDelete(primary.Path);
                    }

                    item.RemoveImage(primary);
                }

                // The image is a collage file path (folders, name tiles) or a signed /Portalito/img URL (channel logos);
                // Jellyfin re-downloads a URL on next access. This is what forces a saved channel item off a stale logo.
                item.SetImagePath(ImageType.Primary, image);
                update |= ItemUpdateType.ImageUpdate;
                swapped++;
            }

            // Channel display names are cleaned over time (see ChannelDisplayName) and, like images, Jellyfin copies
            // a saved item's name only on first create, so re-apply the current one when it has drifted.
            if (externalId is not null && names.TryGetValue(externalId, out var name) && item.Name != name)
            {
                item.Name = name;
                update |= ItemUpdateType.MetadataEdit;
                renamed++;
            }

            if (update != ItemUpdateType.None)
            {
                await item.UpdateToRepositoryAsync(update, cancellationToken).ConfigureAwait(false);
            }
            else if (primary is not null && ImageRepair.IsBrokenTitlePoster(externalId, primary.Path))
            {
                await item.DeleteImageAsync(ImageType.Primary, 0).ConfigureAwait(false);
                cleared++;
            }
        }

        _logger.LogInformation("Image repair: {Swapped} folder/channel images updated, {Renamed} channels renamed, {Cleared} broken title posters cleared, of {Total} saved items", swapped, renamed, cleared, items.Count);

        await HealTitlePostersAsync(items, cancellationToken).ConfigureAwait(false);

        // ChannelManager answers a listing it cached in the last 3 hours without touching the saved items at all
        // (GetChannelItemsInternal: "null if came from cache"), so a cleared title poster would only come back after
        // that. Its cache is one JSON file per listing; dropping ours only costs one fresh portal call per folder.
        var listingCache = Path.Combine(_paths.CachePath, "channels", channel.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        if (Directory.Exists(listingCache))
        {
            foreach (var file in Directory.EnumerateFiles(listingCache, "*", SearchOption.AllDirectories))
            {
                TryDelete(file);
            }
        }

        // A day's grace: a listing may have just rendered a file whose folder isn't saved yet.
        var inUse = _libraryManager.GetItemList(new InternalItemsQuery { ChannelIds = new[] { channel.Id } })
            .Select(i => i.GetImageInfo(ImageType.Primary, 0)?.Path)
            .OfType<string>()
            .Where(IsCollageFile)
            .ToHashSet(StringComparer.Ordinal);
        var pruned = _collages.Prune(inUse, TimeSpan.FromDays(1));
        _logger.LogInformation("Image repair: {InUse} collages in use, {Pruned} unused ones deleted", inUse.Count, pruned);
        progress.Report(100);
    }

    /// <summary>
    /// Re-points title posters stuck on a retired image CDN host (see <see cref="ImageRepair.IsHealableTitlePoster"/>).
    /// A host counts as broken when it no longer SERVES images -- decided by actually fetching a few of its own posters,
    /// never by DNS, since a retired domain can keep its records and a parked one can answer a soft-200 error page. The
    /// target host to re-point onto is taken from the portal itself (<see cref="DiscoverPortalHostsAsync"/>) and from
    /// the serving hosts still seen among saved posters; the same image lives at the same <c>/public/images/&lt;id&gt;</c>
    /// path on it (<see cref="ImageRepair.RewriteHost"/>). When the portal positively reports an image is gone the
    /// title's TMDB poster is used instead; when the portal's CDN simply can't be reached this run, posters are left
    /// untouched to retry. Network probes run concurrently; the saved items are written afterwards, one at a time, to
    /// avoid concurrent repository writes.
    /// </summary>
    private async Task HealTitlePostersAsync(IReadOnlyList<BaseItem> items, CancellationToken cancellationToken)
    {
        PortalitoServices services;
        try
        {
            services = _services.Get();
        }
        catch (Portal.PortalException)
        {
            // The plugin isn't fully configured; nothing to re-resolve against.
            return;
        }

        // Candidate posters: every saved movie/series/season/episode whose poster goes through the image proxy.
        var candidates = new List<(BaseItem Item, Uri Upstream)>();
        foreach (var item in items)
        {
            var path = item.GetImageInfo(ImageType.Primary, 0)?.Path;
            if (ImageRepair.IsHealableTitlePoster(item.ExternalId, path, out var upstream))
            {
                candidates.Add((item, upstream));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        // Decide, per distinct host, whether it still SERVES the portal's images -- by actually fetching a few of that
        // host's own posters, not by DNS. DNS is the wrong test: a retired domain can keep its records (so it would
        // look "live" yet serve nothing), and a still-resolving parked host can answer a soft-200 error page (so it
        // would look live yet not serve images). Posters on a non-serving host are the broken ones to heal.
        var byHost = candidates.GroupBy(c => c.Upstream.Host, StringComparer.OrdinalIgnoreCase).ToList();
        var serving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in byHost)
        {
            if (await AnyServedAsync(services, group.Select(c => c.Upstream), rewriteTo: null, cancellationToken).ConfigureAwait(false))
            {
                serving.Add(group.Key);
            }
        }

        var broken = candidates.Where(c => !serving.Contains(c.Upstream.Host)).ToList();
        if (broken.Count == 0)
        {
            _logger.LogInformation("Image repair: {Candidates} title posters checked, all on serving hosts", candidates.Count);
            return;
        }

        // Target hosts to rewrite onto. Start from what the portal says is current: re-resolve a few of the broken
        // titles through the portal (v4/getItemData) and read the host their poster URLs use now, so healing works even
        // when every saved poster predates the current CDN. Then add the serving hosts already seen among saved
        // posters, most-used first; de-duplicate and cap so a poster is never probed against a long tail.
        var targets = new List<string>();
        foreach (var host in (await DiscoverPortalHostsAsync(services, broken, cancellationToken).ConfigureAwait(false))
            .Concat(byHost.Where(g => serving.Contains(g.Key)).OrderByDescending(g => g.Count()).Select(g => g.Key)))
        {
            if (targets.Count < HealTargetHosts && !targets.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                targets.Add(host);
            }
        }

        // Each target still has to actually serve images now (a portal-discovered host can be returned while its CDN is
        // having a bad moment). Confirm each; if none serve, skip this run rather than mass-rewriting good posters to
        // TMDB on a transient outage.
        var servingTargets = new List<string>();
        foreach (var host in targets)
        {
            if (serving.Contains(host) || await AnyServedAsync(services, broken.Select(c => c.Upstream), host, cancellationToken).ConfigureAwait(false))
            {
                servingTargets.Add(host);
            }
        }

        if (servingTargets.Count == 0)
        {
            _logger.LogWarning("Image repair: {Broken} title posters to heal, but could not reach the portal's current image CDN; skipping title-poster healing this run", broken.Count);
            return;
        }

        _logger.LogInformation("Image repair: {Broken} title posters to heal; re-resolving onto {Targets} serving host(s)", broken.Count, servingTargets.Count);

        // Phase A: work out each poster's replacement URL concurrently (header-only network probes).
        using var slots = new SemaphoreSlim(HealConcurrency);
        var resolved = await Task.WhenAll(broken.Select(async c =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (url, source) = await HealOneAsync(services, c.Item, c.Upstream, servingTargets, cancellationToken).ConfigureAwait(false);
                return (c.Item, Url: url, Source: source);
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);

        // Phase B: apply the replacements, one repository write at a time.
        int fromPortal = 0, fromTmdb = 0;
        foreach (var (item, url, source) in resolved)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (url is null)
            {
                continue;
            }

            var primary = item.GetImageInfo(ImageType.Primary, 0);
            if (primary is not null)
            {
                item.RemoveImage(primary);
            }

            item.SetImagePath(ImageType.Primary, url);
            await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, cancellationToken).ConfigureAwait(false);
            if (source == PosterSource.Portal)
            {
                fromPortal++;
            }
            else
            {
                fromTmdb++;
            }
        }

        _logger.LogInformation("Image repair: healed {Portal} title posters from the portal and {Tmdb} from TMDB, of {Broken} broken", fromPortal, fromTmdb, broken.Count);
    }

    private enum PosterSource
    {
        None,
        Portal,
        Tmdb,
    }

    private enum ImageProbe
    {
        /// <summary>200 with an image content-type: a real poster.</summary>
        Served,

        /// <summary>The host answered, but not with an image (a non-2xx status, or a soft-200 error page).</summary>
        Missing,

        /// <summary>No answer at all (DNS failure, connection refused, timeout).</summary>
        Unreachable,
    }

    /// <summary>
    /// The replacement poster URL for one broken title: the same portal image on the first target host that still has
    /// it, else -- only once a target has positively answered that the image is gone (<see cref="ImageProbe.Missing"/>,
    /// not merely unreachable) -- the title's TMDB poster, else null (leave it as it is). A transient failure is never
    /// taken as "gone", so a recoverable poster is not downgraded to TMDB on a blip. TMDB is used only for movies and
    /// series folders, whose <see cref="BaseItem.Name"/> is the title TMDB matches on; a season's or episode's own name
    /// is a label, not a show name, so those are left to the portal path alone.
    /// </summary>
    private async Task<(string? Url, PosterSource Source)> HealOneAsync(PortalitoServices services, BaseItem item, Uri upstream, IReadOnlyList<string> targets, CancellationToken cancellationToken)
    {
        var confirmedGone = false;
        foreach (var host in targets)
        {
            var candidate = ImageRepair.RewriteHost(upstream, host);
            switch (await ProbeImageAsync(services, candidate, cancellationToken).ConfigureAwait(false))
            {
                case ImageProbe.Served:
                    return (services.Signer.ImageUrl(candidate.ToString(), MediaSources.ImageUrlValidity), PosterSource.Portal);
                case ImageProbe.Missing:
                    confirmedGone = true;
                    break;
                case ImageProbe.Unreachable:
                    break;
            }
        }

        if (confirmedGone
            && services.Tmdb is { } tmdb
            && item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Series
            && !string.IsNullOrEmpty(item.Name))
        {
            try
            {
                var query = new Metadata.TitleQuery(item.Name, null, item.ProductionYear, item is MediaBrowser.Controller.Entities.TV.Series);
                if (await tmdb.LookupAsync(query, cancellationToken).ConfigureAwait(false) is { PosterUrl: { } poster })
                {
                    return (poster, PosterSource.Tmdb);
                }
            }
            catch (Exception ex) when (ImageRepair.IsFailureNotStop(ex, cancellationToken))
            {
                // TMDB unreachable or no confident match: leave the poster alone.
            }
        }

        return (null, PosterSource.None);
    }

    /// <summary>
    /// Whether the portal still serves one specific image URL: a header-only fetch through the proxy's own SSRF-guarded
    /// <see cref="PortalitoProxyService.OpenImageAsync"/>, counted as served only on 200 with an <c>image/*</c>
    /// content-type (a parked host's 200 HTML error page is <see cref="ImageProbe.Missing"/>, not served).
    /// </summary>
    private async Task<ImageProbe> ProbeImageAsync(PortalitoServices services, Uri candidate, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await services.Proxy.OpenImageAsync(candidate, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                && response.Content.Headers.ContentType?.MediaType is { } mediaType
                && mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? ImageProbe.Served
                : ImageProbe.Missing;
        }
        catch (Exception ex) when (ImageRepair.IsFailureNotStop(ex, cancellationToken))
        {
            return ImageProbe.Unreachable;
        }
    }

    /// <summary>
    /// Whether any of up to <see cref="HostProbeSamples"/> sample images is served -- each as-is when
    /// <paramref name="rewriteTo"/> is null (testing a host with its own posters), or rewritten onto
    /// <paramref name="rewriteTo"/> (testing whether that host can stand in for broken posters).
    /// </summary>
    private async Task<bool> AnyServedAsync(PortalitoServices services, IEnumerable<Uri> samples, string? rewriteTo, CancellationToken cancellationToken)
    {
        foreach (var sample in samples.Take(HostProbeSamples))
        {
            var candidate = rewriteTo is null ? sample : ImageRepair.RewriteHost(sample, rewriteTo);
            if (await ProbeImageAsync(services, candidate, cancellationToken).ConfigureAwait(false) == ImageProbe.Served)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The image-CDN host(s) the portal uses right now, learnt by re-resolving a few of the broken movies through the
    /// portal (<c>v4/getItemData</c>) and reading the host of the poster URL it returns. This is the authoritative
    /// "re-resolve against the portal" step, so healing has a current host to aim at even when every saved poster sits
    /// on a now-retired one. Bounded to <see cref="HostProbeSamples"/> portal calls; movies only, because their saved
    /// id is the portal contentId the call needs.
    /// </summary>
    private async Task<IReadOnlyList<string>> DiscoverPortalHostsAsync(PortalitoServices services, IReadOnlyList<(BaseItem Item, Uri Upstream)> broken, CancellationToken cancellationToken)
    {
        var hosts = new List<string>();
        var contentIds = broken
            .Select(b => VodItemId.TryParse(b.Item.ExternalId, out var id) && id.Kind == VodItemKind.Movie ? id.Primary : null)
            .OfType<string>()
            .Take(HostProbeSamples);

        foreach (var contentId in contentIds)
        {
            try
            {
                var detail = (await services.Portal.DetailAsync(contentId, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
                var asset = detail["assetData"] as System.Text.Json.Nodes.JsonObject ?? detail;
                if (PortalJson.PosterUrl(asset) is { } poster
                    && Uri.TryCreate(poster, UriKind.Absolute, out var u)
                    && u.Scheme is "http" or "https"
                    && !hosts.Contains(u.Host, StringComparer.OrdinalIgnoreCase))
                {
                    hosts.Add(u.Host);
                }
            }
            catch (Exception ex) when (ImageRepair.IsFailureNotStop(ex, cancellationToken))
            {
                // Couldn't re-resolve this one; try the next, then fall back to the serving saved-poster hosts.
            }
        }

        return hosts;
    }

    /// <summary>
    /// Every collage folder's and live channel's current image, straight from the channel (resolving/rendering any
    /// that are new), plus each live channel's current cleaned display name.
    /// </summary>
    private async Task<(Dictionary<string, string> Images, Dictionary<string, string> Names)> CurrentImagesAsync(PortalitoVodChannel vodChannel, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var desired = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new Queue<string?>();
        pending.Enqueue(null); // the channel root
        int opened = 0, failed = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folderId = pending.Dequeue();
            try
            {
                var result = await vodChannel.GetChannelItems(new InternalChannelItemQuery { FolderId = folderId! }, cancellationToken).ConfigureAwait(false);
                opened++;
                foreach (var item in result.Items)
                {
                    if (item.Type == ChannelItemType.Folder)
                    {
                        if (ImageRepair.IsCollageFolder(item.Id) && !string.IsNullOrEmpty(item.ImageUrl))
                        {
                            desired[item.Id] = item.ImageUrl;
                        }

                        if (ImageRepair.ShouldOpen(item.Id))
                        {
                            pending.Enqueue(item.Id);
                        }
                    }
                    else if (ImageRepair.IsLiveChannel(item.Id))
                    {
                        // A live channel item: its logo is the backfilled community/TMDB image (or a name tile), and
                        // its name is the cleaned display name -- both drift from what Jellyfin saved on first browse.
                        if (!string.IsNullOrEmpty(item.ImageUrl))
                        {
                            desired[item.Id] = item.ImageUrl;
                        }

                        if (!string.IsNullOrEmpty(item.Name))
                        {
                            names[item.Id] = item.Name;
                        }
                    }
                }
            }
            catch (Exception ex) when (ImageRepair.IsFailureNotStop(ex, cancellationToken))
            {
                failed++;
                _logger.LogWarning(ex, "Image repair: listing folder {FolderId} failed; continuing", folderId);
            }

            progress.Report(80.0 * opened / (opened + pending.Count));
            await Task.Delay(PauseBetweenFolders, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Image repair: listed {Opened} folders ({Failed} failed), {Images} folder/channel images, {Names} channel names", opened, failed, desired.Count, names.Count);
        return (desired, names);
    }

    // One file Jellyfin has open (or that vanished meanwhile) must not abort the repair before the prune below:
    // a stale file here only means that folder refreshes on its own schedule instead.
    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Image repair: couldn't delete {Path} ({Reason}); continuing", path, ex.Message);
        }
    }

    private bool IsCollageFile(string path)
        => path.StartsWith(_collages.Directory + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
