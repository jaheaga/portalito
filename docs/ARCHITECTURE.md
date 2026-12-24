# Architecture

Portalito is a Jellyfin 12 plugin (.NET 10) that exposes an IPTV "portal" middleware as a Jellyfin
**channel** (VOD + a live-channel browser) and a Jellyfin **Live TV service**. Everything runs inside
Jellyfin: there is no helper server. Every service-specific value comes from the plugin configuration —
see [CONFIGURATION.md](CONFIGURATION.md).

## Components

```
Plugin.cs / PluginServiceRegistrator.cs      registration: config page, services, channel, Live TV
│
├── PortalitoRuntime            builds the object graph from the config; rebuilds it when the config changes
│   └── PortalitoServices       Portal, Signer, Proxy, Catalogs, Tmdb?, EpgTimeZone, Discovery?
│
├── Portal/        PortalClient (encrypted API client), HttpPortalTransport, PortalOptions, StreamModels
├── Crypto/        PortalCipher (3DES body cipher), ConfigurableMd5
├── Proxy/         PortalitoProxyService (re-signing proxy), ProxyUrlSigner, HlsRewriter,
│                  ConfigurableContentAuthSigner, StreamSessionCache
├── Api/           PortalitoProxyController (/Portalito/*), PortalitoAdminController (/Portalito/Admin/Test),
│                  ConnectionTester
├── Channels/      PortalitoVodChannel (the channel tree), CatalogIndexTask, ImageRepairTask,
│                  SubtitleFileCache, VodTracks (ffprobe of VOD files)
├── Catalog/       CatalogBrowser (portal catalogs), DiscoveryBrowser (TMDB-driven Destacado rows),
│                  VodItemId, SeasonGrouping, GenreLabels, PageWindow, PortalJson, TtlCache
├── Live/          PortalitoLiveTvService, LiveChannelList, EpgMapper
├── Metadata/      TmdbClient, TmdbDiscovery (TMDB lists → rows)
└── Collage/       CollagePlanner, CollageRenderer (SkiaSharp), CollageService (folder thumbnails)
```

### Configuration → services

`PortalitoRuntime.Get()` reads the Jellyfin-persisted `PluginConfiguration`, computes a fingerprint of every
field, and rebuilds `PortalitoServices` only when the fingerprint changes — so saving the config page takes
effect immediately, without a restart. HTTP clients are created once and shared across rebuilds (rebuilding
them leaked connection pools, disposing them would cut off a playing stream). On first use it also mints the
proxy signing secret and persists it.

An incomplete configuration throws `PortalException`; the channel treats that as "not configured" and hides
itself instead of breaking Jellyfin's channel listing.

## The portal client

`PortalClient` speaks the portal's JSON API:

- **Wire format.** Every request body is `hex(base64(3DES-ECB-PKCS7(json)))` (`PortalCipher`); a response's
  `data` field uses the same scheme. Required headers (`apk`, `apkVer`, `spkgVer`, `User-Agent`) come from
  config (`HttpPortalTransport`). URL: `https://{host}{ApiBasePath}{path}`.
- **Body enrichment.** Every body gets the device fields (`sn`, `appId`, `apkVersion`, `sysVersion`, a
  generic Android-emulator fingerprint…) merged last; calls that need a session also get
  `portalCode`/`userId`/`userToken`.
- **Host failover.** Hosts are tried in order; the last host that answered is preferred next time.
- **Sessions.** The first call activates (anonymous device) or logs in (account). A dead session
  (`aaa100027`/`aaa100028`/`aaa100083`) triggers one re-authentication and a retry. With a real account,
  `aaa100083` ("logged in elsewhere") is *not* retried, to avoid signing another device out in a loop.

### Device activation and self-provisioning

- **Fast path:** `v8/active` with an empty `snToken` and the configured device serial. Works for a device the
  portal already knows.
- **Provisioning** (`ProvisionDeviceAsync`), used when the serial is blank — or when the fast path answers
  `aaa100080` ("snToken invalid") and an snToken salt is configured:
  1. `v3/snToken` with a fresh, generic device fingerprint and no stored identity;
  2. the serial is the one the portal returns, or `MD5(snToken + SnTokenSalt)`;
  3. `v8/active` with the real `snToken` and that serial.

  On success the serial is written back to the configuration (a callback the runtime wires to
  `config.DeviceSn` + save), so later activations use the fast path.

### Account login

`v8/login` with `MD5(password + LoginPasswordSalt)`. Live TV, the catalog and VOD all work with an anonymous device
too (measured 2026-12-09). An account holds one session: signing it in on a second device answers the first with
`aaa100083` on every call.

### Live identities (several channels at once)

The portal grants **one live license per identity** (device or account): a second channel's `startPlayLive` makes the
first one's CDN answer 409, and the two then take the license from each other every few seconds. Measured 2026-12-09:
one device with two channels bounced every 15–20 s; four devices played three different channels (two on one) for
2.5 min with no 409.

- `LiveExtraDevices` extra free devices are built next to the main client (`PortalitoRuntime.BuildLiveDevices`): the
  main options without the account, each with its own serial from `LiveDeviceSerials` (blank: it provisions itself and
  its serial is saved in its slot; that save is in no fingerprint, so it doesn't rebuild anything).
- `LiveIdentityPool` (main client first, then the extras) gives each live channel being watched one identity. The same
  channel keeps it (viewers of one channel share a session). Each request holds its lease until it ends (`Leave`), and a
  channel with a request in progress is never released or taken over, however slow the CDN. A minute with none
  (`IdleRelease`) gives the identity back. When all are busy a new channel's playlist takes the identity of one quiet for
  25 s (`ReclaimAfter`: somebody flipping channels), else gets 503 instead of taking one away. A segment request only takes
  a healthy free identity (after a rebuild the pool starts empty), never one in use.
- An identity that is signed out or can't sign in (`PortalClient.IsIdentityError`; not a fault of the channel such as no
  license or no CDN, `LiveChannelException`, nor a transport error on a play request), or whose 409 outlives a re-resolve
  made by that same request (and still the cached one), is avoided for 10 min (`FailedPause`); a sign-in the portal
  answered with another error code, for 1 min -- unless its channel has moved off it since (the failure may be the new
  channel's license). Leases carry their turn (`Tenure`), so a request from an earlier turn can't end a later one's. Its channel keeps it until a healthy one is free and then moves, within the
  same playlist request, so a refused channel can't snatch it from under a viewer.
- Resolves run one at a time per identity and only while the channel still holds it, checked before and after
  (`LiveIdentityPool.ResolveAsync`, `LiveIdentityLostException`): a late resolve for a channel that moved off would take
  the license of the channel now playing there.
- Changing `LiveExtraDevices` between two non-zero counts resizes the pool in place (existing slots keep their client,
  channels on remaining identities keep them, sessions stay); to or from 0 the proxy is rebuilt around the same main
  client (no new sign-in).
- Known limits: a settings-page Save that races an extra device's registration can drop its serial from the saved XML
  (the device is re-registered after the next restart); `LiveDeviceSerials` isn't on the page, so a serial the portal no
  longer knows (without `SnTokenSalt` to re-provision) is cleared by editing the XML.
- The proxy caches live sessions per channel **and** identity (`channel#index`), and a channel that gets an identity anew
  drops the session cached under that key (the identity has played another channel since).
- With 0 extra devices there is no pool: every channel uses the main client, as before.

## The channel tree

`PortalitoVodChannel` builds the tree lazily — nothing is fetched until a folder is opened.

```
Portalito VOD
├── Destacado            curated rows (see below)
├── Descubrir            one folder per configured catalog (Catalogs setting)
│   └── <Catalog>        Todo · one folder per genre tag · Por año → one folder per year
└── TV en vivo           the portal's live categories → live channels
```

- **Descubrir** browses the portal's real paginated catalog (`v3/filterByContent` under the catalog root's
  `parentId`, derived at runtime from the root's first shelf). Genre tags and years come from
  `v3/filterGenre` and are shared by all catalogs.
- **Series** are listed once per show (seasons grouped by name, `SeasonGrouping`); opening a show lists its
  seasons from the portal's authoritative season list, and a season lists its episodes.
- **Destacado** has two modes:
  - **TMDB rows** (a TMDB key present; `FeaturedRows` defaults to 11 generic rows): each row is a TMDB list
    reconciled with the portal — see [DESTACADO.md](DESTACADO.md).
  - **Portal rows** (no TMDB key, or `FeaturedRows` cleared): newest of the newest year and best-rated
    recent titles, per catalog.

  Either way a row lists best-rated first: `FeaturedSortFilter` (an MVC action filter) turns the app's default A–Z
  request for a row folder into a rating sort — the only way to order a channel folder, since Jellyfin sorts it with
  the request's sort — and the row writes its ratings onto titles Jellyfin saved earlier. See
  [DESTACADO.md](DESTACADO.md#rating-order).
- **Item ids** (`VodItemId`) encode what an item stands for (`mov:<contentId>`, `shw:…`, `row:<index>:<mode>`,
  `flt:<catalog>:g<tag>`…) in a strict charset, because they end up in portal requests and proxy URLs.
- **Listing cache.** Jellyfin caches each folder's listing for 3 hours in a file named from `DataVersion` and
  the channel's `GetCacheKey` (`IHasCacheKey`). On a cache hit Jellyfin doesn't call the channel at all and
  serves the items it last stored for that folder. `GetCacheKey` changes on every configuration change (a
  counter, never a config hash — reverting a config must not reuse an older file) and on every restart, so a
  saved setting relists immediately; bump `DataVersion` whenever a *code* change alters what listings mean.
- **Channel images**: the channel supplies its own Primary (square logo), Thumb and Backdrop (16:9 banner) —
  embedded PNGs from `assets/branding/` (drawn by `make_logo.py`) — or the `ChannelImageUrl` setting's image.
- **Folder thumbnails** are collages rendered to files (`CollageService`), picked so sibling and parent
  folders don't repeat the same posters (`CollagePlanner`).

## Playback: the re-signing proxy

Jellyfin's ffmpeg can't send the CDN's per-request headers, so every media source is a **signed URL on the
plugin's own proxy** (`/Portalito/...`), which fetches from the CDN with the right headers.

| Route | Purpose |
|---|---|
| `GET /Portalito/live/{channel}.m3u8` | live playlist, re-signed and rewritten so every segment goes back through the proxy |
| `GET /Portalito/seg.ts` | one live segment, freshly signed |
| `GET/HEAD /Portalito/vod/{contentId}` | a VOD file, forwarded with HTTP Range so players can seek |
| `GET /Portalito/img` | a portal poster, with its non-standard `image/*` content type normalized |
| `GET /Portalito/ping` | reachability check used by the connection test |

- **URL signing.** The routes are anonymous (ffmpeg has no API key), so each URL carries an expiry and an
  HMAC (`ProxyUrlSigner`). Without it, anyone on the LAN could use Jellyfin as an open relay.
- **Live.** The portal resolves a channel to CDN candidates (`v4/startPlayLive` + `v14/getSlbInfo`, the
  "cfl" entries), a license, and a token. Every playlist and segment request gets a fresh
  `Content-Auth` header: `…&sign2_method={method}&instance=0&start_moment={ms}&sign2={signature}`, where the
  signature is `MD5(prefix + salt)` computed by `ConfigurableMd5` (standard MD5 unless the config supplies a
  round-1 schedule / K overrides). CDNs are tried in order with failover; a rejected signature or a license
  conflict re-resolves the session once; edge 404/5xx on a segment is retried briefly.
- **VOD.** Resolved once (`v10/startPlayVOD`) to a file URL + license; the container (ts/mp4) is known before ffmpeg
  opens it. Subtitles are downloaded to local files (`SubtitleFileCache`) because Jellyfin can't read
  http subtitle paths. Tracks are probed with ffprobe (`VodTracks`) so audio/subtitle selection works.
- **Session cache.** Resolved CDN sessions are cached per channel/title and refreshed before they expire
  (`StreamSessionCache`), so the many segment requests don't each hit the portal. A VOD answer of 401/403 — or
  404/409/410, what a license gone stale after a long pause gets on some edges — renews the session once.
- **Starting fast.** A start used to resolve a title twice (the channel, then the proxy when ffprobe opened it) and
  then wait on the CDN for parts of the file it hadn't served yet (1.7-5.9 s each, 0.08 s once served; measured
  2026-12-07). Now:
  - the channel's (and `FollowSubtitles`') answer is handed to the proxy (`PortalitoProxyService.SeedVod`, which
    replaces an older session: the newest license wins), and the channel uses a session the proxy already holds
    (`FreshVod`) instead of calling the portal;
  - `get_slb`'s VOD route is reused across titles for 5 minutes (`PortalClient.VodRouteTtl`), and forgotten when the
    CDN rejects a session;
  - `PlaybackWarmUp` (queued by `WarmUpFilter` when a title's or a mirrored series' page opens, and for the next
    episode when one starts; only items the caller can see, lookups in the background) resolves the title ahead and
    reads the file's first and last megabyte (206 answers only, capped), where ffprobe and ffmpeg start;
  - a probed title gets a short `AnalyzeDurationMs`, so ffmpeg doesn't analyse 200 s before its first segment: 3 s for
    mp4 (its index lists every track), the probe's own 10 s for TS (a track is only found once its packets turn up,
    and Jellyfin maps the probed tracks by index);
  - a probe still running after 6 s is left to finish in the background, but only for a title whose runtime is
    already known: without a runtime Jellyfin can't cut the HLS playlist ("Invalid segment length or runtime ticks").

  Slow starts are logged with their stages ("Playback start: … took …", over 5 s) and slow file opens by the proxy
  controller (over 3 s).
- **Breaks mid-stream.** ffmpeg takes a short read for the end of the file, so a CDN connection that drops mid-movie
  used to just stop playback. `CopyResumingAsync` copies the body itself and, when reading from upstream fails part-way
  through a file (VOD, `reopen` given), reopens it from the next byte (`Range: bytes=N-end`, checked to be the same
  file by its total size) up to 3 times; the player never sees the break. A player closing the connection (ffprobe
  reading the start, a seek, a stop) ends quietly; a failure before the first byte answers a plain 502/503/504 without
  the upstream's length headers; one that can't be resumed aborts the connection, logged once.

## Continue Watching (resume)

Jellyfin keeps a playback position only when the item has a runtime: with none, `UserDataManager.UpdatePlayState`
marks it Played and drops the position on every progress report. The portal almost never sends a duration, so:

- `GetChannelItemMediaInfo` (runs before playback starts) takes the runtime from its ffprobe of the title, records
  it in `RuntimeStore` (`<data>/portalito/runtimes.json`, keyed by contentId) and sets it on the library item at
  once — Jellyfin names a channel item `GetNewItemId(externalId + channelName + "16", type)` — so the first
  progress report already keeps the position.
- Listings give movies/episodes their known runtime, with `DateModified` = when it was learned (a newer
  `DateModified` is what makes Jellyfin save a changed field on an item it already has).
- Episodes also carry `ParentIndexNumber` (season, from the season's `sameSeasonSeriesList` entry or its "T2" marker)
  and `SeriesName`. Jellyfin copies those only when it first creates an item, so `SeriesRepairTask` ("Reparar series
  Portalito", at startup and weekly) fills them — and known runtimes — into items saved earlier.

Continue Watching (`/UserItems/Resume`) includes channel items — **as long as the user's `LatestItemExcludes` is
empty**: with any entry, Jellyfin keeps only items under the user's libraries, and every channel title drops out (found
2026-12-06; "Para ti" libraries used to be put there, and no longer are — `FollowLibrary.HideAndShareAsync` takes them
out). **Next Up does not**: Jellyfin builds it from library folders only (`TVSeriesManager`), never channels — hence the
"Siguiendo" library below.

A probe's runtime much shorter than the known one (under 80%) is taken for a bad ffprobe estimate and ignored
(`RuntimeStore.Learn`): a runtime too short marks a title watched early and misplaces resume points.

## Show ids and what Jellyfin does with channel items

Jellyfin re-parents a channel item to whichever folder listed it last (a forced save and a queued refresh) and deletes
the items a folder held but no longer lists (`ChannelManager.GetChannelItemsInternal`). Channel user data is keyed by
the item's `ExternalId`, so a deleted title gets its history back when it's listed again.

- **Shows** are `shw:n_<key>`, the key a hash of the show's name without its season marker (`ShowIndex.KeyFor`), the
  same in every listing. `ShowIndex` (`<data>/portalito/shows.json`) maps the key to the season contentIds the
  listings have seen, which is how the folder is opened. Legacy `shw:<contentId>` ids still open. Before, a show was
  named after the first season a listing showed: one show became several Series items, and the old one was deleted
  with its seasons when a newer season led (measured on production 2026-10-01).
- **Movies and episodes** keep one id everywhere. Production showed no movie/episode deletions over three days;
  `RemovalMonitor` logs any ("Portalito title removed by Jellyfin", with a daily count) to revisit that.

## Next Up: the hidden "Portalito · Siguiendo" library

Next Up only reads libraries, so the plugin mirrors the series people actually watch (not the catalog) into a real TV
library, hidden from every user's menus. Code in `Following/`.

- **Which shows** (`FollowPlanner`): any show someone played an episode of in the last 60 days — any play counts, even
  one stopped under 5% or one that failed (those leave only a play date, not "played"/"in progress") — in the channel or in
  the library — or marked favorite; capped at 100. Played/resumable channel episodes name their season
  (`epi:<season>:<episode>`); the season's `sameSeasonSeriesList` names the show, whose id is its lowest-numbered
  season's contentId. `FollowStore` (`<data>/portalito/following.json`) remembers the mirrored shows and their seasons.
- **Files** (`FollowFiles`, `FollowWriter`): under `FollowLibraryPath` (default `<data>/portalito/siguiendo`),
  `Show [portalito-<id>]/tvshow.nfo` + `poster.*`, and per episode `Season NN/SxxEyy.strm` / `.nfo` / `-thumb.*`. A
  show's episode list is refetched every 12 h; only changed files are rewritten, and episodes the portal dropped are
  deleted.
- **Playback**: each `.strm` holds a never-expiring signed URL, `/Portalito/play/<episode>?series=<season>&s=<hmac>`
  (`ProxyUrlSigner.PlayUrl`; its own HMAC kind, so it can't be swapped for a `vod` URL). Jellyfin probes a `.strm` on
  every playback (`MediaSourceManager.GetPlaybackMediaSources` forces a remote probe), which also gives the episode
  its runtime. The URL is on this server's local address, and jellyfin-web direct-plays any remote http source, so
  `FollowPlaybackFilter` (an MVC action filter on `POST /Items/{id}/PlaybackInfo`) turns off direct play and direct
  stream for items in the library: Jellyfin's ffmpeg opens the URL and serves HLS, as for channel items.
- **The library** (`FollowLibrary`): created on the first followed show (Jellyfin gives an empty library folder no
  item), as a TV library with no metadata/image fetchers, trickplay or chapter images, or file watcher. Scanned
  through its physical folders (a library's top `CollectionFolder` holds no items itself). Every run adds its id to
  each user's `MyMediaExcludes` (hidden from menus; read only by `UserViewManager.GetUserViews`) and, for users
  limited to some libraries who can open the channel, to `EnabledFolders`. `LatestItemExcludes` is never touched:
  Next Up and Continue Watching skip only those.
- **Subtitles** (`FollowSubtitles`): the portal names subtitle files only in its per-episode play call, so they're
  fetched when an episode's playback info is asked for (from `FollowPlaybackFilter`) and saved beside its .strm as
  `SxxEyy.<lang>.srt`. Jellyfin's re-probe of a .strm lists the folder through a singleton, never-cleared
  `DirectoryService`, so the folder is evicted from that cache (by reflection) right after writing them.
- **Stable ids**: `tvshow.nfo` carries a `Custom` uniqueid (`portalito-<showId>`). Jellyfin keys a series' (and its
  episodes') watch data by an IMDb/TVDB/Custom id when there is one, else by the item id, which comes from the folder
  path: without it, a show whose folder moved lost its progress.
- **Who sees it**: users who can open the channel get the library in `EnabledFolders` if they're limited; users who
  can't get the `portalito-siguiendo` tag (every show carries it) in their blocked tags, which Jellyfin applies to the
  show and, inherited, its episodes.
- **Folder checks**: `FollowLibraryPath` must be the plugin's own (not another library's folder, inside or around
  one, or a folder with other files); a library left on a previous folder (recognized by its marker file) is removed.
- **Stamp**: each show records the format and the signing (secret + base URL) its files were written with; a new
  stamp rewrites it on the next run, not 12 h later.
- **Never empty**: `portalito-siguiendo.txt` stays in the folder; Jellyfin skips scanning an empty library folder and
  would keep a removed show's episodes listed.
- **Progress** (`WatchState`): a user's newer play of a channel episode is copied onto its library copy (that's what
  puts the show in Next Up), and the channel copy's resume point is cleared so Continue Watching doesn't list it twice.
- **When**: `FollowSyncTask` ("Sincronizar Portalito · Siguiendo") at startup and every 2 hours, and
  `FollowTrigger` queues it whenever someone stops a channel episode.

### Signing secret

`ProxySigningSecret` signs every proxy URL (`ProxyUrlSigner`). The config page's **Rotate signing secret**
(`POST /Portalito/Admin/RotateSecret`, admin only) replaces it, revoking every URL handed out (12 h VOD, 7 d live, and
the permanent Siguiendo and Novedades `.strm` ones), and queues both syncs -- Siguiendo's files stamp changes, and
Novedades writes every `.strm` on each run -- so the `.strm` files are re-signed at once.

## Recently added: the "Novedades" libraries

Jellyfin's **Recently added** home rows, like Next Up, are built per library and never from channels (asking
`/Items/Latest` for the channel returns nothing). So the newest released titles of a configured catalog are written to a
*visible* library, reusing the Siguiendo machinery (`FollowWriter`, `FollowLibrary` with a `MirrorLibrarySpec`, the
`.strm` play URL, `FollowPlaybackFilter`, subtitles). Code in `Recent/`. Three libraries, each off until its catalog
setting is filled: **Películas** (movies), **Series** and **Anime** (shows).

- **Which titles** (`RecentPlanner`): "del momento", not merely newest -- the newest-only rows were full of titles nobody
  had heard of (owner, 2026-12-01). A Novedades library holds the best-rated of its catalog's recent releases: the
  catalog's listing is read page by page (this year, and last year when the window reaches it) back 90 days; each title
  is rated by TMDB; `TopRated` keeps those released in the last 30 days with at least 25 votes (10 for anime), widening
  to 60 then 90 days while fewer than 15 qualify, best rating first (votes break ties), up to 60 movies / 40 shows.
  Without a TMDB key it falls back to the newest. Titles someone has in progress, marked favorite or played in the last
  60 days stay after dropping out, so their progress doesn't vanish. An empty listing changes nothing (a portal glitch).
- **Ranked by "date added"**: Jellyfin's "Recently added" row orders by the item's `DateCreated`, which it reads from the
  NFO's `dateadded`. A ranked title's `dateadded` is today at noon minus a minute per place (`RankAdded`), so the row
  lists them best first (give or take the daily jitter, see "Novedades jitter" below). For a show it's its newest
  episode that carries it, since a TV library's row orders each
  series by its newest episode; the other episodes keep their air day.
- **Files** (`RecentFiles`): under `RecentLibraryPath` (default `<data>/portalito/novedades`), `peliculas/Title (Year)
  [portalito-<contentId>]/` with `movie.strm` (the never-expiring `/Portalito/play/<contentId>` URL), `movie.nfo` and
  `poster`/`backdrop`/`landscape`/`logo` images. TMDB (when a key is set) fills a blank synopsis/poster/rating, adds the
  landscape art, and gives the TMDB id. The poster is tried from the portal, then TMDB: many portal poster links answer
  an error (measured 2026-12-01: over half of the newest movies).
- **Shows** (Series, Anime): the listing's released series seasons, one per show name (`RecentPlanner.NewestSeasons`),
  are ranked as above by their show's TMDB rating, then resolved to their canonical show (the lowest season's
  contentId, one portal call per season not seen before) until 40 shows. Each is written by `ShowMirror` -- the code the
  Siguiendo sync uses: every season's episodes, TMDB art, refetched every 12 h, bookkept in a `FollowStore`
  (`<data>/portalito/novedades-*.json`, `categoria-*.json`); one sync run builds a show once even when several
  libraries hold it. A watched show that drops out is kept, still refreshed, dated as it was last written.
- **Anime vs western animation:** "Películas de anime" and "Anime" ask TMDB for Japanese-language titles (`lang=ja`);
  "Animación" and "Series animadas" leave Japanese, Korean and Chinese out (`nolang=ja,ko,zh`, filtered after fetching:
  TMDB's discover can't exclude a language). "Anime nuevo" reads the portal's anime catalog, which also files western
  cartoons, so its shows are kept only when TMDB lists Japan among their countries of origin
  (`RecentPlanner.IsJapanese`, from the cached `TmdbClient.TasteAsync`); a show TMDB doesn't know stays. A library
  whose row leaves languages out reads 20 TMDB pages instead of 8–10 (`RecentSyncTask.FilteredPages`), since the
  filter drops most of a list of animated series.
- **Matching a TMDB title to the portal** (`DiscoveryBrowser.PickMatch`): names are compared without the season marker
  and without a trailing version label or bracketed year the portal appends ("- Español Latino", "(2013)") -- such a
  year must agree with TMDB's, so a remake isn't taken for the original; a movie
  may be up to 3 years off TMDB's date, the closest winning, since the portal often dates a film by its Latin American
  release.
- **Which libraries** (`RecentLibraries.Plan`): the built-in ones (`LibraryPresets`: three Novedades, nine movie
  genres, six series rows, six platforms, each row carrying its own definition so it doesn't depend on `FeaturedRows`),
  then the custom rows of `CategoryLibraries`. Right after "Top 10" come the personal libraries of `PersonalLibraries`
  (`RecentLibraries.ParsePersonal`): mixed like "Para ti" (several TMDB rows, movies and series, `RecentLibraries.Share`),
  `OnlyFor` their owner (the same owner tag as "Para ti" hides them from everyone else), dated by release and rotated
  like the category rows; planned only once the users are known, so one for an unknown user is removed. Each is switched on unless its key is in `DisabledLibraries` (or the
  `LibrariesEnabled` master switch is off) and is kept only when it can be built: a Novedades one needs its catalog, a
  row one the TMDB key and a row of a single kind. All on by default (owner decision 2026-12-02).
- **Switching off** (`LibraryCleaner`): only what nobody wants is removed (`RecentLibraries.Stale`): a library of ours
  (by marker) that is switched off, dropped from the custom list or renamed, or left on a folder that moved. One that is
  on but can't be built right now -- the TMDB key cleared for a while, a catalog blanked, a Destacado row renamed -- is
  only skipped by the sync, never deleted; and nothing is removed while the plugin isn't configured (settings Jellyfin
  couldn't load come back as defaults). Removal takes the virtual folder, its item and titles (`DeleteItem`; without it
  they stayed in the database and in users' views until the next full scan, even across restarts), its folder of files
  (only a real folder still holding the marker) and its store, then revalidates the top folders (users' views come from
  a cached list) and drops it from users' saved order. A library of the user's that merely lists one of our folders
  loses that folder (`RemoveMediaPath`), never itself. One failing is logged and the rest go on.
- **When it runs**: `RecentTrigger` on save, comparing what the settings want before and after (`Signature`/`Changes`),
  with the latest saved settings (two quick saves can't remove what the second one wants back), and it queues the sync
  when a library appeared or changed; the sync also cleans first. Each library has a lock (`LibraryCleaner.Lock`) held by
  the sync while it writes it and by the cleaner while it removes it, and the sync checks again before creating or
  scanning a library, so one switched off mid-sync is removed once the sync is done with it. Measured 2026-12-02: gone
  from the views in ~8 s.
- **Live TV libraries** (`LiveLibraryFolders`, default Colombia and Deportes): one home-videos library per chosen folder
  of the channel's "TV en vivo" tab (`LiveFolders`: the portal's live categories, the same list the channel shows),
  below every other library (owner decision 2026-12-02). Flat files, one set per channel (`LiveFiles`; a home-videos
  library shows sub-folders as folders): a `.strm` with the channel's never-expiring signed playlist URL
  (`/Portalito/tv/<code>.m3u8`, its own signature kind, served like the expiring `live/` one), an NFO dated by the
  channel's place in the folder, a square card (jellyfin-web draws a home-videos "Recently added" row with square cards
  -- measured in its 10.11 bundle) and a wide thumb, drawn from the logo (`CollageRenderer.RenderCard`). Played through
  Jellyfin's own streaming like the other libraries (`FollowPlaybackFilter`, which skips the episode preparation and
  subtitles for them); with no length, Jellyfin would keep a resume point and mark the channel played (hiding it from
  the row), so `RecentTrigger` clears both when its playback stops. Works without a portal account (measured
  2026-12-02 on the anonymous test device: 53 and 84 channels, playback through the library).
- **IPTV live libraries** (`IptvLiveLibraryFolders`, none by default): the same kind of library for a live category
  of the IPTV (Xtream) account, after the portal's (`RecentLibraries.ParseIptvLiveFolders`: `Category = Name to show`).
  The category is found by slug among the account's (`IptvLive.Find`), its channels become entries under their cleaned
  names (`ChannelDisplayName`) with the code `x<stream id>`, and their `.strm` holds a never-expiring
  `/Portalito/xtv/<stream id>.m3u8` (its own signature kind, served like the "TV IPTV" tab's expiring `xlive/`). Folder
  and marker carry `iptv_` + the category's slug -- an underscore no portal folder's slug has -- so they sit under the
  same live root (`IsLive` covers them) without ever sharing files with a portal folder of the same name; a library
  that would be named like another one isn't built (`Problem`). Channels are ordered by name and quality alone
  (`IptvLive.OrderName`), a number in the name being another channel ("ESPN 2"). Logos: the community set's (the
  durable map the tab fills; only finds are recorded there), else the panel's icon -- 8 at a time, 8 s each, 90 s per
  library, a host that timed out skipped -- else a name card; a channel whose lookup couldn't be done keeps a
  `.logo-pending` marker and is looked up again on a later run. The sync works on live libraries first: one listing
  call each, so a category just ticked has its row in seconds (their place on the home screen follows the plan).
- **Category libraries** (the genre, series, platform and custom ones): a row as its own library.
  A TV library for a row of series, a movie library for a row of movies (a mixed one, trending, can't). Its titles are
  the row's portal matches (`DiscoveryBrowser.RowAsync` with a row definition), up to 150 from up to 8 TMDB pages (10 for
  movies) -- where the browsing row stops at 3 pages and 60 titles -- and the row lists them newest release first: a show by
  its newest aired episode (`LatestAired`), since the row matched the season closest to the show's first air date. If
  a fresh row is under half what the library holds (`LooksPartial`: a portal hiccup left searches failed), the sync
  adds and refreshes but removes nothing.
- **Same show in two libraries**: a show in Novedades and Siguiendo has the same Custom id, which is what Jellyfin keys
  a series' watch data by (see "Stable ids" above), so both copies should share progress. Whether Next Up and Continue
  Watching then list it once or twice hasn't been verified yet.
- **The libraries** ("Películas nuevas", "Series nuevas", "Anime nuevo"; "Novedades · …" before 1.1.2.0): no metadata/image fetchers, created once they
  have titles, each recognized by its own marker file (`portalito-novedades-<name>.txt` -- a shared one would make one
  library's stale-library cleanup remove the others), shared with users who can open the channel and blocked (the
  `portalito-siguiendo` tag) for those who can't -- but, unlike Siguiendo, not hidden.
- **Library order**: Jellyfin orders a user's libraries, and their home "Recently added" rows, by the user's
  `OrderedViews`, then by name. With `ArrangeLibraries` (default) each run sets it (`RecentLibraries.Arrange`): their
  "Para ti", "Top 10" and their personal libraries, the libraries in season (`SeasonalLibraries`, `RecentLibraries.InSeason`), the server's own libraries as
  the user ordered them, the plugin's in plan order (`LibraryPresets`, then the custom ones), live TV last. Without it,
  only libraries a user hasn't placed yet are put in (`RecentLibraries.Order`): right after the closest earlier one of
  ours already placed, so one switched back on returns to its spot; any the user moved stays where it is.
- **Renames**: a library's folder and marker never change with its name (`LibraryPreset.Folder` keeps "En familia" in
  `familiares`). When the spec's name differs from the library's, `FollowLibrary.FindNamedAsync` moves the library's
  folder under the server's library root to the new name, as Jellyfin's own rename does, and revalidates the top
  folders; the library id changes, its titles and watch state don't.
- **Para ti** (`ForYou`, `ForYouAudience`): one mixed library per user who can open the channel (no collection type,
  movies and series side by side: the only kind jellyfin-web's home draws with wide backdrop/thumb cards, measured in
  the 12.4 bundle; and Jellyfin resolves each folder by its `movie.strm` / `tvshow.nfo`, verified on the test server).
  - **Visibility:** `MirrorLibrarySpec.OnlyFor` puts it in every other user's `MyMediaExcludes` and `LatestItemExcludes`.
    `RecentLibraries.Order` pins it to the front of its owner's `OrderedViews` on every run.
  - **Seeds:** the user's played, in-progress and favorite movies and episodes (as their series), in the libraries and
    the channel, plus imported history. TMDB ids come from the provider ids, otherwise from a cached lookup.
  - **Anime seeds** (`RecentSyncTask.AnimeRecommendationsAsync`, `AniListClient`): a seed TMDB lists as Animation from
    Japan (`RecentPlanner.IsAnime`) takes AniList's fan-voted recommendations instead of TMDB's, which are weak for
    anime. AniList (public GraphQL, no key) is searched by the seed's TMDB English and original names and accepted on an
    exact name of the same kind within 2 years of TMDB's first year; its Japanese, non-adult, upvoted recommendations (12, best-rated first)
    are each looked up on TMDB so they match, exclude and fade like any other entry. Fewer than 4, or AniList down, and
    TMDB's are used. Calls are spaced 2.1 s apart (AniList allows 30 a minute; a 429 waits a minute and retries once; a call that still fails pauses AniList for 10 minutes), at most two searches per title; answers are cached a week.
  - **Seed weight** (`ForYou.Weight`): recency (90-day half-life, `ForYou.HalfLife`) × 1.5 for a favorite ×
    engagement (`ForYou.Engagement`): a series 0.5 + 0.7 × min(1, distinct episodes played / 6) (episodes counted once
    across the show's copies, by season and number); otherwise 1.2 finished, 1.0 not. A dropped title weighs −0.5:
    a movie left over 14 days before 20% (or with no resume point), a series left over 14 days after at most 2
    episodes (0 counts: partway into the first) with 2+ more there (`IsAbandonedMovie`/`IsAbandonedSeries`). A
    favorite is never dropped. The history window holds only the latest plays, so a series with fewer than 6 episodes
    there is counted again from its own episodes (`CountEpisodes`: played ones, then all ones only for a possible
    drop; 40 rows each in episode order; at most 150 queries a run, latest shows first -- past that, the window's count
    and never dropped). Live TV library items are skipped (their play state is cleared on stop). Seeds are capped by
    |weight|, and only positive ones count towards `MinSeeds`.
  - **Scoring:** each seed's TMDB recommendations scored weight / (1 + place), merged; a title whose total isn't
    positive is dropped (only dropped seeds recommended it, or mostly).
  - **Fading** (`ForYouShown`, `portalito/parati/shown-<user>.json`): each run records the first `ForYou.Visible` (16)
    titles. A title gains a shown day when a run on a later day finds it still there (last seen within 50 h,
    `ShownGap`) and the user was active (`User.LastActivityDate`) since the last count; back after a longer gap, it
    keeps its days and counting restarts. Its score is × 0.9^days; the trending top-up is ordered by 1 / (1 + place)
    × the same factor (`WithFallback`). Out of the row 30 days, its record is forgotten. A detail page opened without playing doesn't count as engagement (Jellyfin doesn't record it); a play,
    a favorite or a resume point makes it a seed, which is excluded anyway.
  - **Variety** (`CapPerSeed`): a title belongs to the seed that gave it the most score; the list is reordered in
    rounds of `ForYou.PerSeed` (3) per seed, rank order within each round.
  - **Filtering:** seen titles are excluded. The movie/series mix follows the seeds' positive weight (25% floor
    each), interleaved.
  - **Offline check** (`GET Portalito/Admin/ForYouCheck`, `RecentSyncTask.CheckForYouAsync`): per user, the 5 latest
    watched seeds (finished, or a series with an episode played; never dropped ones) are hidden (`ForYou.HoldOut`, on
    the uncapped `ForYou.Merge`, so every other title watched is excluded as in a run), the rest capped and ranked with `ForYouModel.Current` and `ForYouModel.Legacy` (the scoring before engagement, variety and
    fading), and the hidden ones in the first 24 counted (`ForYou.Hits`). No portal match and no fading: it measures
    the TMDB-side ranking only. A user whose TMDB lists mostly failed is noted and left out of the totals, as a run
    would keep the old row. Read-only; TMDB lists are the same cached ones the sync uses.
  - **Matching:** titles are matched to the portal in batches (`DiscoveryBrowser.ResolveAllAsync` stops once 24 match)
    and topped up with trending. Rank is written as `dateadded`.
  - **Removal:** in the one folder, the movie and series passes each own only their kind's folders. A user who's gone,
    disabled or loses the channel has theirs removed by the cleaner. Every plan that can remove libraries is given the
    current users (`LibraryCleaner.ForYouUsers`).
  - **Kept titles:** only what someone is in the middle of (`RecentSyncTask.InProgress`: a resume point, or a series
    played lately with episodes left). A finished title leaves the row on the next refresh.
  - **Title:** while the picks are only trending titles, `.portalito-starter` in the user's folder makes the row
    "Populares para empezar" (`ForYou.TitleFor`): the web gets it through `/UserViews`, Wholphin in its home.
  - **Refresh:** `ForYouSyncTask` reruns just these when someone finishes a movie or episode, or marks a title watched,
    unwatched or a favorite (`RecentTrigger`, `UserDataSaved`, at most every 30 min) — only the "Para ti" of the
    people who did (`ForYouSyncTask.Request`; a run by hand or for a new user does everyone's), checking only its
    owner's watching, and leaving everyone's library order alone unless a library was created.
  - **`GET Portalito/ForYou`:** the caller's titles in row order, without what they watched (judged on the DTO, where a
    series' played state comes from its episodes).
- **"Para ti" art** (`FanartClient`, `RecentSyncTask.HdMoviesAsync`/`HdShowAsync`). For each image kind, the first source
  that has one wins:
  - fanart.tv: movies by TMDB id, series by the TVDB id TMDB gives (`TmdbClient.TvdbIdAsync`). Cached a week.
  - TMDB at its larger sizes (`TmdbClient.Hd`: w780 posters, original backdrops).
  - The portal's image.

  A fanart.tv landscape card under 960 px is rejected; its width is read from the first 64 KB of the image
  (`ImageProbe`).

  Images are otherwise fetched once and never replaced. A folder without the `.portalito-art-hd2` mark has its
  poster, backdrop, landscape and logo removed once so they are fetched again. The show files stamp is `p2:` there.
- **The web client** (`Web/HomeTitlesMiddleware`, put first in Jellyfin's pipeline through an `IStartupFilter`) does
  these things.
  - **Row titles:** with `CleanHomeRowTitles` on, it rewrites `LatestFromLibrary` ("Recently Added in {0}") to `{0}` in
    jellyfin-web's language files (`<lang>-json.<hash>.chunk.js`) as they are served. It asks the server for an
    uncompressed copy, never answers "not modified", and marks the result `no-cache`.
  - **Bigger "Para ti" cards:** it appends CSS to the `CustomCss` of `/Branding/Configuration`, which jellyfin-web puts
    in a style element. The rule finds each row by `:has()` on its title link, which carries the library id, and makes
    its cards bigger. It comes after the admin's own CSS, and `/Branding/Css` gets the same.
  - **"Para ti" names:** `/UserViews` answers name each "Para ti" library by its title ("Para ti", or "Populares para
    empezar") instead of "Para ti · Ana".
  - **Wholphin home** (`Web/WholphinHome`, `WholphinHome`): Wholphin Companion answers `/wholphin/homesettings` first
    (that authenticates the request); its body is then replaced by the caller's own rows -- "Continue watching", their
    "Para ti" (`CustomEndpoint` → `Portalito/ForYou`), then each library of their `UserViews` in order (`ByParent`,
    newest first; live ones as small squares). Channels, live TV, music, playlists and collections are skipped.
- **Top 10 de hoy** (`RecentLibraries.Top`, `RecentSyncTask.TopAsync`): a shared mixed library like "Para ti"
  (`Target.Ranked`; `Target.Mixed` covers both), TMDB `trending/all/day` resolved in the portal, ten titles dated by
  place. `RankedCards` redraws each of the ten's landscape image with its place (`CollageRenderer.RenderRanked`),
  keeping the title's own image in `.portalito-landscape-source` and restoring it when the title leaves the ten.
- **Rotation** (`Rotation`, `RotateRows`): for category libraries, after the sync, the day's front (`Rotation.Front`,
  16 titles) is re-dated with `RankAdded`; a title's own date waits in `.portalito-natural` and comes back when it
  leaves the front. Own dates are whole days, re-dated ones never are. The front: up to 2 titles released in the last
  30 days, newest first (a 4-newest lead that never changed was most of what a TV row shows -- owner, 2026-12-08), then
  the lowest `Turn` draws: a hash of library, turn and title, where a title's turn is (day number + its own phase) / 3,
  so each title's draw renews every 3 days, a third of them each day -- about 5 of 16 change daily, with no state
  kept. The drawn ones are then shuffled by a per-day hash. Measured on synthetic libraries of 40-150 titles: 4-5.5
  new a day (1-9), the first card the same as the day before on at most 4 of 59 days.
- **Novedades jitter** (`Rotation.Jitter`, `RotateRows`): a Novedades library's titles are dated by place after
  adding a per-day draw of 0 to 6 to each rank, so each moves at most 6 places a day and the best stay near the top.
  Membership and the order the library is filled in (shows up to `ShowsPerLibrary`) still follow the rating.
- **Personal order** (`PersonalRowOrder`, `RowOrder`; owner decision 2026-12-13): `RecentLibraries.Personal` reorders
  every Novedades, platform, genre, series and custom library (not in season) inside their band. A row's score
  (`RowOrder.Scores`) is half `RecentLibraries.Affinity` -- its three most common genres (plus its country) against the
  person's taste -- and half `RowOrder.Usage` -- its titles (TMDB keys: provider id, or `portalito_tmdb` in a mirrored
  show's `tvshow.nfo`) among the person's last 200 played, halved every 40 back -- each scaled to the person's best row,
  plus 0.15 for a Novedades row. Scores are blended 70/30 with the previous day's (`RowOrder.Smooth`; kept in
  `portalito/orden-filas/<user>.json` with the day and that day's base, so several runs in a day don't compound), and
  the order starts from the person's current one, a row passing the one above only by 10 % (`RowOrder.Steady`). Each
  change is logged as `Row order: <user> moved <row> 7→3, ...`.
- **Logo cards** (`LogoCards`): a folder whose landscape image is byte-identical to its backdrop gets
  `CollageRenderer.RenderWithLogo`; `.portalito-logo-card` holds the size written.
- **Live events** (`Events/`; owner decision 2026-12-13): `FeaturedEvents` keeps the events in `portalito/eventos.json`
  (pictures in `portalito/eventos/`), in memory, apart from the settings so saving one never queues a sync.
  `PortalitoEventsController` (admin) checks the channel (a `TvChannel` by name or alias) and makes the picture
  (`EventPictures`: a given photo, else the page's `og:image` -- generic ones skipped, resizable CDNs asked for 1920 wide
  --, else `CollageRenderer.RenderEvent`'s badge card; the marks top right, clear of the banner's text). `GET
  Portalito/ForYou?events=true` -- the web banner and Wholphin's "Destacados" ask for it -- puts the events showing now
  for the caller (from `LeadMinutes` before the start to the end, `IsFor`, live TV permission, channel visible) first,
  as the channel's DTO renamed to the event (its `StartDate` the event's start), on top of the six. Each event has two
  pictures: "PRÓXIMO" for the 12 hours before its start (`LeadMinutes`), "EN VIVO" from it (`ImagePathAt`); the banner
  says "HOY · 6:30 p. m." or "EN VIVO" from `StartDate`. `EventClock` (hosted, every 30 s) puts the picture on the
  channel item as backdrop and thumb while the event shows (again if a guide refresh took it off) and takes it off
  after, sends the start notice (`DisplayMessage` with `TimeoutMs`, to sessions with a socket that aren't playing) and
  drops events a week old. The banner re-asks on a return to the home after `REFRESH_MS` (replaced only when its titles
  changed) and its "Ver en vivo" presses the channel page's play button; Wholphin reloads its rows whenever its home
  shows.
- **Porque viste X** (`BecauseYouWatched`, singleton): an index of the plugin's libraries' titles by TMDB id (movies by
  provider id, series by `portalito_tmdb` in `tvshow.nfo`), rebuilt every 30 min; per person, the latest titles watched
  (played, in progress, then imported) are tried in turn, each one's TMDB recommendations kept when 5+ are in the index,
  unwatched and visible to the person (`IsVisibleStandalone`: a query by ids skips the library check). Kept 30 min per
  person; one build per person at a time; a TMDB failure costs only that title's row, a whole failure is retried after
  5 min. A series counts as watched only if one query (an episode per series, `Started`) finds it started and it has no
  unplayed episode left (asking every series took ~0.5 s each: 11 s of a 12 s build). Each person's rows are also kept
  in `portalito/porque-viste/<user>.json`, read back after a restart. Wholphin keeps its home (row titles) for hours, so
  its row asks by slot *and* title (`Row`/`Pick`): the kept row with that title or none, never another row's titles; an
  old or missing set is rebuilt in the background on that call.
- **Web home script** (`Web/banner.js`, served by `PortalitoWebController`, added to `/web/index.html` by
  `HomeTitlesMiddleware.WithBanner` with `window.ptlHome` flags): "Destacados" banner above the home sections
  (`Portalito/ForYou?limit=6`) and "Porque viste X" rows after the new titles' rows (found by library id,
  `ptlHome.newIds`). It watches the DOM, so it survives the web client's page changes; a failure leaves the home as it
  was. What it shows and keeps is per signed-in user (dropped when another signs in); an empty or failed answer isn't
  asked again for 10 min. The page is always rewritten and sent `no-cache`, even with both off.
- **Local fill** (`LocalFillLibraries`; `Following/LocalFill`, `LocalFillTask`, `LocalFillTrigger`): episodes a local library has past the portal's last one (latest season only, unbroken run, TMDB match) are linked into the mirrored show folders as `fill-SxxEyy.*`; `FollowWriter` leaves those files alone and `IsMirrored` treats them as local files.
- **Local duplicates** (`LocalDuplicateLibraries`; `Following/LocalTitles`, `TitleKeys`, `LocalDuplicateFilter`): a
  local library's movie or series that the portal also has is shown once, as the portal's. `LocalTitles` holds each
  local title's keys in memory (TMDB id, names with TMDB's translations, year); `TitleKeys` gives any movie or series
  its keys; `SearchDedupFilter` (search) and `LocalDuplicateFilter` ("Next Up", resume, similar, suggestions) drop the
  local copy when the portal's is in the same answer.
- **Watched everywhere** (`ShareWatchState`; `Following/WatchShare`, `CopyIndex`, `WatchShareTask`): Jellyfin keeps
  watch data per item; `WatchShare` listens to `UserDataSaved` and puts a watched (or unwatched) mark on the title's
  other copies, found by `CopyIndex` (portal id, TMDB id, season and number). `WatchShareTask` is a first pass over
  everything already watched, then a pass over the change: items it didn't know (`watch-share.known`; one whose ids
  aren't read yet is left for the next pass) and the saves left to share (`WatchShare` keeps them in
  `watch-share.pending.json` across a restart). It runs daily, ten minutes after movies or episodes stop being added
  (`ItemAdded`, and `ItemUpdated` while waiting; at most an hour after the first), and on a start when the last pass is
  older than 23 h. A channel item has no provider id: its copies are the library items with the portal id in its
  channel id (`CopyIndex.ChannelPortalId`), so a title watched from the channel is marked in the libraries; each pass
  carries the movies watched in the channel onto copies that arrived later (the episodes once, `watch-share.channel`).
- **Direct HLS** (`DirectHlsUsers`, Wholphin only; `Following/DirectHlsFilter`, `KeyframeIndexes`,
  `Catalog/TsKeyframes`): a title's keyframes are indexed once from its TS packet headers -- the video PID from the
  PMT, a keyframe = a packet of it with `random_access_indicator`, its time the PES PTS (same 677/1,767/3,529 keyframes
  as ffprobe on three titles) -- reading the file through the VOD relay in 24 ranges at once, one title at a time,
  saved under `portalito/keyframes/<contentId>.json`. `/Portalito/vodhls/<id>.m3u8` (signed, never expiring, with the
  public base address it was made for) lists parts from keyframe to the first keyframe 6 s later as byte ranges of
  `/Portalito/vodts/<id>.ts` (the relay with Range), the PAT+PMT as `EXT-X-MAP`. On playback info for a listed person
  on Wholphin with the index built, the answer's source becomes that playlist: remote, `hls`, direct play only.
  For the Android TV, Android and Roku apps (`KeyframeHlsUsers`; `DirectHlsFilter.OtherApps`) the same
  playlist replaces the answer's `TranscodingUrl` (relative, as Jellyfin's own), only when the answer is a plain copy into
  `.ts` HLS (`CopiesIntoTs`: the URL's `VideoCodec`/`AudioCodec` include the file's, first audio track, no size/bitrate
  limit under the file's, no transcode reason that forces an encode, no channel/sample-rate limit under the sound's, no `allow*StreamCopy=false`,
  subtitles not burned in). With the index built and the first sound track asked for, the request carries
  `DirectHlsFilter.Marker`, so `StreamSubtitlesFilter` leaves the profile alone and text subtitles stay
  external files; an unindexed title's first copy starts the index.
  The filter is added first, so it marks the request before the others (the subtitles filter leaves it) and rewrites
  the answer after them (FollowPlaybackFilter turns direct play off). A title without an index plays as before and
  starts one
  (only a play starts an index: for that title and the next episode; opening a page doesn't). Measured on local: 60 parts decoded alone each start on their keyframe at the listed time.
- **Direct live TV** (`DirectLiveUsers`, Wholphin only; the same `Following/DirectHlsFilter`): on playback info for a
  listed person on Wholphin, a channel file of an IPTV "En vivo" library (`IptvLive.StreamIdOfFile`: an `iptv_` folder,
  a `x<stream id>` code) whose picture the server read as H.264 or HEVC, not interlaced, is answered as
  `/Portalito/xtvd/<stream id>.m3u8` (signed with the public base address, never expiring): remote, `hls`, direct play
  only. That route serves the channel's one shared playlist (`xtv/`'s) with each segment address moved from the
  server's own base to the public one -- a segment's signature covers its upstream address and expiry, not the host.
  Nothing is encoded: a live playlist has no bitrate, so Jellyfin encoded these at the app's top bitrate (a 3 Mbit/s
  channel went out at 45-55, a 10 Mbit/s one at 90; measured 2026-12-13). When Wholphin's player fails it asks again
  with direct play off and gets the server's encoding (`RefusesDirectPlay`).
- **Search** (`Following/SearchDedupFilter`, an MVC action filter on `/Items` with a `searchTerm`, which the family's
  apps use to search; `/Search/Hints` is left alone): only movies and series, and only an answer that fits in its
  first page (a page cut by the limit is left whole, so no app takes a short page for the last one). a portal title is an item of the channel and a copy in each library that holds it, so search listed it
  several times. Copies are joined by portal id (`ProviderIds.portalito`, the folder tag, a channel item's
  `VodItemId`) or by kind + plain name + year (the item's name, and for a library copy the portal name its folder
  keeps: a channel show has its own id). One per title is kept where its first copy was: the one with the caller's
  progress, else a library copy, else the first; `TotalRecordCount` drops by as many. Anything not Portalito's is left.
- **Copies in progress** (`RecentFiles.PreferWatchedCopies`): when the portal has two copies of a movie and the TMDB
  match lands on the other one, a movie someone is watching in a library stays as that copy (matched by the TMDB id
  in its `movie.nfo`), rather than being kept beside the new copy -- only when it would keep its folder (same title
  and year, so Jellyfin keeps the item) and the new copy isn't being watched itself.
- **Metrics** (`GET Portalito/Metrics`, admin key; `Metrics/PortalitoMetrics`): Prometheus text. Gauges are read at
  scrape time from what's already kept (`LiveCheckStore`, the identity pool; main feeds as `LiveThumbs.MainFeeds`
  picks them); counters are fed where things are already counted or logged -- `PortalMeter.Add` (also as running totals),
  `LiveActivity.Add`, the IPTV stall switch, the "Playback start" timing. Never reset; a restart starts them at zero.
- **TV app** (`Tv/TvHome`, `PortalitoTvController`): `GET Portalito/Tv/Home`, for any signed-in person, answers the coming
  events for them on channels they can see (`EventClock.CanSee`), the main channels (`LiveThumbs.MainFeeds`, those failing
  their checks left out) with the programme from the public guide file, and the notice (`TvNotice`). Pictures are the
  items' own, by type and tag. It only reads what's already kept: no stream, no request to a source, no task.
- **Users** (`Users/UserSetup`, an `IHostedService`; `NewUserConsumer` for Jellyfin's `UserCreatedEventArgs`): each
  step once per user, remembered in `portalito/users.json` so later admin changes stay.
  - **New user** (`NewUserSetup`): 20 s after creation (the dashboard saves its access choices right after creating),
    every library and channel, no live TV; then `ForYouSyncTask` builds their "Para ti". `POST Portalito/Admin/FixUsers`
    does the same for users who can't open the channel, which the config page flags.
  - **Hidden** (`HideUsersFromLogin`): `IsHidden`, so the sign-in screen lists nobody.
  - **Web home sections**: a user without saved home sections gets resume, next up, latest, … and the library tiles
    last. They're the web client's "usersettings" display preferences (client `emby`), whose id Jellyfin derives as the
    MD5 of the UTF-16 name (`UserSetup.WebSettingsId`).
  - **Admin-only libraries** (`AdminOnlyLibraries`, `UserSetup.KeepOut`): not once but every time -- at start-up, at
    once when a user is created, 2 s after a burst of edits (`UpdatedUserConsumer` for `UserUpdatedEventArgs`, which
    12.4 raises only for a policy change or a rename -- not for the plugin's own `UpdateUserAsync` -- so there's no loop),
    when the setting is saved, and hourly. A pass that changed someone is repeated after 2 and 10 min: other tasks save
    users from copies read earlier, which can bring "all libraries" back. While a configured name matches no library (a
    rename gives a library a new id), nothing new is handed out. Once it ran, new libraries keep reaching the lists even
    if the setting is emptied. "All libraries" becomes the list of every other library; a list
    loses them. Libraries new to the server since the last look (remembered in `users.json`; the first look only
    records) are added to every list, except the plugin's own (a `portalito-*.txt` marker), which have their own rules.
- **Matches**: a TMDB title's portal match is cached a week, a miss a day (`DiscoveryBrowser`), so a daily run doesn't
  search the portal again for titles it already placed.
- **When**: `RecentSyncTask` ("Sincronizar Portalito · Novedades") daily at 4:00 (not at startup: a full run is thousands
  of portal calls), one library after the other (one failing doesn't stop the rest). A show's episodes are fetched
  again only when there may be something new (`ShowMirror.IsDue`): never written, written under another files stamp,
  or older than 20 h **unless** the portal listing's fingerprint of the season that brought it (`ShowMirror.Signal`:
  `updateCount` episodes uploaded, `volumnCount` planned, `updateTime` — on every listing and search item, measured
  2026-12-06) is the one it was fetched with, trusted for 7 days (a weekly safety refetch). The shows due are fetched
  three at a time (`PrefetchAsync`), each once even when several libraries hold it, then written in order. Measured on
  the test server: a night with everything due 11 min (it was 17–37 min on the family server, one show at a time); a
  night with nothing new 1 min 20 s, 10 of 1,050 shows fetched. Saving the settings queues it when a
  library was switched on; the config page's **Sync libraries now** runs it by hand (`POST Portalito/Admin/SyncLibraries`).
  `GET Portalito/Admin/Status` gives the page each library's state and title count, the sync's state and the last test.

### Proxy limits

- Upstream segment/VOD/image requests must answer with headers within 20 s (`HeadersTimeout`; scoped to the wait
  for headers, never the body), so a stalled CDN fails over instead of hanging.
- A live playlist answering 409 (license in use elsewhere) re-resolves at most once per 30 s (`ConflictBackoff`), on the
  same identity (see "Live identities").
- Portal live playlists keep steady sequence numbers (`LiveSequencer`, one per channel in `LiveSequencers`, owned by the
  runtime so a proxy rebuild keeps them): the CDN's MEDIA-SEQUENCE plus an offset that moves only when files already
  served (told apart by file name) confirm a shift of at most 2. The CDN sometimes lists the same files one number off,
  and ffmpeg, which follows a live playlist by number, then re-read a played segment (copied audio back in time) or
  skipped one.
- Portal live segments are read whole before relaying (`FetchWholeSegmentAsync`) and fetched again when the CDN breaks
  off or stalls, so ffmpeg never gets a short segment. (IPTV segments: see the next point.)
- IPTV live channels hold one panel connection per channel, whoever watches (measured 2026-12-09 on an account of 8;
  `GetXtreamLivePlaylistAsync`). The account's playlist address redirects to a session address and opens a new session
  every time it is asked: a player reloading it held two connections, three players used up the eight. So the proxy
  keeps the session address per channel (keyed by the account's address for it) and asks that one again for every
  viewer, shares each answer for 2 s, and fetches each segment once for all of them (`GetXtreamSegmentAsync`, kept 45 s;
  a session whose segments were each asked several times stopped being fed after a minute or two). The panel is asked
  whether or not the viewer who triggered it is still there, so a session it opened is never left unused.
  - A first playlist may take 30 s (the panel starts a channel when it is asked for: 15-21 s measured); a failure to
    open one answers the requests queued behind it for 5 s.
  - ffmpeg ends a stream whose playlist it reloaded three times for nothing (about 20 s, no error). So a list with
    nothing new, once a segment is overdue (target duration + 2 s), is not handed out: the request is held and the list
    asked again every 2 s, up to 25 s.
  - A session that stops answering, or lists nothing new for 16 s (`StallAfter`: 1.5 target durations at least -- the
    panel restarted the channel and the old session repeats its last list), is replaced within the same request. A
    replacement that didn't get the channel moving isn't repeated for 30 s, doubling to 5 minutes (`StallRetryAfter`):
    a channel off the air would otherwise open a session every 16 s.
  - `RestartNumbers` keeps the sequence numbers going up when the restarted channel numbers from 0 again (ffmpeg would
    otherwise wait for numbers it already passed). A segment is its file name, length and number; a list that went
    back is a restart unless it still holds one in place and ends at most 2 before the last one (a new session of the
    same run). On a restart the segments kept under the list's names are dropped: the names are reused.
  - A segment over 32 MB, or one without a length that doesn't end (a stream), is relayed as it comes, unshared; a host
    that sent such a stream is remembered for 10 minutes. Playlists are capped at 1 MB.
- Posters on loopback/private/link-local hosts are refused; buffered posters are capped at 10 MB.
- `PortalitoRuntime` rebuilds the portal client, signer and proxy only when portal settings change (`CoreFingerprint`);
  TMDB, rows, image URL and Siguiendo settings don't sign the account in again or drop playing sessions.

## Live TV service

`PortalitoLiveTvService` exposes the portal's channel list and guide to Jellyfin's Live TV section. Each
channel's media source is its signed proxy playlist URL; no portal call is made until ffmpeg fetches it.
The guide comes from `v3/getProgram` (`EpgMapper`); its times carry no zone, so they're read in
`EpgTimeZone`.

## TMDB

`TmdbClient` (optional, needs a key) does three things:

1. **Enrichment** — fills a listing's blank synopsis/poster (and year/rating when already looking one up),
   matched by IMDb id when the portal gives one, else by title + year. Bounded concurrency and budget per
   listing; answers cached a week (misses too).
2. **Destacado lists** — fetches the configured TMDB lists for `DiscoveryBrowser` (see
   [DESTACADO.md](DESTACADO.md)).

3. **Latin American names** — the portal files some titles under their Brazilian Portuguese name (often twice: a
   Portuguese-named copy with the English name as `alias`, next to a Spanish-named one). No Portuguese names are shown
   (owner decision 2026-12-06):
   - `DiscoveryBrowser.PickMatch` prefers the copy whose own name is the es-MX title over one matched by its alias;
   - library movies (`RecentMovie.ShownTitle`) and series (`MirrorShow.ShownName`) get `TmdbClient.LatinTitle`:
     TMDB's es-MX title when it's a translation (differs from the original), or when the portal's name is the pt-BR
     title (`PortugueseTitleAsync`; Latin America often keeps the English original); else the portal's name. Only the
     nfo `title`/`showtitle` changes: the folder (and so the item and its watch data) keeps the portal's name;
   - the channel (`PortalitoVodChannel.WithLatinNamesAsync`, `Catalog/LatinNames`): a name that looks Portuguese
     (`MaybePortuguese`, a loose regex) is looked up once — es-MX lookup, else a pt-BR search
     (`LookupByPortugueseAsync`) — and the answer kept in `portalito/latin-names.json` ("=" = keep the portal's
     name). Lookups run in the background past the listing's budget, six at a time. Jellyfin copies a channel item's
     name only when it first saves it, so `SaveNamesAsync` writes the new name onto the saved item; the channel's
     `DataVersion` carries `LatinNames.Generation` (renamed count / 50) so cached listings (3 h) are rebuilt as names
     are learned. A renamed title whose Spanish copy is in the same listing is left out;
   - `TitleNames` (setting, `LatinNames.ParseOverrides`) names titles TMDB can't place, and wins over TMDB.

TMDB never decides what plays: everything played is the portal's.

## Asking the portal and its CDN for less

A portal title costs a play permission (`startPlayVOD` + the CDN route) and reads from the CDN; a library image costs a
download. What follows keeps that to what is needed. Measured on a large household server on 2026-12-12 unless said.

### What is asked, counted

`Portal/PortalMeter` counts portal API calls by path, play permissions by the feature that asked (a start, the
warm-up, the video cache, the track scan, the next-up preparation, a library copy's page or start, the proxy itself),
kilobytes really read from the CDN and requests answered from disk by reader (an app, ffmpeg, the keyframe index --
which reads under its own User-Agent -- the cache, the warm-up), and library images from disk or downloaded. A feature
names itself for its flow with `PortalMeter.As(...)` (an `AsyncLocal`). `PortalMeterLog` writes the totals to the log
once an hour and when the server stops: `Portal use: {json}`. Nothing else records them.

### Whole titles on disk (`VodCache`)

- `Cache/VodCacheStore`: whole files, one per portal content id (`{id}.ts` with a `.json` note; `.part` while
  downloading, resumed by Range, a `.size` note so a part is only carried on while the file still measures what it
  did). A file is renamed into place only once whole and flushed, after its note is written; loading a folder adopts a
  whole file whose note is missing or damaged and deletes nothing. Its own subfolder of `VodCachePath`; 50 GB of free
  disk always left.
- `Cache/VodCacheTask` ("Guardar títulos Portalito en disco", every 30 min, and 45 s after a portal title starts or
  stops -- `VodCacheTrigger`) works out what to keep with `VodCachePlan`, most pressing first: the episode after what is
  playing, what each person active lately is part-way through, the episode after each of those, their next episodes.
  What is playing is protected but not fetched. One download at a time; the wanted list is read once per 5 minutes of
  a run, and only a list just read may delete anything. A title nobody wants is deleted 48 h later, or sooner when a
  wanted one needs its room; a failed title waits an hour, one that didn't fit waits for room.
- Served from disk by `PortalitoProxyController.RelayVodAsync` -- where `vod/`, `play/` and `vodts/` meet -- before the
  proxy is asked for anything, with Kestrel's minimum send rate off. `PortalitoVodChannel` builds a kept title's source
  from its note (container, subtitles; asked again in the background once a day, at most hourly) without resolving it,
  and the warm-up leaves kept titles alone. With the cache on, the next episode for a Direct-HLS user is saved first
  and its keyframes indexed from disk (`WarmUpFilter`, 60 s wait, else from the CDN as before).

### Reading a title's tracks

- **At every start of a library copy** Jellyfin probes the `.strm` again, whatever it has saved. With the server's
  window (200 s) that read ~67 MB of the file. `Channels/ShortProbe` wraps the server's `IMediaEncoder` registration
  (a `DispatchProxy`; every call passes through, exceptions unwrapped; left alone if it isn't registered by type) and
  gives readings of the plugin's own title addresses (`/Portalito/play|vod|vodts/`) the channel's 10 s window: ~4 MB,
  same streams and runtime on 30 of 30 titles compared. Local files, the IPTV source and live channels keep the
  server's window -- lowering it server-wide lost the picture size of image subtitles on 11 of 62 local files.
- **Channel titles:** `Channels/TrackStore` keeps each probe on disk (`portalito/tracks/`, 30 days; IPTV keys in
  memory only), so a restart doesn't cost a probe.
- **Library copies:** what Jellyfin read of a copy -- streams, runtime, picture size and its subtitle files -- is kept by
  the title's portal id (`TrackStore.SetLibrary`, 180 days; kept only once the copy's subtitles are settled, and kept
  again when old or when another reading finds other tracks). Another copy of the title, or the same one after its
  folder is written anew, is filled in from it (`EpisodePreparer.FillFromKeptAsync`: `IMediaStreamRepository` plus the
  item's runtime and size) on page open, by the track scan and when next episodes are prepared -- not at a start, where
  Jellyfin reads the copy anyway; there it is only kept.
- **Ahead of time:** `Following/TrackScanTask` ("Leer pistas de Portalito", 01:30, setting `TrackScan`) reads the movies
  and one episode per season, per library, with no read episode; 20 s between titles, 90 s per reading, at most
  `TrackScanPerRun` (300) and 140 minutes, yielding to anyone watching and to the video cache. A season with a failed
  episode waits a week and that episode a month; five failures in a row, or one reading that goes unanswered, end the
  night.

### Images

`Following/ImageStore` keeps every library image once by its address (`portalito/images/`, hashed), behind
`ShowMirror.DownloadAsync`, which all library writers fetch through: a show in three libraries, or a folder written
anew, no longer downloads its images again (2 GB a day measured, 61 % already on disk). Used 30 days from its download,
then fetched again (an address can change picture); only real image bytes are kept; oldest go first past 10 GB; swept
in the background once a day.

## Scheduled tasks

| Task | Schedule | What it does |
|---|---|---|
| Sincronizar Portalito · Siguiendo | at startup, every 2 h, and after a channel episode stops | mirrors followed series into the hidden Next Up library (see above) |
| Actualizar Portalito · Para ti | when someone finishes a movie or episode, or marks a title watched, unwatched or a favorite (at most every 30 min); after a new user is set up | rebuilds only the per-user "Para ti" libraries (see above) |
| Actualizar Portalito · En vivo | every hour | re-reads only the "En vivo" libraries (portal folders and IPTV categories, "En vivo · Eventos" included), so a channel added or dropped during the day shows up or goes within the hour; skipped while the nightly sync runs |
| Sincronizar Portalito · Novedades | daily 04:00 | keeps the visible "Novedades" and category libraries (best-rated recent releases; Netflix, genres...) for the home's Recently added rows (see above) |
| Logo del canal Portalito | at startup, Sundays 03:20 | gives the channel whichever of its images (logo, banner, backdrop) it lacks; Jellyfin only asks a channel for images when it first creates it. Hand-set images are kept |
| Reparar series Portalito | at startup, Sundays 03:45 | fills runtimes and episode seasons into titles Jellyfin saved before they were known (what Continue Watching needs) |
| Indexar catálogo Portalito | Sundays 04:00 | walks the catalogs and live categories so their items exist in Jellyfin's library and show up in search |
| Reparar imágenes Portalito | Sundays 03:30 | re-applies the folder collages Jellyfin's image providers may have replaced |
| Unificar vistos Portalito | daily 05:00, and 10 min after titles stop arriving (1 h cap); a missed day is made up at start | gives copies that arrived the watched marks their other copies have (`ShareWatchState`) |
| Relleno local Portalito | daily 06:30, and 3 min after episodes change | puts local episodes into the portal's shows (`LocalFillLibraries`) |
| Guardar títulos Portalito en disco | every 30 min, and 45 s after a portal title starts or stops | keeps on disk what people are about to play (`VodCache`, see above) |
| Leer pistas de Portalito | daily 01:30 | reads ahead the tracks of movies and one episode per season (`TrackScan`, see above) |

## Caches at a glance

| What | Where | Lifetime |
|---|---|---|
| Channel listings | Jellyfin's channel cache, a file per folder keyed by `DataVersion` + the channel's cache key (`IHasCacheKey` → changes on every config change and restart) | 3 h, or until the date, `DataVersion` or the configuration changes |
| Catalog parent ids, genre/year vocabulary, collage posters, top-rated rankings | `CatalogBrowser` | 24 h |
| TMDB enrichment matches, artwork, finished seasons, Portuguese titles | `TmdbClient`, saved after each sync to `<data>/portalito/tmdb-cache.json` and loaded at start (`SaveCache`/`LoadCache`) | 7–14 days |
| TMDB lists (Destacado) | `TmdbClient` | 6 h |
| Reconciled Destacado rows / per-title portal matches | `DiscoveryBrowser` | 6 h / 1 day |
| Title runtimes | `RuntimeStore` (`<data>/portalito/runtimes.json`) | permanent |
| Followed shows | `FollowStore` (`<data>/portalito/following.json`) | while followed; episode lists refetched every 12 h |
| CDN sessions | `StreamSessionCache` | until shortly before the CDN auth expires (max 2 h) |
| Whole title files | `VodCacheStore` (`<data>/portalito/video-cache/`, or its own subfolder of `VodCachePath`) | 48 h after nobody wants them; `VodCacheMaxGb` |
| Channel titles' tracks | `TrackStore` (`<data>/portalito/tracks/`) | 30 days |
| Library copies' tracks and subtitle files | `TrackStore` (`<data>/portalito/tracks/*.library.*`) | 180 days, or until another reading differs |
| Library images | `ImageStore` (`<data>/portalito/images/`) | 30 days from download; 10 GB |
| Keyframe indexes (Direct HLS) | `KeyframeIndexes` (`<data>/portalito/keyframes/`) | permanent; rebuilt when the file's size changes |
| Subtitle files from the portal | `SubtitleFileCache` (Jellyfin's cache folder, `portalito-subtitles`) | until Jellyfin's cache clean-up |
| "Para ti" titles held | `<data>/portalito/parati/held-<user>.json` | a recommendation stays 24 h (a third of the library at most) |
| "Porque viste" rows | `BecauseYouWatched` (memory + `portalito/porque-viste/`) | rebuilt in the background after 30 min; the homes never wait for it; survive restarts |
