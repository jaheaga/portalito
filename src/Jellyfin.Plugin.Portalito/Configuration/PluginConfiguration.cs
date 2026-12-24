using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Portalito.Configuration;

/// <summary>
/// Plugin settings, edited on the plugin's config page. Every portal secret lives here (Jellyfin's plugin
/// config XML), never in the assembly.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the 3DES portal key (hex, 32 or 48 chars).</summary>
    public string TripleDesKeyHex { get; set; } = string.Empty;

    /// <summary>Gets or sets the comma-separated portal API hosts (primary first, then fallbacks).</summary>
    public string Hosts { get; set; } = string.Empty;

    /// <summary>Gets or sets the APK application id sent as <c>appId</c> and the <c>App</c> header.</summary>
    public string AppId { get; set; } = string.Empty;

    /// <summary>Gets or sets the APK version sent as <c>apkVersion</c>/<c>appVer</c> and the <c>App-Version</c> header.</summary>
    public string ApkVersion { get; set; } = string.Empty;

    // --- Portal protocol identity (advanced) ---
    // Everything a portal's middleware expects to identify the client. All blank by default: the plugin is a blank
    // framework, and the operator fills in their own portal's values. None of this is baked into the build.

    /// <summary>Gets or sets the portal code sent as <c>portalCode</c>.</summary>
    public string PortalCode { get; set; } = string.Empty;

    /// <summary>Gets or sets the API base path on each host (e.g. <c>/api/core/</c>); the portal path is appended.</summary>
    public string ApiBasePath { get; set; } = string.Empty;

    /// <summary>Gets or sets the value sent as the <c>apkVer</c> header (distinct from <see cref="ApkVersion"/>).</summary>
    public string PortalApkVer { get; set; } = string.Empty;

    /// <summary>Gets or sets the value sent as the <c>spkgVer</c> header and the <c>sysVersion</c> body field.</summary>
    public string PortalSpkgVer { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the secret for the per-request signature headers. When set, every portal request carries
    /// <c>X-Request-Trace</c> (a fresh GUID) and <c>X-Client-Meta</c> = <c>md5(guid + secret)</c> (lowercase hex).
    /// Empty (the default) sends neither header, exactly as before.
    /// </summary>
    public string RequestSignSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the AES key (ASCII, 16/24/32 bytes) for SLB host discovery. With this and <see cref="DiscoveryPath"/>
    /// both set, the plugin resolves the live portal hosts at runtime (an AES-wrapped request to the configured
    /// <see cref="Hosts"/>, used as discovery seeds) and calls those instead of the seeds. Empty = discovery off: the
    /// <see cref="Hosts"/> are called directly, exactly as before.
    /// </summary>
    public string DiscoveryAesKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the SLB discovery request path (e.g. <c>/v1/&lt;segment&gt;/&lt;segment&gt;</c>); empty = discovery off.</summary>
    public string DiscoveryPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the discovered service name whose hosts become the portal hosts; empty means <c>portal</c>.</summary>
    public string DiscoveryService { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin keeps its discovery seeds fresh automatically. When on (and
    /// discovery is configured), each successful discovery also records the current <see cref="DiscoverySeedService"/>
    /// hosts into <see cref="DiscoveredSeeds"/>, so the plugin can still bootstrap discovery after the originally
    /// configured <see cref="Hosts"/> are retired. Off by default; leaves <see cref="Hosts"/> as the only seeds.
    /// </summary>
    public bool PersistDiscoveredSeeds { get; set; }

    /// <summary>
    /// Gets or sets the discovered service name whose hosts are the discovery bootstrap seeds (the ones that answer the
    /// discovery request), recorded when <see cref="PersistDiscoveredSeeds"/> is on; empty means <c>dcs</c>. This is a
    /// different service from <see cref="DiscoveryService"/> (the portal API hosts).
    /// </summary>
    public string DiscoverySeedService { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the discovery bootstrap seeds the plugin has learned (comma-separated host:port), newest first.
    /// Written by the plugin when <see cref="PersistDiscoveredSeeds"/> is on; tried after <see cref="Hosts"/> when
    /// bootstrapping discovery. Not a user setting and deliberately out of the runtime fingerprint, so recording a
    /// fresh set never rebuilds the runtime. Normally left to the plugin to manage.
    /// </summary>
    public string DiscoveredSeeds { get; set; } = string.Empty;

    /// <summary>Gets or sets the User-Agent sent to the portal API.</summary>
    public string PortalUserAgent { get; set; } = string.Empty;

    /// <summary>Gets or sets the User-Agent sent to the streaming CDN.</summary>
    public string CdnUserAgent { get; set; } = string.Empty;

    /// <summary>Gets or sets the salt appended to the password before hashing at login.</summary>
    public string LoginPasswordSalt { get; set; } = string.Empty;

    /// <summary>Gets or sets the live column code (the recommend-column code that lists the live categories).</summary>
    public string LiveColumnCode { get; set; } = string.Empty;

    /// <summary>Gets or sets the column id whose live listing is every channel; empty/0 if the portal has none.</summary>
    public string AllChannelsColumnId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the VOD catalogs to browse, as <c>code:Label</c> pairs separated by commas or newlines
    /// (e.g. <c>movies_root:Movies, series_root:Series</c>). Empty means no VOD catalogs are shown.
    /// </summary>
    public string Catalogs { get; set; } = string.Empty;

    /// <summary>Gets or sets the device serial used by free-tier activation.</summary>
    public string DeviceSn { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional device DRM id (the portal accepts empty).</summary>
    public string DeviceDrmId { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional device token (the portal accepts empty).</summary>
    public string DeviceToken { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional device reserve1 field (the portal accepts empty).</summary>
    public string DeviceReserve1 { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the salt that derives a new device serial from the portal's snToken
    /// (<c>sn = MD5(snToken + salt)</c>). When the device serial is left blank the plugin provisions a fresh
    /// free-tier device (snToken handshake) and saves the serial it gets; this salt is only needed if the portal
    /// does not return the serial directly. Blank by default.
    /// </summary>
    public string SnTokenSalt { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether portal TLS certificates are not validated. Off by default: the login
    /// request carries the account's password hash under a 3DES key anyone can pull from the APK, so without
    /// certificate checks anyone on the network path can capture a replayable credential. The reference client runs
    /// with verify off; turn this on only if the portal hosts really do present invalid certificates. Existing
    /// installs keep whatever they saved (Jellyfin persists every setting).
    /// </summary>
    public bool SkipPortalTlsVerification { get; set; }

    /// <summary>
    /// Gets or sets the base URL ffmpeg uses to reach this Jellyfin's proxy endpoints (e.g. http://127.0.0.1:8096).
    /// Empty (the default) means this server's own local address as Jellyfin reports it -- right port, HTTPS and base
    /// path included. Installs that saved the old hardcoded default keep it.
    /// </summary>
    public string ProxyBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the time zone the portal's guide times are in (an IANA id such as <c>America/Bogota</c>). The
    /// portal sends bare local times with no zone; empty means the server's own zone.
    /// </summary>
    public string EpgTimeZone { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional Portalito account email. With an account (email and password both set) the plugin logs
    /// in instead of activating the device anonymously. Live TV, the catalog and VOD all work either way. An
    /// account holds one session at a time: logging in here signs out whatever device used it before.
    /// </summary>
    public string AccountEmail { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional Portalito account password (see <see cref="AccountEmail"/>).</summary>
    public string AccountPassword { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets how many extra free-tier devices the plugin registers for live TV, on top of its main identity (the
    /// account, or the device). The portal grants one live license per identity, so with N extra devices N + 1 different
    /// channels play at once without cutting each other off; the same channel watched twice shares one. 0 = every channel
    /// on the main identity, as before (a second channel takes the license away from the first).
    /// </summary>
    public int LiveExtraDevices { get; set; } = 2;

    /// <summary>
    /// Gets or sets the serials of the extra live devices (comma-separated, in order), written by the plugin when it registers
    /// them so a restart reuses them instead of registering new ones. Not shown on the settings page.
    /// </summary>
    public string LiveDeviceSerials { get; set; } = string.Empty;

    // --- Secondary source: IPTV (Xtream Codes) ---
    // An optional second media source. When configured it can play the portal's own movies and series (matched by TMDB
    // id for series, title+year for movies), chosen by PlaybackSource below. Nothing here is service-specific: the
    // operator fills in their own panel's URL and credentials. All blank by default (the source is simply off).

    /// <summary>Gets or sets the Xtream (IPTV) panel base URL, scheme and port included (e.g. <c>http://host:8080</c>).</summary>
    public string XtreamBaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Xtream (IPTV) account username.</summary>
    public string XtreamUsername { get; set; } = string.Empty;

    /// <summary>Gets or sets the Xtream (IPTV) account password.</summary>
    public string XtreamPassword { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets which source a title plays from, as a <see cref="PlaybackSourceMode"/> name (parsed by
    /// <see cref="PlaybackSourceModeExtensions.PlaybackSourceMode"/>). Defaults to <c>PortalOnly</c>, which is exactly
    /// how the plugin behaved before the IPTV source existed, so existing installs are unaffected until it is changed.
    /// </summary>
    public string PlaybackSource { get; set; } = nameof(Configuration.PlaybackSourceMode.PortalOnly);

    /// <summary>
    /// Gets or sets a value indicating whether the channel shows a "TV IPTV" tab of live channels sourced straight from the
    /// Xtream account (its own live categories, played through the signed proxy), alongside the portal's own tabs. Off by
    /// default and shown only when the IPTV source is configured; independent of <see cref="PlaybackSource"/> (that governs
    /// VOD/series playback, this is its own live grid).
    /// </summary>
    public bool ShowIptvLiveTab { get; set; }

    /// <summary>
    /// Gets or sets the optional TMDB v3 API key. When set, TMDB fills in synopses and posters Portalito leaves blank, and
    /// the <see cref="FeaturedRows"/> (if any) are built from TMDB lists -- limited to titles the portal has.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a fanart.tv personal API key: with it, the "Para ti" libraries take their art from fanart.tv first
    /// (1000x1500 posters, landscape cards with the title as art, 1920x1080 backgrounds, HD logos), else TMDB's in high
    /// resolution. Empty by default (TMDB only).
    /// </summary>
    public string FanartApiKey { get; set; } = string.Empty;

    /// <summary>
    /// The out-of-the-box "Destacado" rows: generic TMDB lists (no portal-specific value), so a fresh install with a TMDB
    /// key gets them without any setup. Owner decisions 2026-09-30 (the first 11) and 2026-10-01 (the platform rows: each
    /// platform's own series -- TMDB "network" -- most popular first, without kids/news/reality/talk shows and with at least
    /// 100 votes, which keeps out the daily shows and regional fillers popularity alone ranks high).
    /// </summary>
    public const string DefaultFeaturedRows = GeneralHeadRows + PlatformRows + GeneralTailRows;

    private const string GeneralHeadRows =
        "Tendencias | trending | window=week; Estrenos en cine | now-playing; Próximamente | upcoming; Películas populares | popular-movies; Series populares | popular-tv; ";

    // The anime block carries sub-genre/demographic rows TMDB has no genre for: each is a discover-tv row filtered
    // by a TMDB keyword (community tag) -- shounen 207826, seinen 195668, shoujo 206437, josei 229074, isekai 237451,
    // school 10873, slice-of-life 9914, sci-fi 281358, space 9882, supernatural 6152, mythology 2035, sports 6075,
    // mecha 10046 -- so they stay current as new titles are tagged. Only titles the portal has are listed.
    private const string GeneralTailRows =
        "En emisión hoy | airing-today; Anime del momento | discover-tv | lang=ja genre=16 pages=3; Anime mejor valorado | discover-tv | country=JP genre=16 sort=vote_average.desc minvotes=500 pages=3; Películas de anime | discover-movies | lang=ja genre=16; Shonen | discover-tv | country=JP genre=16 keyword=207826 pages=3; Seinen | discover-tv | country=JP genre=16 keyword=195668 pages=3; Shojo y Josei | discover-tv | country=JP genre=16 keyword=206437,229074 pages=2; Isekai | discover-tv | country=JP genre=16 keyword=237451 pages=2; Vida escolar | discover-tv | country=JP genre=16 keyword=10873 pages=3; Recuentos de la vida | discover-tv | country=JP genre=16 keyword=9914 pages=3; Ciencia ficción y espacio | discover-tv | country=JP genre=16 keyword=281358,9882 pages=2; Sobrenatural y mitología | discover-tv | country=JP genre=16 keyword=6152,2035 pages=3; Deportes | discover-tv | country=JP genre=16 keyword=6075 pages=2; Mecha | discover-tv | country=JP genre=16 keyword=10046 pages=2; Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20 pages=3; Películas mejor valoradas | top-movies; Series mejor valoradas | top-tv";

    // The tail before the two broad anime rows asked for Japanese-language titles (lang=ja) rather than Japan or Korea;
    // kept only to recognize older saved defaults.
    private const string PreLangGeneralTailRows =
        "En emisión hoy | airing-today; Anime del momento | discover-tv | country=JP,KR genre=16 pages=3; Anime mejor valorado | discover-tv | country=JP genre=16 sort=vote_average.desc minvotes=500 pages=3; Películas de anime | discover-movies | country=JP,KR genre=16; Shonen | discover-tv | country=JP genre=16 keyword=207826 pages=3; Seinen | discover-tv | country=JP genre=16 keyword=195668 pages=3; Shojo y Josei | discover-tv | country=JP genre=16 keyword=206437,229074 pages=2; Isekai | discover-tv | country=JP genre=16 keyword=237451 pages=2; Vida escolar | discover-tv | country=JP genre=16 keyword=10873 pages=3; Recuentos de la vida | discover-tv | country=JP genre=16 keyword=9914 pages=3; Ciencia ficción y espacio | discover-tv | country=JP genre=16 keyword=281358,9882 pages=2; Sobrenatural y mitología | discover-tv | country=JP genre=16 keyword=6152,2035 pages=3; Deportes | discover-tv | country=JP genre=16 keyword=6075 pages=2; Mecha | discover-tv | country=JP genre=16 keyword=10046 pages=2; Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20 pages=3; Películas mejor valoradas | top-movies; Series mejor valoradas | top-tv";

    // The tail before the anime sub-genre rows (a single "Anime del momento"); kept only to recognize older saved defaults.
    private const string PreAnimeGeneralTailRows =
        "En emisión hoy | airing-today; Anime del momento | discover-tv | country=JP,KR genre=16 pages=3; Películas de anime | discover-movies | country=JP,KR genre=16; Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20 pages=3; Películas mejor valoradas | top-movies; Series mejor valoradas | top-tv";

    private const string PlatformFilter = "nogenre=10762,10763,10764,10767 minvotes=100 pages=3; ";

    // Each platform's own series (TMDB "network"), most popular first. BBC adds country=GB so it lists British
    // series (Doctor Who, Red Dwarf, Sherlock), not the foreign shows the BBC merely aired.
    private const string PlatformRows =
        "Originales Netflix | discover-tv | network=netflix " + PlatformFilter
        + "Apple TV+ | discover-tv | network=apple " + PlatformFilter
        + "Disney+ | discover-tv | network=disney " + PlatformFilter
        + "HBO | discover-tv | network=hbo " + PlatformFilter
        + "Prime Video | discover-tv | network=prime " + PlatformFilter
        + "Paramount+ | discover-tv | network=paramount " + PlatformFilter
        + "BBC | discover-tv | network=bbc country=GB " + PlatformFilter;

    private const string PreBbcPlatformRows =
        "Originales Netflix | discover-tv | network=netflix " + PlatformFilter
        + "Apple TV+ | discover-tv | network=apple " + PlatformFilter
        + "Disney+ | discover-tv | network=disney " + PlatformFilter
        + "HBO | discover-tv | network=hbo " + PlatformFilter
        + "Prime Video | discover-tv | network=prime " + PlatformFilter
        + "Paramount+ | discover-tv | network=paramount " + PlatformFilter;

    /// <summary>The default rows before the platform rows (0.1.0.5 to 0.1.1.2); a config still holding exactly these is upgraded.</summary>
    internal const string PreviousDefaultFeaturedRows =
        "Tendencias | trending | window=week; Estrenos en cine | now-playing; Próximamente | upcoming; Películas populares | popular-movies; Series populares | popular-tv; En emisión hoy | airing-today; Anime del momento | discover-tv | country=JP,KR genre=16 pages=3; Películas de anime | discover-movies | country=JP,KR genre=16; Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20 pages=3; Películas mejor valoradas | top-movies; Series mejor valoradas | top-tv";

    /// <summary>The default rows before BBC joined the platform rows (0.1.1.3 to 0.1.2.9); upgraded to the current default.</summary>
    internal const string PreBbcDefaultFeaturedRows = GeneralHeadRows + PreBbcPlatformRows + PreAnimeGeneralTailRows;

    /// <summary>The default rows before the anime sub-genre rows (0.1.2.10: platforms incl. BBC, a single anime row); upgraded to the current default.</summary>
    internal const string PreAnimeDefaultFeaturedRows = GeneralHeadRows + PlatformRows + PreAnimeGeneralTailRows;

    /// <summary>The default rows before "Anime del momento" and "Películas de anime" asked for Japanese titles (1.2.11.0 and earlier: Japan or Korea); upgraded to the current default.</summary>
    internal const string PreLangDefaultFeaturedRows = GeneralHeadRows + PlatformRows + PreLangGeneralTailRows;

    /// <summary>Older defaults a saved config may still hold verbatim; each is upgraded one-time to the current default.</summary>
    internal static readonly string[] SupersededDefaultFeaturedRows = { PreviousDefaultFeaturedRows, PreBbcDefaultFeaturedRows, PreAnimeDefaultFeaturedRows, PreLangDefaultFeaturedRows };

    /// <summary>
    /// Gets or sets the "Destacado" rows, built from TMDB lists (needs <see cref="TmdbApiKey"/>): rows separated by
    /// <c>;</c> or newlines, each <c>Label | source | key=value ...</c>. Only titles the portal has are listed.
    /// Defaults to <see cref="DefaultFeaturedRows"/> (also for saved configs that predate the setting); an empty value
    /// switches back to the portal's own rows (newest and best-rated per catalog).
    /// </summary>
    public string FeaturedRows { get; set; } = DefaultFeaturedRows;

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="FeaturedRows"/> has been given its default once. Not on the
    /// config page. Lets a config saved by 0.1.0.4 -- when the default was empty -- pick up the default rows once, while
    /// a field cleared on purpose afterwards stays cleared.
    /// </summary>
    public bool FeaturedRowsSeeded { get; set; }

    /// <summary>
    /// One-time upgrades of a saved configuration; returns whether anything changed (so the caller saves it): an empty
    /// <see cref="FeaturedRows"/> that was never seeded gets <see cref="DefaultFeaturedRows"/>, and rows still exactly a
    /// superseded default (<see cref="SupersededDefaultFeaturedRows"/>) become the current one. Rows anyone edited stay as they are.
    /// </summary>
    public bool ApplyMigrations()
    {
        var changed = false;
        if (!FeaturedRowsSeeded)
        {
            if (string.IsNullOrWhiteSpace(FeaturedRows))
            {
                FeaturedRows = DefaultFeaturedRows;
            }

            FeaturedRowsSeeded = true;
            changed = true;
        }

        // 1.3.7.0's default, from when the scan read every title: the smaller scan's default replaces it.
        if (!TrackScanResized)
        {
            if (TrackScanPerRun == 3000)
            {
                TrackScanPerRun = 300;
            }

            TrackScanResized = true;
            changed = true;
        }

        foreach (var superseded in SupersededDefaultFeaturedRows)
        {
            if (string.Equals(FeaturedRows.Trim(), superseded, StringComparison.Ordinal))
            {
                FeaturedRows = DefaultFeaturedRows;
                changed = true;
                break;
            }
        }

        return changed;
    }

    /// <summary>
    /// Gets or sets an optional image URL for the channel (http/https). Empty (the default) uses the built-in Portalito
    /// logo. Jellyfin caches channel images: after changing it, refresh the channel's images.
    /// </summary>
    public string ChannelImageUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether Destacado rows list their titles best-rated first. On by default. Jellyfin
    /// sorts channel folders itself, A-Z unless the client asks otherwise; with this on, a row's A-Z request is served by
    /// rating instead (any other sort the client picks is kept). Off leaves Jellyfin's A-Z.
    /// </summary>
    public bool SortFeaturedByRating { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin keeps the hidden "Portalito · Siguiendo" library: a TV library
    /// mirroring only the series people are watching in the channel, so they show up in Jellyfin's "Next Up" (which
    /// only reads libraries, never channels). On by default. Turning it off stops the sync; it doesn't delete the
    /// library (remove it from Dashboard → Libraries).
    /// </summary>
    public bool FollowLibraryEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the folder the "Siguiendo" library's files (.strm, .nfo, posters) are written to. Empty (the default)
    /// means <c>portalito/siguiendo</c> under Jellyfin's data folder. Jellyfin must be able to write it.
    /// </summary>
    public string FollowLibraryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin keeps its visible home-screen libraries at all (Novedades,
    /// genres, series, platforms and custom ones; see <see cref="Recent.LibraryPresets"/>). On by default. Turning it off
    /// removes them on save.
    /// </summary>
    public bool LibrariesEnabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the home screen's library rows are titled by the library's name alone
    /// ("Netflix") instead of "Recently Added in Netflix": the plugin rewrites that one string in the web client's language
    /// files as the server sends them (<see cref="Web.HomeTitlesMiddleware"/>). Every library's row, the server's own
    /// included; only clients that load the server's web client (browsers, the mobile/desktop/TV-web apps). On by default.
    /// </summary>
    public bool CleanHomeRowTitles { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin arranges every user's library order -- and so their home rows --
    /// on each sync: their "Para ti" first, then libraries in season (<see cref="SeasonalLibraries"/>), then the server's
    /// own, then the plugin's in their set order, live TV last -- first for <see cref="LiveFirstUsers"/>
    /// (<see cref="Recent.RecentLibraries.Arrange"/>). Off, it only
    /// places libraries a user hasn't placed yet and leaves the rest as they ordered it. On by default.
    /// </summary>
    public bool ArrangeLibraries { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the home rows move every day (<see cref="Recent.Rotation"/>), the same for
    /// everyone all day: the platform, genre, series and custom rows lead with up to two titles released in the last 30
    /// days, then titles from the whole library that stay about three days each, so about a third changes daily, in a
    /// new order each day; the Novedades rows keep their titles and move each a few places a day. Off, the category rows
    /// are ordered by release and the Novedades ones by rating. On by default.
    /// </summary>
    public bool RotateRows { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether each person's rows below the fixed ones (Novedades, platforms, genres,
    /// series and custom rows) are ordered by their taste (<see cref="Recent.RowOrder"/>) -- each library's main genres
    /// and its titles against what they watched lately, changing slowly from day to day -- instead of the set order.
    /// "Para ti", "Top 10", personal and seasonal rows stay first for everyone. Only with <see cref="ArrangeLibraries"/>;
    /// someone who watched nothing yet gets the set order. On by default.
    /// </summary>
    public bool PersonalRowOrder { get; set; } = true;

    /// <summary>
    /// Gets or sets the libraries moved up to just after "Para ti" during part of the year: entries separated by
    /// <c>;</c> or new lines, each a library name and the days it's in season, <c>Navidad: 12-01 - 01-06</c>. Only with
    /// <see cref="ArrangeLibraries"/>; outside its days a library takes its usual place.
    /// </summary>
    public string SeasonalLibraries { get; set; } = "Navidad: 12-01 - 01-06";

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>) whose live TV libraries ("En vivo") come
    /// first in their home, ahead of "Para ti", instead of last. Only with <see cref="ArrangeLibraries"/>. Empty by default.
    /// </summary>
    public string LiveFirstUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets names to show instead of the portal's, for the libraries and the channel: entries separated by
    /// <c>;</c> or new lines, <c>Portal name = Name to show</c> (<see cref="Catalog.LatinNames.ParseOverrides"/>). For
    /// Portuguese names TMDB can't place (others get their Latin American title from TMDB); one here wins over TMDB's.
    /// Empty by default.
    /// </summary>
    public string TitleNames { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin builds the Wholphin app's home screen itself, per person, when
    /// the Wholphin Companion plugin is installed: "Continue watching", their "Para ti", then the same libraries in the
    /// same order as the web client's home, sized for a TV (<see cref="Web.WholphinHome"/>). Off, Wholphin reads the rows
    /// saved in Wholphin Companion. On by default.
    /// </summary>
    public bool WholphinHome { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether each person's home opens on "Destacados": their first "Para ti" titles in
    /// large -- a rotating banner on the web, a row of extra-large cards in Wholphin (whose header then shows the title's
    /// backdrop, logo and synopsis). On by default.
    /// </summary>
    public bool FeaturedRow { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether each person gets up to two "Porque viste X" rows: TMDB's recommendations for
    /// a title they watched lately, among the titles of Portalito's libraries, in Wholphin and on the web. Needs the TMDB
    /// key. On by default.
    /// </summary>
    public bool BecauseYouWatchedRows { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a title with no landscape image of its own -- its wide card is then its
    /// backdrop, without its name -- gets its logo drawn on that card (<see cref="Recent.LogoCards"/>). On by default.
    /// </summary>
    public bool LogoOnCards { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether smart TVs that play through a browser engine (LG webOS, Samsung Tizen) get
    /// Portalito's titles encoded to H.264 from the first request (<see cref="Following.TvPlaybackFilter"/>): their
    /// players stopped 40-60 s into the portal's HEVC. On by default.
    /// </summary>
    public bool TvSafePlayback { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the web app (any browser) also gets Portalito's titles encoded to H.264
    /// (<see cref="Following.TvPlaybackFilter"/>). Copied as it comes, the portal's HEVC can only be cut on its own
    /// keyframes: after a jump back the new parts didn't fit the ones the player held (a scene played twice, a gap,
    /// sound out of step; measured 2026-12-09), and some browsers decode HEVC poorly. Encoded, every part starts on a
    /// keyframe of its own. Uses the server's hardware encoder per person watching on the web. On by default.
    /// </summary>
    public bool WebSafePlayback { get; set; } = true;

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>; <c>*</c> for everyone) whose Wholphin plays
    /// Portalito's titles as the plugin's own HLS playlist cut on the file's keyframes, with no ffmpeg and no encoding
    /// (<see cref="Following.DirectHlsFilter"/>): a jump never repeats a scene or puts sound out of step. A title's
    /// keyframes are indexed once, when it is first played or while the episode before it plays (about 7 s an episode,
    /// 30 s a movie); until then it plays as before. Only in Wholphin, for whoever is listed: another app plays as it does. Empty by default: being tried.
    /// </summary>
    public string DirectHlsUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>; <c>*</c> for everyone) whose Jellyfin
    /// apps for Android TV, Android phones and Roku (<see cref="Following.DirectHlsFilter.OtherApps"/>; Wholphin has
    /// <see cref="DirectHlsUsers"/>; the web, LG, Samsung and iOS apps are left alone) get
    /// Portalito's own keyframe-cut playlist instead of Jellyfin's copy, whenever Jellyfin would only copy a title's
    /// picture and sound into HLS parts (<see cref="Following.DirectHlsFilter"/>). Jellyfin lists its copied parts as
    /// equal 6-second pieces while each really starts on the next keyframe, so after a jump the app's clock runs ahead of
    /// the picture and subtitles drawn from a file of their own come early (measured 2026-12-09); cut on the keyframes,
    /// every part starts where the playlist says. A title that Jellyfin encodes (the web, LG and Samsung TVs, a picture or
    /// sound the app can't play) is left alone, and so is one played with another sound track than the first. Empty by
    /// default: being tried.
    /// </summary>
    public string KeyframeHlsUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>; <c>*</c> for everyone) whose Wholphin plays
    /// the channels of the IPTV "En vivo" libraries as the channel's own playlist, through the plugin's proxy, with no
    /// ffmpeg and no encoding (<see cref="Following.DirectHlsFilter"/>): the picture is the channel's own, at its own
    /// bitrate, where the server's copy is encoded again at the app's top bitrate (the app's quality setting doesn't
    /// apply to a channel played directly). Only a channel whose picture is H.264 or HEVC and not interlaced; any other is encoded by the server
    /// as before, and so is one the app's player fails on (the app asks again). Only in Wholphin, for whoever is listed.
    /// Empty by default: being tried.
    /// </summary>
    public string DirectLiveUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the most a live channel is encoded at by the server, in Mbit/s (<see cref="Following.LiveBitrateFilter"/>):
    /// a Live TV channel of the portal or a channel of an "En vivo" library. A live playlist tells Jellyfin no bitrate, so
    /// it encoded these at the app's top bitrate (90 Mbit/s for a 10 Mbit/s channel). Titles, local files and the app's
    /// own quality setting are left alone. 20 by default; 0 leaves it to Jellyfin.
    /// </summary>
    public int LiveMaxBitrateMbps { get; set; } = 20;

    /// <summary>
    /// Gets or sets the local libraries (their names, separated by <c>,</c> or <c>;</c>) whose episodes fill Portalito's
    /// shows (<see cref="Following.LocalFill"/>): an episode the portal doesn't have yet but one of these libraries does --
    /// right after the portal's last one in the same season, matched by the show's TMDB id -- appears inside the
    /// portal's show for everyone, as a link to the local file. When the portal publishes it, its copy takes over and the
    /// watch data carries over. Empty by default: off.
    /// </summary>
    public string LocalFillLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the names of the local libraries (separated by <c>,</c> or <c>;</c>) whose titles the portal's copy is
    /// shown instead of (<see cref="Following.LocalTitles"/>): a movie or series that is in one of them and in the portal
    /// comes up once, as the portal's, in search, "Next Up", "Continue watching" and "More like this"; the local copy
    /// shows only when the portal doesn't have the title or when it is the one the person is watching. Empty: off.
    /// </summary>
    public string LocalDuplicateLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a movie or episode marked watched (or unwatched) on one copy is marked
    /// on its other copies for that person (<see cref="Following.WatchShare"/>): the same title in another of the
    /// plugin's libraries, and the copy a local library has (by TMDB id; an episode by its season and number).
    /// </summary>
    public bool ShareWatchState { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the Wholphin home's library rows leave out what the person has watched
    /// (a movie watched, a series finished), as the web client's "Recently added" rows do. "Top 10 de hoy" keeps every
    /// title (<see cref="Web.WholphinHome.Build"/>).
    /// </summary>
    public bool HideWatchedInRows { get; set; } = true;

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>; <c>*</c> for everyone) whose apps get a
    /// Portalito title's subtitles inside its stream instead of as a file of their own
    /// (<see cref="Following.StreamSubtitlesFilter"/>): subtitles then follow the picture's own timestamps and stay in step
    /// after a pause or a jump. Empty by default: whether an app shows subtitles sent this way depends on the app, so it
    /// is tried per person first.
    /// </summary>
    public string StreamSubtitlesUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether opening a title's page asks the portal for it in the background
    /// (<see cref="Following.PlaybackWarmUp"/>), so pressing play doesn't wait on the portal; likewise the episode after the
    /// one starting. On by default.
    /// </summary>
    public bool WarmUpOnOpen { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether whole portal titles are kept on the server's disk
    /// (<see cref="Cache.VodCacheStore"/>) and played from there. Off by default.
    /// </summary>
    public bool VodCache { get; set; }

    /// <summary>Gets or sets the folder the kept titles live in; empty for the plugin's own folder.</summary>
    public string VodCachePath { get; set; } = string.Empty;

    /// <summary>Gets or sets how much disk the kept titles may use, in GB.</summary>
    public int VodCacheMaxGb { get; set; } = 150;

    /// <summary>Gets or sets how many days back a person must have used the server for what they watch to be kept on disk.</summary>
    public int VodCacheActiveDays { get; set; } = 30;

    /// <summary>
    /// Gets or sets a value indicating whether the tracks (audio languages, subtitles) of the library movies and of
    /// one episode per season nobody has opened are read ahead, a few a night (<see cref="Following.TrackScanTask"/>).
    /// Off by default: each title is a portal call.
    /// </summary>
    public bool TrackScan { get; set; }

    /// <summary>Gets or sets how many titles one nightly run reads at most.</summary>
    public int TrackScanPerRun { get; set; } = 300;

    /// <summary>Gets or sets a value indicating whether 1.3.7.0's default of 3000 titles a night was replaced (once).</summary>
    public bool TrackScanResized { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a user created on the server gets the access the home screen needs, once,
    /// shortly after they're created (so after the dashboard saved its own choices): every library and channel, no live TV
    /// (Portalito's live channels are in its "En vivo" libraries), hidden from the sign-in screen when
    /// <see cref="HideUsersFromLogin"/> is on, their "Para ti" built right away, and the web home's library tiles at the end.
    /// Changes made to the user afterwards are left alone. On by default.
    /// </summary>
    public bool NewUserSetup { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether every user is hidden from the sign-in screen, so nobody sees who else uses
    /// the server: people sign in with their name and password, or Quick Connect. Applied once per user (one shown again
    /// by hand stays shown). On by default.
    /// </summary>
    public bool HideUsersFromLogin { get; set; } = true;

    /// <summary>
    /// Gets or sets the libraries only administrators see, by name, separated by <c>;</c> or new lines. Empty (the
    /// default) changes nothing. When set, every other user gets an explicit library list instead of "all libraries":
    /// every library except these (Jellyfin has no working "block this library" -- a user with all libraries sees each
    /// one). A user who already has a list only loses these from it. Applied at start-up, right after a user is created
    /// or edited, and every hour; a library added to the server later (not one of the plugin's own, which follow their
    /// own rules) is added to every such list. Matched by name in any case; a name the server doesn't have is logged.
    /// </summary>
    public string AdminOnlyLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the people (user names, separated by <c>,</c> or <c>;</c>, any case) who may be watching while the
    /// server is restarted: <c>GET /Portalito/Admin/Quiet</c> says the server is quiet when nobody else is playing
    /// anything. The plugin restarts nothing itself; the operator's restart and update scripts ask. Empty by default
    /// (quiet means nobody is watching).
    /// </summary>
    public string RestartAllowedUsers { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the address of a monitoring dashboard for this server (for example a Grafana dashboard). The settings
    /// page's status strip links to it. Only shown, never fetched. Empty by default (no link).
    /// </summary>
    public string MonitoringUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets which sports, leagues and teams an operator's own events script publishes in "Destacados"
    /// (<see cref="Sports.SportsRules"/> as JSON). Written by the "Sports" page through <c>POST /Portalito/Sports/Rules</c>,
    /// read by the script through <c>GET</c>; the plugin itself publishes nothing from it. Not on the settings page,
    /// whose save leaves it as it is. Empty by default: no league, team or channel ships with the plugin.
    /// </summary>
    public string SportsRules { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the built-in home-screen libraries switched off, as their keys (<see cref="Recent.LibraryPresets"/>),
    /// comma-separated. Empty (the default) keeps every one, so a library added in a later version arrives switched on.
    /// A library switched off is removed on save, with its files.
    /// </summary>
    public string DisabledLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the channel's "TV en vivo" folders kept as home-screen libraries ("En vivo · Deportes"), one each,
    /// below all the other libraries: folder names separated by <c>;</c> or new lines. Each holds the folder's channels
    /// as links (no video), with a wide logo card. Defaults to <c>Colombia; Deportes</c> (owner decision 2026-12-02); a
    /// name the portal doesn't list is skipped. Removing a folder removes its library.
    /// </summary>
    public string LiveLibraryFolders { get; set; } = "Colombia; Deportes";

    /// <summary>
    /// Gets or sets the IPTV (Xtream) account's live categories kept as home-screen libraries, one each, after the
    /// portal's own "En vivo" ones: category names separated by <c>;</c> or new lines, each optionally with the name to
    /// show (<c>Category = Name</c>, the library is then "En vivo · Name"). For channels the portal doesn't carry. Needs
    /// the IPTV source; independent of <see cref="ShowIptvLiveTab"/> and <see cref="PlaybackSource"/>. Empty by default; a
    /// category the account doesn't list is skipped. Removing a category removes its library.
    /// </summary>
    public string IptvLiveLibraryFolders { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the names of the IPTV account's event channels gathered from every live category into one library,
    /// "En vivo · Eventos" (after the categories of <see cref="IptvLiveLibraryFolders"/>): parts of channel names
    /// separated by <c>;</c> or new lines ("LA LIGA TV; DAZN; PARAMOUNT+"), any case and accents; a channel whose cleaned
    /// name holds one of them is in. Adult categories are never searched. For the channels that only carry events and
    /// sit in a category too big to keep whole. Needs the IPTV source. Empty by default (no such library).
    /// </summary>
    public string IptvEventChannels { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the channels whose "En vivo" card shows what's on now: names separated by <c>;</c> or new lines
    /// ("Caracol; ESPN 2; Win Sports+"), any case and accents. Of all of a channel's feeds only its main one gets it --
    /// the one named plainly ("CARACOL COL HD", not "CARACOL HD2" or "… #2"), from the portal before the IPTV account,
    /// working by the live checks. Every run of "Revisar canales en vivo" (every 30 minutes) checks those feeds and,
    /// from the segment the check reads, draws the card: a frame of the channel, its logo in a corner and the programme
    /// on now from the guide. Empty by default (logo cards only).
    /// </summary>
    public string LiveThumbChannels { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a short notice for everyone's TV app ("Maintenance tonight at 11"), sent on one line with
    /// <c>GET /Portalito/Tv/Home</c> until it's cleared. Empty by default.
    /// </summary>
    public string TvNotice { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the catalog (its code or label, from <see cref="Catalogs"/>) whose best-rated recent movies fill the
    /// visible "Novedades · Películas" library, so they reach Jellyfin's "Recently added" home row (which never reads
    /// channels). The library needs one; empty (the default) leaves it out.
    /// </summary>
    public string RecentMoviesCatalog { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the catalog (code or label) whose best-rated recent series fill the visible "Novedades · Series"
    /// library, with all their episodes. Empty (the default) leaves it out.
    /// </summary>
    public string RecentSeriesCatalog { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the catalog (code or label) whose best-rated recent series fill the visible "Novedades · Anime"
    /// library, with all their episodes. Empty (the default) leaves it out.
    /// </summary>
    public string RecentAnimeCatalog { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets custom home-screen libraries, added after the built-in ones: entries separated by <c>;</c> or new
    /// lines, each a Destacado row's label, optionally renamed (<c>Películas populares = Populares</c>), or a row of its own
    /// in Destacado's syntax (<c>Western | discover-movies | genre=37</c>). A row of series becomes a TV library, a row of
    /// movies a movie library; a mixed row (trending) can't. Empty (the default) adds none.
    /// </summary>
    public string CategoryLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets libraries made for one person each: one per line, <c>user: Name | source | key=value ...; source |
    /// key=value ...</c> -- the user name, then the library's name and one or more TMDB rows in Destacado's syntax, whose
    /// movies and series share the library (<see cref="Recent.RecentLibraries.ParsePersonal"/>). Only that user sees it,
    /// right after "Para ti" and "Top 10" in their home; it rotates like the category rows. Empty (the default) adds none.
    /// </summary>
    public string PersonalLibraries { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder the "Novedades" libraries' files are written to (one sub-folder per library). Empty (the
    /// default) means <c>portalito/novedades</c> under Jellyfin's data folder. Jellyfin must be able to write it.
    /// </summary>
    public string RecentLibraryPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the secret that signs proxy URLs. Generated on first use when empty.</summary>
    public string ProxySigningSecret { get; set; } = string.Empty;

    // --- Content-Auth signing (advanced) ---
    // The CDN's per-request Content-Auth signature. Portal-specific; nothing is baked into the build. Empty method +
    // salt with standard MD5 (the defaults) produce an inert signature no real CDN accepts. See
    // Proxy/ConfigurableContentAuthSigner.

    /// <summary>Gets or sets the <c>sign2_method</c> value used in the Content-Auth signature.</summary>
    public string ContentAuthMethod { get; set; } = string.Empty;

    /// <summary>Gets or sets the Content-Auth signing salt, as hex bytes appended before hashing.</summary>
    public string ContentAuthSaltHex { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional non-standard MD5 round-1 schedule (16 comma-separated indices 0-15); empty = standard MD5.</summary>
    public string ContentAuthMd5Schedule { get; set; } = string.Empty;

    /// <summary>Gets or sets optional MD5 K-constant overrides (<c>index:hex</c> pairs, comma-separated); empty = standard MD5.</summary>
    public string ContentAuthMd5KOverrides { get; set; } = string.Empty;
}
