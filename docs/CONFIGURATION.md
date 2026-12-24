# Configuration reference

All settings live on **Dashboard → Plugins → Portalito** and are persisted by Jellyfin in the plugin's
config XML. The page has seven tabs -- **Connection** (portal, account, device, the TMDB and fanart.tv keys; protocol
details folded under *Advanced*), **Home screen** (order and look of the rows, Wholphin), **Libraries** (which
home-screen libraries exist, this server's own libraries, watched marks), **Playback**, **Channel** (Destacado, channel
image, guide), **IPTV** and **Users & server** (users, import/export, network, signing secret). Each tab is a few cards,
one subject each; a description shows its first sentence and opens the rest with **More**. Above the tabs: **Find a
setting** (searches every tab by name, explanation or setting id), a status strip (last connection test, a missing TMDB
key, libraries on, library sync) and, while a new server still lacks something, the steps left to set it up. Settings
that list people or libraries show the server's own as buttons to tick (**Type names instead** brings the text box
back); a setting that depends on another one, or on the TMDB key, says so while that is off or missing. The Save bar
stays at the bottom, counts the unsaved changes and can discard them. Nothing service-specific is baked into the build: every field defaults to empty (or `false`) — the one
exceptions are `FeaturedRows`, whose default is a set of generic TMDB lists, and `LiveLibraryFolders` (`Colombia; Deportes`) — and the plugin is inert until
the required ones are set. Saving takes effect immediately — no restart.

Each field also has a `.env`-style key (`PORTALITO_*`, listed in [`.env.example`](../.env.example)) used by
the page's **Import / export** box. Keep your real values in a git-ignored `.env`; never commit them.

## Required

| Field | `.env` key | What it is |
|---|---|---|
| `TripleDesKeyHex` | `PORTALITO_TRIPLE_DES_KEY_HEX` | The portal's request-body 3DES key, 32 or 48 hex chars. |
| `Hosts` | `PORTALITO_HOSTS` | Portal API hosts, comma-separated, primary first (scheme/path stripped). |
| `AppId` | `PORTALITO_APP_ID` | The app id sent as `appId`, the `apk` header and the CDN `App` header. |

## Client identity

| Field | `.env` key | What it is |
|---|---|---|
| `ApkVersion` | `PORTALITO_APK_VERSION` | Sent as `apkVersion` (body) and `App-Version` (CDN). |
| `DeviceSn` | `PORTALITO_DEVICE_SN` | The free-tier device serial. **Leave blank to auto-provision** (see `SnTokenSalt`); the serial the plugin gets is saved here. |
| `DeviceDrmId`, `DeviceToken`, `DeviceReserve1` | `PORTALITO_DEVICE_DRM_ID`, `…_TOKEN`, `…_RESERVE1` | Optional device fields; the portal accepts them empty. |
| `SnTokenSalt` | `PORTALITO_SN_TOKEN_SALT` | Derives a new device serial as `MD5(snToken + salt)` during provisioning, when the portal doesn't return one. Also enables automatic re-provisioning when a saved serial stops working (`aaa100080`). |

## Account (optional)

| Field | `.env` key | What it is |
|---|---|---|
| `AccountEmail`, `AccountPassword` | `PORTALITO_ACCOUNT_EMAIL`, `…_PASSWORD` | Log in with an account instead of an anonymous device. Live TV, the catalog and VOD work either way (measured 2026-12-09: a free device opens the same channels). An account holds one session at a time — logging in here signs out the device that used it before, so a dedicated account is best. Both or neither. |

## Live TV: several channels at once

| Field | `.env` key | What it is |
|---|---|---|
| `LiveExtraDevices` | `PORTALITO_LIVE_EXTRA_DEVICES` | Extra free devices for live TV (0–12, default 2). The portal grants one live license per device or account: a second channel on the same one takes the license away from the first, and both stutter. Each different channel being watched gets its own identity — the main one first, then these — so N extra devices let N + 1 different channels play at once. The same channel watched twice shares one. When all are busy a new channel is refused (503) rather than cutting someone off — unless one of them has been silent for 25 s (its player is gone: somebody flipping channels), whose identity it takes. The devices register themselves on first use; their serials are saved in `LiveDeviceSerials` (not on the page) and reused after a restart. 0 = one channel at a time, as before. |

## Secondary source: IPTV / Xtream Codes (optional)

An optional second media source. When all three fields are set, the portal's own movies and series can also
play from this IPTV account — matched by TMDB id (series) or title+year (movies). The stream is always proxied
through the plugin, so the credentials never reach a client.

| Field | `.env` key | What it is |
|---|---|---|
| `XtreamBaseUrl` | `PORTALITO_XTREAM_BASE_URL` | The Xtream panel URL, scheme and port included, e.g. `http://host:8080`. No trailing slash. |
| `XtreamUsername`, `XtreamPassword` | `PORTALITO_XTREAM_USERNAME`, `…_PASSWORD` | The IPTV account credentials. |
| `PlaybackSource` | `PORTALITO_PLAYBACK_SOURCE` | Which source a title plays from — decided here, never at playback. One of `PortalOnly` (default), `IptvOnly`, `PortalThenIptv`, `IptvThenPortal`, `Auto`. The two "Then" modes serve the primary and fall back to the backup only if the primary can't be resolved; `Auto` lets the source-health task pick the primary from whichever source is reachable. |
| `IptvLiveLibraryFolders` | `PORTALITO_IPTV_LIVE_LIBRARY_FOLDERS` | Empty by default. The account's **live categories** kept as home-screen libraries, one each ("En vivo · Name"), after the portal's own live ones: for channels the portal doesn't carry. `;`-separated category names, matched in any case with accents and the symbols panels decorate names with optional, each optionally `Category = Name to show` (without one, the category's own name minus its symbols). On the page (**Libraries**) the account's categories are checkboxes with their channel counts, and a ticked one has a box for its row's name. Works like `LiveLibraryFolders` below — one copy of each channel first, logo cards, never in "Continue watching" — with the channel names cleaned of country, quality and operator tags. Independent of `PlaybackSource` and of the "TV IPTV" tab. A category the account doesn't list is skipped (its library is kept as it was); one that would be named like another library isn't built. |
| `IptvEventChannels` | `PORTALITO_IPTV_EVENT_CHANNELS` | Empty by default. Parts of channel names, separated by `;` (any case and accents), gathered from **every** live category of the IPTV account into one library, "En vivo · Eventos" (at most 150 channels; adult categories are never searched). For channels that only carry events and sit in a category too big to keep whole, e.g. `LA LIGA TV; DAZN; PARAMOUNT+`. Needs the IPTV source. |
| `LiveThumbChannels` | `PORTALITO_LIVE_THUMB_CHANNELS` | Empty by default. Channel names, separated by `;` (any case and accents), whose "En vivo" card shows what's on now: a frame of the channel, its logo in a corner and the programme from the guide, refreshed by every run of "Revisar canales en vivo" (every 30 minutes) from the segment its check reads. Only each channel's main feed: the one named plainly, from the portal before the IPTV account, working by the live checks. Each "En vivo" row also starts with these channels, each by its plainly named feed in that row, in this setting's order. |
| `TvNotice` | `PORTALITO_TV_NOTICE` | Empty by default. A short notice for everyone's Android TV app, on one line and at most 200 characters, sent with `GET /Portalito/Tv/Home` until it's cleared. |

Every person watching an IPTV live channel shares **one** of the account's connections per channel, however many
they are: three channels being watched use three connections. The connection test's **IPTV source** line shows how
many the account allows and how many are in use.

## Portal protocol (Advanced)

| Field | `.env` key | What it is |
|---|---|---|
| `PortalCode` | `PORTALITO_PORTAL_CODE` | Sent as `portalCode`. |
| `ApiBasePath` | `PORTALITO_API_BASE_PATH` | The path prefix on each host, e.g. `/api/core/`. |
| `PortalApkVer` | `PORTALITO_PORTAL_APK_VER` | The `apkVer` header (distinct from `ApkVersion`). |
| `PortalSpkgVer` | `PORTALITO_PORTAL_SPKG_VER` | The `spkgVer` header and the body's `sysVersion`. |
| `PortalUserAgent` | `PORTALITO_PORTAL_USER_AGENT` | User-Agent for API calls. |
| `CdnUserAgent` | `PORTALITO_CDN_USER_AGENT` | User-Agent for CDN (stream) requests. |
| `LoginPasswordSalt` | `PORTALITO_LOGIN_PASSWORD_SALT` | Appended to the password before hashing at login. |
| `LiveColumnCode` | `PORTALITO_LIVE_COLUMN_CODE` | The column code whose children are the live categories. |
| `AllChannelsColumnId` | `PORTALITO_ALL_CHANNELS_COLUMN_ID` | A live column listing every channel (optional). |
| `Catalogs` | `PORTALITO_CATALOGS` | VOD catalogs for **Descubrir**: `code:Label` pairs, comma-separated, e.g. `movies_root:Películas, series_root:Series`. Order matters (item ids use the index). Empty = no VOD catalogs. |

If `apk`/`apkVer`/`spkgVer` are wrong or missing, portals of this kind typically answer that the app version
is discontinued.

## CDN Content-Auth signing (Advanced)

Live playlists and segments carry a per-request signature:
`sign2 = MD5("token={token}&sign2_method={method}&instance=0&start_moment={ms}" + salt)`.

| Field | `.env` key | What it is |
|---|---|---|
| `ContentAuthMethod` | `PORTALITO_CONTENT_AUTH_METHOD` | The `sign2_method` value. |
| `ContentAuthSaltHex` | `PORTALITO_CONTENT_AUTH_SALT_HEX` | The salt bytes, as hex. |
| `ContentAuthMd5Schedule` | `PORTALITO_CONTENT_AUTH_MD5_SCHEDULE` | Optional: a non-standard round-1 message schedule — 16 comma-separated indices, a permutation of 0–15. Empty = standard MD5. |
| `ContentAuthMd5KOverrides` | `PORTALITO_CONTENT_AUTH_MD5_K_OVERRIDES` | Optional: replaced MD5 constants as `round:hex` pairs, e.g. `42:0123abcd`. Empty = standard MD5. |

With both MD5 fields empty, the signer is plain RFC 1321 MD5 — no reverse-engineered constant ships in the
plugin. A wrong value only shows up as live streams that won't play (VOD doesn't use it).

## Metadata and Destacado

| Field | `.env` key | What it is |
|---|---|---|
| `TmdbApiKey` | `PORTALITO_TMDB_API_KEY` | Optional TMDB v3 key. Fills blank synopses/posters, and powers `FeaturedRows`. |
| `FeaturedRows` | `PORTALITO_FEATURED_ROWS` | Builds **Destacado** from TMDB lists, keeping only titles the portal has. **Pre-filled with 17 default rows** (trending, popular, the Netflix/Apple TV+/Disney+/HBO/Prime Video/Paramount+ series, anime JP/KR, Korean series…), active as soon as a TMDB key is set. Clear it to use the portal's own rows. Syntax, sources and the default list: [DESTACADO.md](DESTACADO.md). |

## Next Up ("Portalito · Siguiendo")

| Field | `.env` key | What it is |
|---|---|---|
| `SortFeaturedByRating` | `PORTALITO_SORT_FEATURED_BY_RATING` | On by default. Lists each Destacado row's titles best-rated first (TMDB's rating in TMDB rows, else the portal's; unrated last) instead of Jellyfin's A–Z. Another order picked in the app's sort menu still applies. How: [DESTACADO.md](DESTACADO.md#rating-order). |
| `FollowLibraryEnabled` | `PORTALITO_FOLLOW_LIBRARY_ENABLED` | On by default. Keeps a TV library, hidden from every user's menus, mirroring only the series people watch in the channel (played in the last 60 days, or marked favorite), so they reach Jellyfin's **Next Up**, which never reads channels. Off stops the sync; it doesn't delete the library (Dashboard → Libraries). How it works: [ARCHITECTURE.md](ARCHITECTURE.md#next-up-the-hidden-portalito--siguiendo-library). |
| `FollowLibraryPath` | `PORTALITO_FOLLOW_LIBRARY_PATH` | Where that library's .strm/.nfo files and posters go. Empty = `portalito/siguiendo` under Jellyfin's data folder. Jellyfin must be able to write it. |

## Home-screen libraries

On the page: **Libraries** tab (the order and look of their rows: **Home screen**). Jellyfin's **Recently added** home rows, like Next Up, are built per library and
never read channels, so Portalito keeps small visible libraries of its own (.strm links, .nfo files and artwork, no
video). They're grouped into **Para ti**, **Novedades**, **Movie genres**, **Series** and **Streaming platforms**, one checkbox each
(plus one per group); every library is **on by default**. Saving applies the change right away: a library switched off
is removed (with its files) within seconds, one switched on is filled by a sync queued at once (a few minutes per
library). Watched movies that were only in a removed library lose their watch state; series keep theirs. The page shows
each library's title count, and why one switched on can't be built ("Choose a catalog", "Needs a TMDB API key"): such a
library is kept as it is (not refreshed) until it can be built again -- only switching it off removes it. Nothing is
removed while the plugin isn't configured. How it
works: [ARCHITECTURE.md](ARCHITECTURE.md#recently-added-the-novedades-libraries).

| Library | Group | Key | Source |
|---|---|---|---|
| Para ti · *user* (one per user who can open the channel) | Para ti | `for-you-<user id>`; `for-you` switches all off, new users included | movies and series TMDB recommends from what that user watched (AniList's fan recommendations for anime they watched), that the portal has; shown only to them, first of all, as wide cards. Trending titles fill in for little history |
| Top 10 de hoy | Top 10 de hoy | `top-10` | TMDB's trending movies and series of the day that the portal has, the first ten, ranked; shared, right after "Para ti", as wide cards with the place drawn on each |
| Series nuevas / Películas nuevas / Anime nuevo | Novedades | `novedades-series`, `novedades-movies`, `novedades-anime` | the catalog chosen for each (below): the best-rated of its recent releases |
| Netflix, Apple TV, Disney+, Prime Video, HBO Max, Paramount+ | Streaming platforms | `platform-netflix`, `platform-apple`, `platform-disney`, `platform-prime`, `platform-hbo`, `platform-paramount` | each network's own series on TMDB |
| Acción, Comedia, Terror, Ciencia ficción, Romance, Animación, Películas de anime, Documentales, En familia | Movie genres | `genre-action`, `genre-comedy`, `genre-horror`, `genre-scifi`, `genre-romance`, `genre-animation`, `genre-anime-movies`, `genre-documentary`, `genre-family` | TMDB discover by genre (100+ votes; 50 for documentaries). "Animación" is western only (no Japanese, Korean or Chinese originals); "Películas de anime" is Japanese only; "Comedia" leaves out horror and animation |
| Series populares, Series mejor valoradas, Series coreanas, En emisión hoy, Anime, Series animadas | Series | `series-popular`, `series-top`, `series-korean`, `series-airing`, `series-anime`, `series-animated` | TMDB popular / top rated / Korean / airing today / Japanese animation / western animation, children's shows included (50+ votes for the last two) |
| En vivo · Colombia, En vivo · Deportes (by default; any folder of the channel's **TV en vivo** tab) | TV en vivo | — (chosen by name in `LiveLibraryFolders`) | that folder's live channels, as logo cards; last of all |
| En vivo · *name* (none by default; any live category of the IPTV account) | TV en vivo · IPTV | — (chosen in `IptvLiveLibraryFolders`) | that category's live channels from the IPTV account, as logo cards; after the portal's live ones |

| Field | `.env` key | What it is |
|---|---|---|
| `LibrariesEnabled` | `PORTALITO_LIBRARIES_ENABLED` | On by default. The master switch: off removes every home-screen library (not Siguiendo). |
| `FanartApiKey` | `PORTALITO_FANART_API_KEY` | Empty by default. A fanart.tv personal key: the "Para ti" libraries then take their posters (1000×1426), landscape cards with the title (≥960 px, else TMDB's), backgrounds and logos from fanart.tv first. Without it they use TMDB's at its larger sizes (w780 posters, original backdrops). Other libraries are unaffected. |
| `CleanHomeRowTitles` | `PORTALITO_CLEAN_HOME_ROW_TITLES` | On by default. Home rows titled by the library's name ("Netflix") instead of "Recently Added in Netflix", for every library, in the web client (browsers and apps that load the server's web client; not Wholphin, Android TV or Swiftfin). People may need to reload once. |
| `ArrangeLibraries` | `PORTALITO_ARRANGE_LIBRARIES` | On by default. Every user's library order -- and so their home rows, on the web and in Wholphin -- is set on each sync: their "Para ti" first, then "Top 10" and their personal libraries (`PersonalLibraries`), then the libraries in season (`SeasonalLibraries`), then the server's own libraries, then Portalito's in the table's order, live TV last. Off, people keep the order they set and Portalito's new libraries go after theirs. |
| `RotateRows` | `PORTALITO_ROTATE_ROWS` | On by default. Rows move a little every day, the same for everyone all day. Platform, genre, series and custom rows: up to 2 titles released in the last 30 days lead, then 14 or so from the whole library, each staying about 3 days (about a third of the front changes daily), in a new order each day; their own dates come back when they leave the front. "Películas nuevas", "Series nuevas" and "Anime nuevo" keep their titles (the best-rated recent releases) and move each up to 6 places a day. Off, the category rows are ordered by release and the new-title rows by rating. |
| `PersonalRowOrder` | `PORTALITO_PERSONAL_ROW_ORDER` | On by default. Each person's rows below the fixed ones -- "Película/Series/Anime nuevos", platforms, genres, series and custom rows, all in one block -- ordered by their taste; "Para ti", "Top 10", personal and seasonal rows stay first for everyone. A row's score adds, half and half, its three main genres (and, for a one-country library such as "Series coreanas", that country) against the genres and countries of the titles they watched lately and of the history imported for them (`ForYouSeeds`: another server, Netflix; from TMDB), and how many of its titles are among their last 200 watched, recent ones counting more; the new-title rows get a small head start. Each day's score keeps 70 % of the day before's (kept in `portalito/orden-filas/`), and a row passes another only with a score 10 % higher, so the order changes slowly. Someone who watched nothing keeps the set order. Needs `ArrangeLibraries`. |
| `SeasonalLibraries` | `PORTALITO_SEASONAL_LIBRARIES` | `Navidad: 12-01 - 01-06` by default. Libraries moved up to just after "Para ti" during part of the year: `Name: month-day - month-day`, `;`-separated; a range may cross the new year. Outside its days a library takes its usual place. Needs `ArrangeLibraries`. |
| `LiveFirstUsers` | `PORTALITO_LIVE_FIRST_USERS` | Empty by default. User names, separated by `,` or `;` (case doesn't matter), whose live TV libraries ("En vivo") come first in their home, on the web and in Wholphin, ahead of "Para ti", instead of last. For someone who mostly watches live TV. Needs `ArrangeLibraries`. |
| `TitleNames` | `PORTALITO_TITLE_NAMES` | Empty by default. Names shown instead of the portal's, for the libraries and the channel: `Portal name = Name to show`, one per line on the page (`;`-separated in `.env`). Portuguese names are already replaced by their Latin American title from TMDB when it knows the title; this is for those it doesn't, and wins over TMDB's. |
| `WholphinHome` | `PORTALITO_WHOLPHIN_HOME` | On by default. With the Wholphin Companion plugin installed, the Wholphin app's home (`/wholphin/homesettings`) is built per person: "Continue watching" and then "Next Up" (two rows, wide, with titles), their "Para ti" (wider; "Populares para empezar" while it holds only trending titles), then their libraries in their order as posters, live TV as small square logos. Off, Wholphin shows the rows saved in Wholphin Companion. |
| `FeaturedRow` | `PORTALITO_FEATURED_ROW` | On by default. Each person's home opens on "Destacados", their first six "Para ti" titles: a rotating banner (backdrop, logo, synopsis, "Ver ahora") on the web, added by a script the plugin serves (`Portalito/Web/banner.js`) and puts in the web client's page; a first row in Wholphin, as large as "Para ti", which continues from the seventh. People may need to reload the web page once. |
| `BecauseYouWatchedRows` | `PORTALITO_BECAUSE_YOU_WATCHED_ROWS` | On by default. Up to two "Porque viste X" rows per person after the new titles: TMDB's recommendations for a title they watched lately (played or in progress, then imported history), among the titles of Portalito's libraries, unwatched, at least 5 each. Web and Wholphin. Needs the TMDB key. Series match once their files carry their TMDB id (within a day of updating). |
| `LogoOnCards` | `PORTALITO_LOGO_ON_CARDS` | On by default. A title with no landscape image of its own -- its wide card is then its plain backdrop -- gets its logo drawn on that card. |
| `TvSafePlayback` | `PORTALITO_TV_SAFE_PLAYBACK` | On by default. The Jellyfin apps for LG (webOS) and Samsung (Tizen) TVs get Portalito's titles encoded to H.264 from the first request, with no stream copy. Copied as they came, the portal's HEVC stopped 40-60 s in on an LG: the app retried under a second play session it never reported, and Jellyfin deleted that play's files. This costs a transcode per TV, so turn on the server's hardware acceleration. Other apps (Wholphin, Android TV, the web) are unaffected. Any app that still loses its stream is logged as "Playback: … asked for a part of a stream Jellyfin had already deleted". |
| `WebSafePlayback` | `PORTALITO_WEB_SAFE_PLAYBACK` | On by default. The web app, in any browser, gets Portalito's titles encoded to H.264 as well. Copied as they come, the portal's HEVC can only be cut on its own keyframes, and after a jump back the new parts didn't fit the ones the player held: a scene played twice, a gap, the sound out of step (measured 2026-12-09); some browsers also decode HEVC poorly. Encoded, every part starts on a keyframe of its own. Uses the server's hardware encoder for each person watching on the web; without one (hardware acceleration off) the web app is left copying. Covers the web app and Jellyfin Media Player (desktop), not Wholphin or the Android TV apps. |
| `DirectHlsUsers` | `PORTALITO_DIRECT_HLS_USERS` | Empty by default (off; being tried). User names, separated by `,` or `;` (`*` for everyone), whose **Wholphin** plays Portalito's movies and episodes as the plugin's own HLS playlist cut on the file's keyframes: no ffmpeg and no encoding, the original picture, and a jump back never repeats a scene or puts sound or subtitles out of step. A title's keyframes are read once, from the packet headers of its file in 24 ranges at a time (about 7 s an episode, 30 s a movie on the family server), started when it is played (that first play goes as before) or when the episode before it plays, so a series runs on directly. A title opened but not played isn't read. Only Wholphin, whoever and wherever: the same person in another app (web, the official Android TV app) plays as that app does. Wholphin plays a remote HLS source by its address; the official Android TV app drops remote sources. Subtitles stay files of their own (`StreamSubtitlesUsers` doesn't apply). The playlist and its parts are served at the address the app reached the server at. |
| `KeyframeHlsUsers` | `PORTALITO_KEYFRAME_HLS_USERS` | Empty by default (off; being tried). User names, separated by `,` or `;` (`*` for everyone), whose **Jellyfin apps for Android TV, Android phones and Roku** (Roku untried on a device; Wholphin has `DirectHlsUsers`) get the same keyframe-cut playlist as the transcoding address, whenever Jellyfin would only copy a title's picture and sound into `.ts` HLS parts. Jellyfin lists those parts as equal 6-second pieces while each really starts on the next keyframe, so after a jump the app's clock runs ahead of the picture and subtitles from a separate file come early. No ffmpeg runs for these plays. Left alone: a title Jellyfin encodes or mixes down (the web, LG and Samsung TVs, a codec or channel count the app can't play), one played with another sound track than the first, the iOS apps, and a title whose keyframes aren't read yet (that play starts the reading). |
| `DirectLiveUsers` | `PORTALITO_DIRECT_LIVE_USERS` | Empty by default (off; being tried). User names, separated by `,` or `;` (`*` for everyone), whose **Wholphin** plays the channels of the IPTV "En vivo" libraries as the channel's own playlist through the plugin's proxy, with no ffmpeg and no encoding: the channel's own picture at its own bitrate (the app's quality setting doesn't apply). Only a channel whose picture is H.264 or HEVC and not interlaced, and whose sound and picture were measured stamped within 1 s of each other (read from its segments the last time it played through the server, within 6 h: some channels stamp them hours apart, and the app's player then freezes on the first frame while the sound plays on); any other is encoded by the server as before, and so is one the app's player fails on (the app asks again). Needs the IPTV source. |
| `LiveMaxBitrateMbps` | `PORTALITO_LIVE_MAX_BITRATE_MBPS` | 20 by default. The most the server encodes a live channel at, in Mbit/s, for any app: a Live TV channel of the portal or a channel of an "En vivo" library. A live playlist tells Jellyfin no bitrate, so it encoded these at the app's top bitrate (a 10 Mbit/s channel went out at 90). Titles, local files and the app's own quality setting are left alone. 0 leaves it to Jellyfin. |
| `LocalFillLibraries` | `PORTALITO_LOCAL_FILL_LIBRARIES` | Empty by default (off). Names of local libraries on the same server, separated by `,` or `;`, whose episodes fill Portalito's shows: an episode the portal doesn't have yet but one of these libraries does -- in the portal's latest season, right after its last episode, in an unbroken run, the show matched by its TMDB id and the local files also holding the portal's last episode -- appears inside the portal's show (Siguiendo and every Novedades library) for everyone, as `Season NN/fill-SxxEyy.<ext>`: a link to the local file, its subtitle files and an NFO with the local item's title and plot. It plays as the local file (none of the portal playback settings apply). When the portal publishes that episode its copy replaces the link, and the watch data carries over (Jellyfin keys it by the series and the episode's numbers). The task "Relleno local Portalito" runs daily, a few minutes after a local library gets an episode, and when the portal's copy of a filled episode arrives. |
| `LocalDuplicateLibraries` | `PORTALITO_LOCAL_DUPLICATE_LIBRARIES` | Empty by default (off). Names of local libraries on the same server, separated by `,` or `;`, whose titles the portal's copy is shown instead of: a movie or series that is in one of them and in the portal comes up once in search, "Next Up", "Continue watching", "More like this" and the suggestions. Two copies are one title when they share a TMDB id (a copy in one of the plugin's libraries) or, when one of them has no TMDB id (the channel's items), a name and year -- the local title's names include TMDB's Spanish, Portuguese and English ones, asked once per title and kept in `portalito/local-titles.json`. In search the copy kept is the one the person has progress on, else the portal's; a local episode is left out only when its portal twin (same show, season and number) is in the answer, and never one the person played. In "Next Up" the copy kept is the portal's when both are at the same episode, else the one watched last; in "Continue watching" only the same episode or movie counts and the one watched last stays (two different episodes both stay); in "More like this" and the suggestions, the portal's. A local copy is only ever dropped when the portal's is in the same answer. Nothing is hidden without a sure match, and the local library itself is untouched. |
| `ShareWatchState` | `PORTALITO_SHARE_WATCH_STATE` | On by default. Jellyfin keeps watch data per item, and a portal title is an item in every home-screen library that holds it (and maybe one more in a local library): watched in "Comedia", it was still offered as unwatched in "En familia". With this on, a movie or episode marked watched on one copy -- by hand, through the API or by finishing it -- is marked on the others for that person, with the same date, and "mark as unwatched" takes the mark off them (an API update that only clears `Played` does not). A copy in the middle of a rewatch, or played later, is only overwritten by marking or finishing the title. A movie's copies are the movies with its portal id or its TMDB id; an episode's, the ones with its portal id and the episode with the same season and number in every copy of its show (the show's portal id; or its TMDB id, when both copies end the earlier seasons at the same episode -- specials and two-episode files are left out there). "Next Up" then lists a show once, not once per library that holds it; asked without what the person is in the middle of (as Wholphin asks), it also leaves out an episode in progress on another copy, which "Continue watching" already shows. Live channels are never touched. Only the mark, its date and the play count are shared: a resume point stays on the copy it was made on, and is cleared on a copy that becomes watched. The channel's own items aren't touched, but a title watched or marked on one is marked on its library copies. The task "Unificar vistos Portalito" marks the copies of everything already watched once, on the first start (long: every title watched is looked up); after that it runs daily, ten minutes after titles stop being added to the libraries, and on a start when the daily run was missed, and looks only at copies that arrived since the last pass -- items it didn't know, listed in `portalito/watch-share.known` -- which get the mark their other copies have, and retries any save that couldn't be shared. A save not shared yet when the server stops is kept in `portalito/watch-share.pending.json` and shared on the next start. A copy already watched, or touched since, keeps what it has. Deleting `portalito/watch-share.done` in the data folder starts over with a first pass. |
| `HideWatchedInRows` | `PORTALITO_HIDE_WATCHED_IN_ROWS` | On by default. The Wholphin home's library rows leave out what the person has watched: a movie watched, a series finished (one under way stays, as in "Continue watching"). Wholphin's own library row can't filter, so each is served as a plain list of the library's items, newest first, unwatched only (up to 60; a row no longer pages through the whole library) -- what the web client's "Recently added" rows already do with Jellyfin's "hide watched in latest". "Top 10 de hoy" is a ranking and keeps every title. Off: the rows list everything, as before. |
| `StreamSubtitlesUsers` | `PORTALITO_STREAM_SUBTITLES_USERS` | Empty by default (off). User names, separated by `,` or `;` (`*` for everyone), whose apps get a Portalito title's subtitles **inside the stream** (WebVTT pieces timed by the video's own timestamps) instead of as a separate file. A title plays with its video copied, and a copied stream can only resume on a keyframe: after a pause-and-rewind or a jump, a separate subtitle file ends up 0.5-4 s off the picture. Inside the stream they stay in step. The video is not encoded for this (it may be for other reasons: `TvSafePlayback`, `WebSafePlayback`); either way the subtitles follow it. Whether an app shows subtitles sent this way depends on the app, so try it with one person before `*`. For Portalito's movies and episodes, in its libraries and in the channel (a channel title once its length is known: the portal's, or learned when it first plays; only with `PlaybackSource` = `PortalOnly`), not live TV, when the app plays them as HLS. For a stream cut in fragmented MP4 (what the web app asks for) the pieces are timed from 0, not the 10 s Jellyfin assumes for MPEG-TS. |
| `WarmUpOnOpen` | `PORTALITO_WARM_UP_ON_OPEN` | On by default. Opening a Portalito title's page asks the portal for it in the background and leaves the answer with the proxy, so pressing play doesn't wait on the portal (one slow evening it took over 20 s). It does the same for a mirrored series' page (the first episode the user hasn't watched) and, when an episode starts, for the next one. At most two run at once, each title once every 10 minutes. Starts that still take over 5 s are logged as "Playback start: … took …", with the portal, track probe and subtitle times. |
| `VodCache` | `PORTALITO_VOD_CACHE` | Off by default. Whole portal titles are kept on the server's disk, and a title whose file is complete is read from there instead of the CDN, so starting and seeking are local reads. Its start doesn't ask the portal either: the title's container and subtitle list are kept with the file (asked again in the background at a start once they are a day old), and the page-open warm-up leaves it alone. A title that failed to download is left alone for an hour, and one that didn't fit until room appears or the limit changes. A file still downloading is never played. The task "Guardar títulos Portalito en disco" (every 30 minutes, and 45 seconds after somebody starts or stops a title) keeps, most pressing first: what each person is part-way through (10 per person), the episode after each of those, and their next episodes (10 per person). One download at a time. A kept title nobody has a use for any more is deleted after 48 hours, or sooner when a wanted one needs its room; a wanted title is never deleted for another. An administrator can also ask for one title (`POST /Portalito/Admin/VideoCache/Save?itemId=`); `GET /Portalito/Admin/VideoCache` lists what there is and `DELETE` empties it. |
| `VodCachePath` | `PORTALITO_VOD_CACHE_PATH` | Empty by default: the plugin's data folder (`portalito/video-cache`). The folder the kept titles go in, as the server sees it; they get a folder of their own inside it, `portalito-video-cache`. Each title is `{content id}.ts` with a `.json` note beside it, and `.part` while it downloads. |
| `VodCacheMaxGb` | `PORTALITO_VOD_CACHE_MAX_GB` | 150 by default. The most disk the kept titles may use. Whatever this says, nothing is saved when the disk would be left with less than 50 GB free. |
| `VodCacheActiveDays` | `PORTALITO_VOD_CACHE_ACTIVE_DAYS` | 30 by default. Titles are kept only for people who used the server in this many days; somebody who never signed in doesn't count. A series also has to have been watched in that time for its next episode to count. |
| `TrackScan` | `PORTALITO_TRACK_SCAN` | Off by default. The task "Leer pistas de Portalito" (daily, 1:30) reads the audio and subtitle tracks of the library **movies** and of **one episode of each season** that has none read yet, so a movie's or a season's page shows its languages before anyone plays it; the other episodes are read when somebody opens them, as before. Deliberately slow: one portal request per title (its copies in other libraries reuse it), a 20-second rest between titles, at most 140 minutes a night (it ends before the 4:00 sync). It waits while anybody is watching or the video cache is downloading, gives a reading 90 seconds, stops for the night after five movies or series in a row that couldn't be read or as soon as a reading goes unanswered, leaves a season with an unreadable episode alone for a week, and that title for a month. |
| `TrackScanPerRun` | `PORTALITO_TRACK_SCAN_PER_RUN` | 300 by default. The most titles one nightly run reads (about what fits in a night). |
| `NewUserSetup` | `PORTALITO_NEW_USER_SETUP` | On by default. About 20 s after a user is created (after the dashboard saved its own choices), once: every library and channel, no live TV (Portalito's channels are in its "En vivo" libraries), and their "Para ti" built right away. Changes made to them afterwards are kept. The page also flags users who can't open the Portalito channel (every Portalito library looks empty to them), with a button that gives them the same access. |
| `HideUsersFromLogin` | `PORTALITO_HIDE_USERS_FROM_LOGIN` | On by default. Every user hidden from the sign-in screen, once per user, so nobody sees who else uses the server: people type their name and password, or use Quick Connect. A user shown again by hand stays shown. |
| `AdminOnlyLibraries` | `PORTALITO_ADMIN_ONLY_LIBRARIES` | Empty by default (nothing changes). Libraries only administrators see, by name, separated by `;` or `,` (the page lists the server's libraries). Jellyfin has no working "block this library": a user with "all libraries" sees every one. So every other user gets an explicit list of every library except these; one who already has a list only loses these from it. Applied at start-up, as soon as a user is created (before the 20 s new-user setup, so a new user never sees them) or edited (an administrator ticking "all libraries" is undone within seconds), and every hour. A library added to the server later is added to every such list; the plugin's own libraries keep following their own rules. A name the server doesn't have is logged as a warning, and while it's missing no new library is handed out (a renamed library gets a new id, so the "new" one may be the private one renamed). A library really added during that time isn't handed out later either: tick it for people by hand. Applied as soon as the setting is saved. Emptying it later doesn't give anyone "all libraries" back; new libraries keep being added to their lists. |
| `RestartAllowedUsers` | `PORTALITO_RESTART_ALLOWED_USERS` | Empty by default. People (user names, `,` or `;` separated, any case) who may be watching while the server restarts. `GET /Portalito/Admin/Quiet` (administrators) answers `{ Quiet, Watching, Others }`: everyone playing something in the last 5 minutes, and those not in this list; quiet when that second list is empty. The plugin restarts nothing itself: it is for your own restart and update scripts. |
| `MonitoringUrl` | `PORTALITO_MONITORING_URL` | Empty by default. The address of a monitoring dashboard for this server (Grafana, for example). The settings page's status strip links to it; the plugin never fetches it. |
| `DisabledLibraries` | `PORTALITO_DISABLED_LIBRARIES` | Empty by default (all on). The built-in libraries switched off, by key (table above), comma-separated -- what the checkboxes write. A library added in a later version arrives switched on. |
| `LiveLibraryFolders` | `PORTALITO_LIVE_LIBRARY_FOLDERS` | `Colombia; Deportes` by default. The channel's **TV en vivo** folders kept as libraries, one each ("En vivo · Deportes"), `;`-separated, matched by name in any case, accents optional; the page lists the channel's folders as checkboxes. Each holds the folder's channels as `.strm` links to the live stream (no video, no recording), with the channel's logo as a square card, and goes below every other library. Each channel shows once, in its best copy, the most watched first (Caracol, RCN, Canal 1, then the region's main sports, news and kids channels, then the rest in the portal's order); the other copies come last. A channel there plays like in the channel and never lands in "Continue watching". A name the channel doesn't list is skipped (its library is kept as it was). The "En vivo" libraries (these, the IPTV ones and "En vivo · Eventos") are re-read every hour (**Actualizar Portalito · En vivo**), not only by the nightly sync. |
| `RecentSeriesCatalog` | `PORTALITO_RECENT_SERIES_CATALOG` | The catalog (code or label from `Catalogs`; a picker on the page) **Series nuevas** reads: the best-rated shows with a season released in the last 30 days (widening to 60, then 90, when fewer than 15 qualify), with 25+ TMDB votes, up to 40, each with all its episodes. Empty leaves the library out. Without a TMDB key: the newest instead. |
| `RecentMoviesCatalog` | `PORTALITO_RECENT_MOVIES_CATALOG` | The same for **Películas nuevas**: up to 60 movies. |
| `RecentAnimeCatalog` | `PORTALITO_RECENT_ANIME_CATALOG` | The same for **Anime nuevo** (only the catalog's series; 10 TMDB votes suffice). Only Japanese shows are kept (TMDB's countries of origin include Japan; a show TMDB doesn't know stays); a western one someone is in the middle of stays until they finish. |
| `CategoryLibraries` | `PORTALITO_CATEGORY_LIBRARIES` | Empty by default. **Custom libraries**, added after the built-in ones, one per line (or `;`-separated): a Destacado row's label, optionally renamed (`Películas populares = Populares`), or a row of its own in Destacado's syntax (`Western \| discover-movies \| genre=37`). A row of series becomes a TV library, of movies a movie library; a mixed row (trending) can't. Removing a line removes its library. |
| (events) | -- | Not a setting: **live events in "Destacados"** are added, listed and removed through the admin API `/Portalito/Events` (`GET`, `POST` with `Title`, `Subtitle`, `Channel`, `Aliases`, `Start`, `End` -- `yyyy-MM-dd HH:mm` in Colombia's time or ISO 8601 with an offset --, `LeadMinutes` (720: from 12 hours before), `Users`, `Notify`, `Art`; `DELETE /{id}`; `POST /{id}/Notify`; `GET /{id}/Image`; `GET Channels`: the channels an event can go on). Kept in `portalito/eventos.json`; adding one syncs nothing. |
| `SportsRules` | -- | Empty by default, and not on the settings page (its save leaves it as it is): edited on the **Sports** page (main menu). Which leagues an operator's own events script publishes in "Destacados", most important first, as JSON (`Version` 1, `MaxPerDay`, `HoursAhead`, `Leagues`: each with `Code` — the public results source's `sport/league`, e.g. `soccer/esp.1`, `racing/f1` —, `Name`, `On`, `Show` `all`/`mine`/`mine-and-from` with `From` a round, `Teams` with `Id`, `Name`, `Star`, `Channels` in order, `GuideWords`, `SignalChannels`, `Notify` `never`/`stars`/`finals`/`always`, `Sessions` for a racing series, `NoDailyLimit`). The plugin publishes nothing from it; the admin API `/Portalito/Sports` serves the script and the page: `GET`/`POST Rules` (the rules, and the keys of events not to publish again), `GET Teams?league=` and `GET Matches?league=&date=` (from the results source, kept a day and ten minutes), `GET`/`POST Report` (the script's last run, shown on the page), `GET`/`POST`/`DELETE Skip` (automatic events removed on the page; kept until two days after their start). The report and skips live in `portalito/sports-report.json` and `sports-skip.json`. |
| `PersonalLibraries` | `PORTALITO_PERSONAL_LIBRARIES` | Empty by default. **Libraries for one person**, one per line: `user: Name \| source \| key=value ...; source \| key=value ...` -- the user name, the library's name with its first TMDB row, and more rows after `;` (source and parameters only). Movie and series rows share the library (up to 150 titles, half each when both have enough), which only that user sees, right after "Para ti" and "Top 10" in their home; it rotates like the category rows. Example: `ana: Viajes en el tiempo \| discover-movies \| keyword=4379,10854 nogenre=10751 minvotes=50; discover-tv \| keyword=4379,10854 nogenre=10762 minvotes=20`. Its key in `DisabledLibraries` is `personal-<user id>-<name>`. Removing a line removes its library. |
| `RecentLibraryPath` | `PORTALITO_RECENT_LIBRARY_PATH` | Where these libraries' files go, one sub-folder each. Empty = `portalito/novedades` under Jellyfin's data folder. Jellyfin must be able to write it. |

Each row library holds up to 150 titles, newest release first; the genre, series and platform ones need the TMDB key.
They're placed after the server's own libraries, in the order above (custom libraries after the platforms, live TV
last); a library switched back on returns to its place.
**Sync libraries now** on the page runs the sync by hand; otherwise it runs daily at 04:00.

### Para ti

Each user who can open the Portalito channel gets a library of their own, **Para ti · *name***.
- **Placement:** it is the first of their libraries, and every run puts it back there if they move it. Nobody else sees
  it: it's left out of everyone else's library list and home rows.
- **Contents:** up to 24 titles, mixing movies and series. They come from TMDB's recommendations for the 100 titles the
  user played, favorited or left in progress most recently, across every library and the channel, plus any history
  imported for them (another server, Netflix); a play counts half as much after 90 days. Titles they already watched are left out, and only titles the portal has are kept.
- **What counts more:** a series counts more the more of its episodes they watched (full from 6). A title they
  started and dropped (a movie stopped before 20%, a series left after at most 2 episodes -- or partway into the
  first -- with more waiting; two weeks untouched, not a favorite) counts *against* what it recommends.
- **Variety:** one title watched brings at most 3 recommendations before every other one has brought as many, so
  the row isn't all "more of the last show".
- **Freshness:** a title that sits in the row unplayed loses 10% for each day they used Jellyfin, so after about two
  weeks it gives way to something new; a month out of the row and it may come back. Trending titles that fill the
  row fade the same way. Kept in `portalito/parati/shown-<user id>.json`.
- **Little or no history:** with fewer than 3 such titles (dropped ones don't count), or too few matches, trending
  titles fill the row.
- **Wide cards:** it's a mixed library (no content type), which jellyfin-web draws as wide 16:9 cards.
- **Refresh:** the nightly sync rebuilds it. **Actualizar Portalito · Para ti** also runs when someone finishes a movie
  or an episode, at most every 30 minutes.
- **Requirement:** it needs the TMDB key.

**In Wholphin.** One home row works for everyone: a `CustomEndpoint` row with endpoint `Portalito/ForYou` shows each
person their own "Para ti". Its size and shape (`viewOptions`) reach the app as set on the server: Portalito fixes the
casing the Wholphin Companion plugin serves them in.

**History from another server.** `POST Portalito/Admin/ForYouSeeds?user=<name>` (admin only) stores watch history from
elsewhere for a user. The body is a JSON array of `{tmdbId, isSeries, title, year, lastPlayed, favorite, finished}`.
- The stored history is merged with what the user watches here.
- An empty array removes it.
- It is kept in `portalito/parati/seeds-<user id>.json` in Jellyfin's data folder.

**Checking the recommendations.** `GET Portalito/Admin/ForYouCheck` (admin only; `?user=<name>` for one person) hides
each user's 5 latest watched titles, scores the rest, and counts how many of the hidden ones land in the first 24 --
with the current scoring and the one before it (`LegacyHits`/`CurrentHits`, and which titles). It changes nothing; it
leaves out the portal match and the freshness fading, so it measures the scoring alone. Users with too little
history, or whose titles TMDB mostly didn't answer for, are listed with a note and left out of the totals. An unknown
`user` is a 404.

## Server / network

| Field | `.env` key | What it is |
|---|---|---|
| `ChannelImageUrl` | `PORTALITO_CHANNEL_IMAGE_URL` | Optional http(s) image for the channel tile. Empty = the built-in Portalito logo. Jellyfin caches channel images: after changing it, refresh the channel's metadata with *Replace existing images*. |
| `ProxyBaseUrl` | `PORTALITO_PROXY_BASE_URL` | How Jellyfin's own ffmpeg reaches this server's proxy, e.g. `http://127.0.0.1:8096`. Empty = this server on loopback (`127.0.0.1`, with its port, HTTPS and base path), which survives a container restart changing its IP. Must be `http(s)://`. |
| `EpgTimeZone` | `PORTALITO_EPG_TIME_ZONE` | IANA zone the portal's guide times are in (they carry none), e.g. `America/Bogota`. Empty = the server's zone. |
| `SkipPortalTlsVerification` | `PORTALITO_SKIP_PORTAL_TLS_VERIFICATION` | Off by default. Turn on only if the portal hosts present invalid certificates — without verification, anyone on the network path can capture the login. |
| `ProxySigningSecret` | — | Generated and saved on first use; signs the proxy URLs (including the Siguiendo library's .strm files). Not editable on the page; **Users & server → Rotate signing secret** replaces it, revoking every URL handed out, and rewrites the Siguiendo files right away. |

## Import / export

The **Import and export** box (Users & server tab) runs entirely in the browser:

- **Import into form** — paste `.env` lines (`PORTALITO_*=value`, `#` comments ignored, split on the first
  `=`) or a JSON object; every recognized key fills its field. Keys are matched loosely (case, the
  `PORTALITO_` prefix and underscores don't matter, so property names work too). Nothing is saved until you
  press **Save**.
- **Export current values** — writes the page's current values as `.env` lines, to copy to another server.

A comment after a value (whitespace, then `#`) is ignored, as in `.env.example`; quote a value that contains ` #`
(`"a # b"`). A key with an empty value clears its field — e.g. `PORTALITO_FEATURED_ROWS=` turns the default Destacado
rows off — except a yes/no setting, which goes back to its default.

## Save and test connection

**Save and test connection** saves the page, then reports:

| Check | OK means | Common failures |
|---|---|---|
| Settings | all required fields are valid | names the missing/malformed field |
| Portal | activated (or logged in) and read the catalog | `aaa100080 snToken…`: the device serial isn't registered — blank `DeviceSn` (with `SnTokenSalt` set) to provision one. A transport error: hosts/TLS/key. |
| Live TV | the main identity and every extra live device signed in; says how many different channels can play at once | warning naming an extra device that couldn't sign in (the others still play); error when none can (e.g. the Portal check failed and there are no extra devices) |
| Proxy URL | ffmpeg can reach `/Portalito/ping` | set `ProxyBaseUrl` to an address Jellyfin can reach itself on |
| Guide time zone | the zone resolved | warning for an unknown IANA id (falls back to the server zone) |

## Visibility for users

Portalito is a **channel**: it appears under **Channels**, not as a library tile. A user only sees it if
their account has channel access (**Dashboard → Users → user → Access → Enable all channels**, or tick
Portalito VOD).
