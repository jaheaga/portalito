# Changelog

## 1.4.2.8 — 2026-12-31

### Fixed

- **Roku: chosen subtitles didn't show on Portalito titles.** The Roku app shows only subtitles it fetches as a file of
  their own, and ignores the ones carried inside the stream. It now gets them as a file again, like the LG and Samsung
  TVs. Other apps are unchanged.

## 1.4.2.7 — 2026-12-31

### Fixed

- **Roku: Portalito titles never started.** The Roku app opened the title's internal address on the server, which it
  can't reach, instead of the stream the server prepared, and waited forever. Portalito titles are no longer offered to
  apps as remote sources, so the Roku plays the server's stream like the other apps.
- **LG and Samsung TVs: a line hidden when two were on screen together.** These TV apps draw subtitles themselves and
  show only one line at a time, so a sign or a second speaker over another line never appeared. Lines on screen at the
  same time are now joined into one, as already done for the other apps.

## 1.4.2.6 — 2026-12-30

### Fixed

- **LG and Samsung TVs: chosen subtitles didn't show on Portalito titles.** These TV apps play the stream with the TV's
  own player, which ignores subtitles carried inside the stream. They now get the subtitles as a file of their own again,
  drawn by the app, as before subtitles went inside the stream. Other apps are unchanged.

## 1.4.2.5 — 2026-12-28

### Fixed

- **Web app: subtitles stuck to the bottom edge.** Subtitles that come inside the stream were drawn by the browser on
  the very last line, because the web app's "vertical position" setting only moves the subtitles it draws itself. Now
  the server raises them to the third line from the bottom, where the web app puts its own by default. This applies to
  the web app and Jellyfin Media Player only; other apps get them as before.

## 1.4.2.4 — 2026-12-27

### Fixed

- **Some SRT files still had lines on top of each other.** A line whose text has blank lines in it (a menu on screen,
  one option a line) made the whole file be served as it came. Those lines are now read as part of that line, as
  Jellyfin reads them, and the file's overlapping lines are joined.

## 1.4.2.3 — 2026-12-27

### Fixed

- **Subtitles drawn on top of each other.** A sign shown while someone speaks, or two people talking at once, come as
  subtitle lines on screen at the same time with no position, and Wholphin drew both at the bottom, one over the other.
  Now the server joins lines that are on screen together into one, one under the other, in every app and whether the
  subtitles come as a file or inside the stream. A line that only runs a moment into the next one ends where that one
  starts instead. Files with positions, styles or notes are served as they are.

## 1.4.2.2 — 2026-12-25

### Fixed

- **Wholphin: no subtitles with a sound track other than the first.** On the keyframe playlist Wholphin couldn't turn on
  a title's second or third sound track (English after two Spanish ones): it gave up after a second and asked again
  with direct play off, and in Jellyfin's copy the subtitles came inside the stream, which Wholphin often never turned
  on after a resume. Now, on Wholphin, a title whose sound track asked for (or the person's default one) isn't the
  file's first, one asked again without direct play, and one whose keyframes aren't read yet are served by the server
  with their subtitles as files of their own, which Wholphin turns on itself. On that path a jump can leave them a
  little out of step, as before the subtitles-in-the-stream setting. A live channel asked again without direct play
  still gets the server's encoding.

## 1.4.2.1 — 2026-12-24

### Fixed

- **DSports had no live picture, no live check and no place in the TV app.** Its 24/7 feeds are in its own IPTV zone
  library and also in "En vivo · Eventos"; the events library came first A-Z, so the channel counted as one that is on
  air only during matches. A feed in several libraries now takes the other one. Channels that are only in "En vivo ·
  Eventos" (La Liga TV, Liga de Campeones M+) still never count as main channels. The two DAZN F1 feeds also in the
  Formula 1 zone library are checked now too: off-season, if they fail twice in a row they leave that zone library
  until they work again, but "En vivo · Eventos" never leaves out a channel for failing its checks, so events keep
  them.

## 1.4.2.0 — 2026-12-24

### Added

- **A home for the TV app** (`GET /Portalito/Tv/Home`): each person's coming events, the main channels with their live
  picture, and a notice from the administrator (**Notice for everyone**, `TvNotice`, empty by default).

## 1.4.1.0 — 2026-12-22

### Added

- **Keyframe playback in other apps (to try, per person).** For the people in **Keyframe playback in other apps for**
  (`KeyframeHlsUsers`, `*` for everyone; empty by default), the Jellyfin apps for Android TV, Android phones and Roku
  (Roku still to be tried on a device) get a title as Portalito's own playlist cut on its keyframes, the one Wholphin plays, as its
  transcoding address, whenever Jellyfin would only copy the title's picture and sound into `.ts` HLS parts. Jellyfin
  lists those parts as equal 6-second pieces while each starts on the next keyframe, so after a jump the app's clock ran
  ahead of the picture: subtitles from a file of their own came early, and a scene could repeat. No ffmpeg runs for
  these plays. Subtitles stay files of their own (the subtitles-in-the-stream setting stands aside for them), so an app
  that can't pick subtitles sent in the stream, like Roku's, keeps them. Left as before: titles Jellyfin encodes or mixes down, the
  web app, the LG, Samsung and iOS apps, a second sound track, and a title's first play while its keyframes are read.

## 1.4.0.0 — 2026-12-19

### Added

- **A "Sports" page** in the main menu, for an operator who publishes match events with their own script:
  - **Coming events**, automatic or by hand, with their picture, "notify now" and "remove". Removing an automatic one
    keeps the script from putting it back, and the list of those can be undone.
  - **Add an event**: find the match in a league on a day (teams, badges, colours and the league's logo filled in), or
    anything else by title and time; on any live channel, for everyone or some people.
  - **Last run**: what the script found, published, couldn't find a channel for or left out by the daily limit, and why.
  - **Leagues and teams**, in priority order: per league, every match or only the followed teams' (and every match from
    a round on), starred teams, the channels to look on in order, when to send a message, a racing series' sessions,
    and whether it counts for the daily limit. A generic list of leagues to add, or any results-source code.
- **`SportsRules`** (empty by default; no league, team or channel ships) and the admin API `/Portalito/Sports`
  (`Rules`, `Teams`, `Matches`, `Report`, `Skip`), plus `GET /Portalito/Events/Channels`. Teams and matches come from
  the public results source the script reads; if it fails, only that part of the page does.
- The settings page's Live tab links to the new page.

## 1.3.22.0 — 2026-12-19

### Changed

- **The settings page is reorganised, with no stored value changed.** A new **Live** tab replaces the Channel and IPTV
  tabs: how the IPTV account is used, the important channels, live playback (direct live TV in Wholphin, the bitrate
  cap), the channel image and TV guide, and a link to "Live now". The IPTV account's credentials moved to Connection,
  next to the other accounts; the Destacado rows moved to Libraries, next to the custom libraries that use the same
  lines. Playback's "By app" and "Subtitles" cards are one, "By app and person". The "Destacados" banner and the
  Destacado rows say which is which. About 20 fields that had no help text have it.
- **Channel pickers.** "Main channels" (`LiveThumbChannels`) and the event channels (`IptvEventChannels`) offer the
  server's live channels as chips to tick, one per channel whatever its feeds (`GET /Portalito/Live/Channels`), and
  keep writing `;`-separated names. The event channels offer the IPTV account's channels, as parts of names that still
  match them; a typed part stays, marked as such. Long lists show what is ticked and a box to find the rest.
- **"Live now" is in English** (it was "En vivo ahora"), like the rest of the administration pages, and so are the live
  activity and check messages it shows. The family's rows keep their Spanish names.

### Added

- **May be watching during a restart** (`RestartAllowedUsers`, empty by default) and **`GET /Portalito/Admin/Quiet`**:
  who is playing something and who of them isn't in that list; quiet when nobody else is. For the operator's own
  restart and update scripts; the plugin restarts nothing.
- **Monitoring dashboard** (`MonitoringUrl`, empty by default): the status strip links to it.

### Fixed

- **`AdminOnlyLibraries` is also read by `,`.** The page's library picker wrote names separated by `, `, which the server
  read as one library name that matched nothing, so no library was kept from anyone. The server now splits on `,` too,
  and the picker writes `;`.

## 1.3.21.0 — 2026-12-18

### Added

- **Libraries only administrators see** (`AdminOnlyLibraries`, empty by default). Jellyfin has no working "block this
  library": a user with "all libraries" sees every one. With names set, every other user gets an explicit list of every
  library but those, and a user who already has a list only loses them. Applied at start-up, at once when a user is
  created (measured: 0.5 s, so a new user never sees them), within seconds when a user is edited (an administrator
  ticking "all libraries" is undone in 2 s), and every hour. A library added to the server later is added to every such
  list; the plugin's own libraries keep their own rules. Saving the setting applies it at once. While a configured name
  matches no library (a renamed library gets a new id), no new library is handed out, and the log says so. Emptying the
  setting later gives nobody "all libraries" back. Replaces an external script that ran every 5 minutes.
- **`GET /Portalito/Metrics`**: the plugin's state in Prometheus' text format, for an administrator's API key. Live
  channels by check state (each with its folder and whether it's a main feed), the portal round, live identities in use,
  live activity by kind, IPTV stalls by where they went, playback starts with each stage's time and the slow ones, and
  the portal meter's counts as running totals (the hourly "Portal use:" line still starts over). Nothing is asked of
  the portal.

### Changed

- **A playback start waits at most 3 s for subtitle files**, not the download's 8 s. What isn't on disk by then is left
  out of this start and keeps downloading in the background, so the next start has it (a start took 8.4 s on a slow
  subtitle server).

## 1.3.20.0 — 2026-12-17

### Added

- **A stalled IPTV channel goes over to a backup feed.** When an IPTV channel's playlist stops moving (the panel's
  feed went quiet: DSPORTS · HD, twice in two minutes on production), the proxy already opened a new session on the same
  feed. It now tries the other feeds of the same broadcast first -- the IPTV account's feeds in the "En vivo" folders with
  the same channel name for the same country ("DSPORTS · SD", "… #2"), not hidden by the live checks, at most two per
  stall -- then its own, and stays on whichever answers until it stalls in turn. The join is marked in the list
  (`#EXT-X-DISCONTINUITY`, counted in `#EXT-X-DISCONTINUITY-SEQUENCE` once it's gone, added to the panel's own), since the
  new feed's segments carry their own clock; players that play the list directly (Wholphin) start the new feed's picture
  instead of stalling. Each switch is in the log and the "En vivo ahora" activity.

## 1.3.19.2 — 2026-12-17

### Changed

- **A channel's live picture is on all its copies.** The card drawn for a main feed (`LiveThumbChannels`) now goes on
  every file of the same broadcast: the same channel in other "En vivo" rows, and its backup feeds for the same
  country ("WIN Sports HD" beside "WIN Sports COL HD", "… #2") -- not another country's feed, whose programmes differ,
  nor channels on air only during matches. Each file's logo cards are kept aside and come back together.

### Fixed

- **Card images listed as photos at the head of a live row.** A channel written back into its folder (one the first
  live checks hid) got its two card images listed as photos too, newest of all, so they led the row ("Teleislas
  [portalito-…]"). The "En vivo" sync and "Hoy en vivo" now take such photos out of the index after each scan (the
  files stay: they're the channel's images).
- **A channel out of place in its row.** A row's order is its channels' "date added", which a scan doesn't always read
  again when it changes ("WIN Sports HD" kept its old place ahead of Win Sports+); the "En vivo" sync now sets it.

## 1.3.19.1 — 2026-12-17

### Changed

- **The important channels lead their "En vivo" rows.** In each live library, the main feed of every channel named in
  `LiveThumbChannels` comes first, in the setting's order (Caracol, RCN, Win Sports… before the rest of the row as it was
  arranged).

## 1.3.19.0 — 2026-12-17

### Added

- **Live pictures on the main channels' cards** (`LiveThumbChannels`, "Live pictures on channel cards"). For each channel
  named there, its main feed -- the one named plainly ("CARACOL COL FHD", not "Caracol 2" or "… #2" or another
  country's), from the portal before the IPTV account, working by the live checks -- gets an "En vivo" card showing what's
  on: a frame of the channel, its logo in a corner and a red "AHORA" with the programme on now (from the portal's or the
  IPTV account's guide, else from a public guide file another process may keep, `public-guide.json`), refreshed every
  30 minutes. No stream is opened for it: "Revisar canales en vivo" now runs every 30 minutes, checking only those main
  feeds between its full rounds (still every 12 hours), and the frame is decoded from the segment the check reads. The
  channel's logo cards are kept aside and come back when the feed stops being the main one or no frame came for two
  hours. Empty by default.

## 1.3.18.1 — 2026-12-17

### Fixed

- **The live checks no longer hide a working channel on one check.** An IPTV panel starting a channel answers first
  with a one-segment list marked as ended, then with the live one; the first round on production took that for a
  channel that was gone and hid six ESPN feeds. An ended or empty list is now asked for again (twice, 3 s apart)
  before it counts, and every failure -- a missing playlist too -- hides only the second time in a row. Channels
  1.3.18.0 hid on a single check show again.

## 1.3.18.0 — 2026-12-17

### Added

- **"Revisar canales en vivo": every live channel is checked, and the ones that keep failing are hidden.** Borrowed
  from the Pluto TV plugin's stream check. A scheduled task (every 12 hours) plays each channel of the "En vivo"
  libraries the way a viewer does -- through the plugin's own proxy, so portal identities, signing and the IPTV account
  are used as for anyone -- and reads the start of its newest segment: the MPEG-TS tables must list a video stream with
  packets. Two failed checks in a row (or a channel that's plainly gone: 404, an empty or finished list) hide it from
  its library; it's still checked, and comes back on its own once it works. A time-out, a refusal, every identity busy
  say nothing about the channel. When most of a source's checks fail at once, the trouble is on this side and that
  round changes nothing; and a library never loses more than half its channels to hiding. The portal's channels are
  checked once every 20 hours, one at a time, each on a free portal identity given back right after; a channel someone
  is watching isn't checked; channels on air only during matches ("Solo Eventos", "En vivo · Eventos") never are. An
  event's channel is also checked an hour before it starts. Results: `GET /Portalito/Live/Checks` (administrators).
- **"En vivo ahora", a dashboard page.** After the BBC and Pluto TV plugins' status pages: who is watching which live
  channel, on which device and app, how it plays (direct, remuxed or converted, codecs and bitrate), which portal
  identity the channel holds and its ffmpeg's CPU, with the machine's CPU beside it; the identities in use; the
  checks' hidden and failing channels and the channels whose sound and picture are stamped apart; and the latest
  live activity (identities taken and given back, refusals, failed playlists and segments, a panel restarting a
  channel, the CDN renumbering its segments, checks), kept in memory.
- The log now says when an IPTV panel restarts a channel and when the CDN shifts a channel's segment numbers (both
  smoothed over already), so they can be counted.

## 1.3.17.0 — 2026-12-17

### Added

- **"Hoy en vivo": today's events as a row of their own, for every app.** The featured events reached only the apps with
  the "Destacados" banner (the web and Wholphin); on Roku, the web client's TV apps or Android TV's own app a match was
  only a channel at the bottom of a live row. A new library, right after "Para ti", holds one card per event of the day
  (from the start of the day until it ends, soonest first): the event's title, its line ("Hoy 7:30 p. m. · Liga ·
  Canal", "En vivo ahora" once it started) and a card cut from the event's picture -- the badges, logos and "PRÓXIMO" /
  "EN VIVO" mark centered, square and wide. Playing it plays the channel. The cards follow the events within a
  minute (added, moved, started, ended). An event for some people only stays out (a library is shared whole). The web
  and Wholphin, which show the events already, leave the row out. It's in the plan whenever there are live libraries,
  and switched off like any other with `live__today` in `DisabledLibraries`.

## 1.3.16.4 — 2026-12-16

### Fixed

- **An event on a portal Live TV channel goes on its "En vivo" copy.** A Live TV channel is only seen by people with
  Live TV access, so an event saved on one (by name, the Live TV channel is found first) stayed hidden from everyone
  else. Saving an event on a portal Live TV channel that also has a copy in an "En vivo" library now puts it on the copy
  (the same channel, matched by the portal's channel code), and events already saved on one are moved there, picture
  included.

## 1.3.16.3 — 2026-12-16

### Fixed

- **Featured events show for everyone who can see their channel.** Destacados' events and their start notice went only
  to people with Live TV access, a rule from when events were on Live TV channels; an event on a channel of an "En
  vivo" library (most of them) was hidden from everyone else. Live TV access is now asked only for a Live TV channel;
  otherwise the person must be able to see the channel, its library included.

## 1.3.16.2 — 2026-12-16

### Fixed

- **Subtitles fetched when an episode's page opens show on that page.** Since 1.3.16.1 opening a "Siguiendo" episode's
  page fetches subtitles it's missing, but Jellyfin only lists the files beside a .strm when it reads the episode, so
  they showed up only after pressing play. Now the episode is read again once its subtitle files are there and not
  yet listed (at most once per episode every 12 hours; a failed read is tried again after 10 minutes).

## 1.3.16.1 — 2026-12-15

### Fixed

- **An episode's subtitles are no longer lost to one slow start.** When fetching a "Siguiendo" or "Novedades" episode's
  subtitles took longer than the 6 s playback start waits, the fetch was cut off and not tried again for 10 minutes, so
  every retry in that time started without subtitles. Now it finishes in the background and the next start has them;
  opening the episode's page also looks for subtitles it's missing; and subtitles the portal lists but that couldn't be
  downloaded are tried again after 10 minutes instead of the episode counting as having none for 12 hours.

## 1.3.16.0 — 2026-12-15

### Fixed

- **Playing a portal series from its poster starts its first episode.** A series nobody had opened yet has no
  episodes saved on the server, and the episodes Jellyfin saves for it are only linked to the series seconds later, so
  the play button found nothing to play and the app reported "no source" -- opening the season and picking episode 1
  worked. Now the first time an app asks for a series' episodes or next episode, Portalito saves its seasons and
  episodes and links them to the series before the answer (seconds at most, once per series).

## 1.3.15.0 — 2026-12-14

### Added

- **The "En vivo" libraries are re-read every hour** (new task **Actualizar Portalito · En vivo**). A channel the IPTV
  account or the portal adds during the day -- one opened for a single match, say -- shows up within the hour, and one
  they drop goes, instead of waiting for the nightly sync. A run takes seconds and leaves everyone's library order as
  it is.

### Fixed

- **Direct live play no longer freezes on channels whose sound and picture are stamped apart.** Some IPTV channels
  stamp their sound hours away from their picture (measured: 10,213 s, in every segment). The server's encoding stamps
  them again, but the app's own player keeps the picture on the sound's clock: it showed one frame and froze while the
  sound went on, without reporting an error. Portalito now reads the two stamps from each segment it passes along, and
  `DirectLiveUsers` get a channel's own playlist only when they are within a second of each other; any other channel,
  and one nobody watched in the last 6 hours, is encoded by the server as before.
- **IPTV channel names written in code read better.** A name's own number stays a number (F1, VH1, TV3, CANAL13, TV10,
  SKY1); '@' and '®' inside a disguised word are an A and an R (D@ZN, $P0®TS), and a '®' between two plain words only
  separates them (TNT®SPORTS → TNT SPORTS); initialisms lose their dots (T.NT → TNT); a glued number keeps the
  disguised word's last letter when that completes a word channels are numbered after (L1G41 → LIGA1, T3L35 → TELE5; F0X31 → FOX31, PPV01 keep their number); a two-letter word ending in 0 ends in O (Y0 SOY BETTY).
  Renamed channels get new files in the "En vivo" libraries on the next sync (they play the same; a favorite marked on
  the old name has to be marked again).

## 1.3.14.0 — 2026-12-13

### Changed

- **Live channels are encoded near their own bitrate** (`LiveMaxBitrateMbps`, "Live TV encoded at most at" on the
  settings page; 20 by default, 0 leaves it to Jellyfin). A live channel tells Jellyfin no bitrate, so the server
  encoded it at the app's top bitrate: a 3 Mbit/s channel went out at 45-55 Mbit/s and a 10 Mbit/s one at 90 (measured),
  more load on the server and on the box that decodes it, for no better picture. An IPTV channel is now measured as it
  plays (its segments' sizes over their lengths, the recent peak) and encoded at one and a half times that, between 4
  Mbit/s and the setting; a portal channel, or one not measured yet, at the setting. Titles, local files and the app's
  own quality setting are left alone.

## 1.3.13.0 — 2026-12-13

### Added

- **Live TV played directly in Wholphin** (`DirectLiveUsers`, "Direct live TV in Wholphin for" on the settings page;
  empty by default, being tried): for the people listed, Wholphin plays a channel of an IPTV "En vivo" library as the
  channel's own playlist, through the plugin's proxy, with no ffmpeg and no encoding on the server. A live playlist
  tells Jellyfin no bitrate, so it encoded these channels again at the app's top bitrate: a 3 Mbit/s channel went out at
  45-55 Mbit/s and a 10 Mbit/s one at 90 (measured). Played directly, the picture is the channel's own at its own
  bitrate. Only channels whose picture is H.264 or HEVC and not interlaced; any other is encoded by the server as
  before, and so is one the app's player fails on (the app asks again). The app's quality setting doesn't apply to a
  channel played this way.

## 1.3.12.1 — 2026-12-13

### Fixed

- **An IPTV channel sent no faster than it plays no longer loses a few seconds every so often.** Some panels send each
  connection at about the speed of the video (measured: a 1080p channel of 1.33 MB/s at 1.1 MB/s a connection, whatever
  the segment). Fetched one after another, when the player asked, every 3-second segment took 3.2-3.9 s: the player fell
  behind the channel's 12-second playlist and skipped a segment every 20 seconds or so (the picture froze while the
  sound went on). The newest segments are now fetched as soon as the playlist lists them, several at once, so each is
  whole when it is asked for; a segment is still fetched from the panel once, for every viewer of the channel.

## 1.3.12.0 — 2026-12-13

### Added

- **An "En vivo · Eventos" library of the IPTV account's event channels** (`IptvEventChannels`, "IPTV event channels" on
  the settings page): parts of channel names, separated by `;` (`LA LIGA TV; DAZN; PARAMOUNT+`), gathered from every
  live category of the account into one library -- for channels that only carry events and sit in a category too big to
  keep whole. Adult categories are never searched; at most 150 channels. Empty by default.
- **Events on IPTV channels.** An event's channel may be a channel of an IPTV "En vivo" library, given by its item id
  (`ChannelId`) or by name: its card in "Destacados" is marked "EN VIVO" and plays it like a Live TV channel.

### Fixed

- **An IPTV channel nobody was watching no longer fails its first start as often.** When the panel doesn't give its
  playlist on the first try (it is waking the channel up), it is asked once more three seconds later, instead of the
  player getting an error at once. The log now says what the panel answered when a channel can't be opened.

## 1.3.11.1 — 2026-12-13

### Changed

- **Events show from 12 hours before** (owner, 2026-12-13), not 30 minutes: an evening match leads "Destacados" from
  the morning. Until its start it says when ("HOY · 6:30 p. m.", a blue "PRÓXIMO" on its picture, "Ver canal"); at the
  start it turns to "EN VIVO" on its own, picture included.

## 1.3.11.0 — 2026-12-13

### Added

- **Live events in "Destacados".** An administrator adds an event -- a title, a live channel, a start and an end -- through
  `POST /Portalito/Events` (a small script does it), and from half an hour before its start until its end it leads
  "Destacados" for everyone (or only the users named): the first slide of the web banner and the first card of
  Wholphin's "Destacados", under the event's title, marked "EN VIVO", playing the channel straight away. Nothing is
  synced or restarted: the web banner asks again whenever someone comes back to the home (after a minute), Wholphin
  whenever its home shows. The event's picture is the match's: a broadcaster's photo (given, or the `og:image` of an
  article on the match) or a card with the two badges on the clubs' colors, with "EN VIVO", the time and the league and
  channel logos; it is the channel's backdrop while the event lasts. Optionally, at the start, a short notice goes to
  everyone in the app who isn't watching anything. Events are kept in `portalito/eventos.json`, apart from the settings.

### Changed

- **Up to 13 live channels at once** (`LiveExtraDevices` up to 12, was 8). Measured on a test server: 12 different
  channels at once, each on its own portal identity, and three viewers of one channel sharing one.

## 1.3.10.0 — 2026-12-13

### Added

- **Libraries for one person** (`PersonalLibraries`). A line such as `ana: Viajes en el tiempo | discover-movies |
  keyword=4379; discover-tv | keyword=4379` builds a library only that user sees, with the movies and series (anime
  included) of several TMDB rows side by side, right after "Para ti" and "Top 10" in their home. It rotates daily like
  the category rows and can be switched off on the Libraries tab.

### Changed

- **Each person's rows follow what they watch, all of them.** The personal order used to move only the genre and
  series rows among themselves; the platforms always came first. Now every row below the fixed ones ("Para ti",
  "Top 10", personal rows, "Navidad" in season) -- new titles, platforms, genres, series and custom rows -- is ordered
  by a score per person: the row's genres against their taste, and how many of the row's titles they watched lately.
  The order moves slowly: each day's score keeps most of the day before's, and a row passes another only by a clear
  margin. Someone who hasn't watched anything yet keeps the usual order.

## 1.3.9.6 — 2026-12-12

### Changed

- **The "Comedia" row leaves out horror and animation.** Horror comedies ("Boda sangrienta", a slasher at a summer
  camp) read as horror in a comedy row, and animated films (PAW Patrol, Minions, Hoppers…) filled much of it while they
  have their own "Animación" row. The row's TMDB list now excludes both genres; live-action family comedies stay. The
  library follows at the next nightly sync.

## 1.3.9.5 — 2026-12-12

### Fixed

- **"Porque viste…" rows no longer vanish after a restart.** A person's rows lived only in memory: after a restart,
  Wholphin (which keeps its home for hours) got empty rows until it asked for a whole new home, all day long on the
  day measured, and the web's first home had none. Each person's rows are now kept on disk and read back, and a
  Wholphin row that finds them old or missing has them worked out again in the background. A Wholphin row now asks
  for its row by title too, so a rebuilt set never shows one row's titles under another's name.
- **Working the rows out takes about half the time.** Whether each recommended show was already watched was asked one
  show at a time, about half a second each; one query now finds the shows the person started, and only those are
  checked (11.5 s → 5.9 s measured on a test server).

## 1.3.9.4 — 2026-12-12

### Fixed

- **The web home no longer waits for its "Porque viste…" rows.** Whenever a person's rows were older than half an hour,
  the web client's home waited while they were worked out again: 24 s on a large server. It now shows the rows it has
  and works them out again in the background, as Wholphin's home already did; a person's very first rows are waited for
  three seconds at most. Working them out is also cheaper: the shows' TMDB ids are no longer read from thousands of nfo
  files every half hour, only from the ones that changed.

## 1.3.9.3 — 2026-12-12

### Changed

- **Starting a library copy reads about 4 MB of it for its tracks, not 67.** Jellyfin reads a `.strm` again at every
  start with the server's default analysis window (200 s of video), from the CDN when the title isn't kept on disk,
  and then reads the same part again to play it. Jellyfin's readings of this plugin's own stream addresses now get
  the 10-second window the channel has used all along: same tracks, runtime and bitrate (measured). Local files,
  the IPTV source and live channels keep the server's window -- lowering it server-wide loses the picture size of
  image subtitles in local Blu-ray rips (11 of 62 files measured).

## 1.3.9.2 — 2026-12-12

### Changed

- **A library copy takes its tracks from another copy of the same title.** What Jellyfin reads of a copy -- its
  streams, runtime, picture size and subtitle files -- is kept by the title's portal id. Another copy of the title
  in a different library, or the same one after its folder is written anew, is filled in from that when its page is
  opened, by the nightly track scan and when next episodes are prepared: no portal permission and nothing read from
  the CDN (a reading is about 67 MB with Jellyfin's default analysis window). Kept for 180 days, and kept again when
  a later reading finds other tracks.
  A start still reads the copy itself: Jellyfin probes a `.strm` on every start, whatever it has saved.

## 1.3.9.1 — 2026-12-12

### Added

- **What is asked of the portal and its CDN is counted.** Once an hour (and when the server stops) the log gets one
  line, `Portal use: {...}`: portal API calls by path, play permissions by the feature that asked (a start, the
  warm-up, the video cache, the track scan...), kilobytes really read from the CDN and requests answered from disk by
  reader (an app, ffmpeg, the keyframe index, the cache), and library images taken from disk or downloaded. Nothing
  recorded this before, so what to trim was decided by reading code.

## 1.3.9.0 — 2026-12-12

### Changed

- **A library image is downloaded once.** Each library folder holds its own copy of a title's poster, backdrop and
  episode stills, so a show in three libraries was downloaded three times, and again whenever its folder was written
  anew (2 GB of images in a day on a large server, most of them already on disk elsewhere). An image is now kept by
  its address the first time and read from disk for every other folder. A kept image is used for 30 days and then
  downloaded again, and the oldest go first past 10 GB; the folders' own copies are not touched.

## 1.3.8.1 — 2026-12-12

### Fixed

- **"Next Up" is quick on a cold first load too.** 1.3.8.0 still read a show's copies for every episode in progress
  numbered like one the row lists -- and many shows have a season 1 episode 5 (4.7 s measured). The show now has to be
  the same title as well, and an episode started from the channel's folders is matched by its portal id first.

## 1.3.8.0 — 2026-12-12

### Fixed

- **"Next Up" no longer takes many seconds on its first load.** Since 1.3.5.1 the row looked up the copies of every
  episode in progress, which reads each show's whole layout: 6-18 s on a large server. It now looks only at the
  episodes in progress numbered like one the row lists -- usually none.
- **"Para ti" no longer swaps the same titles in and out.** The library is rebuilt whenever its owner finishes
  something, and a title near the cut entered and left from one run to the next, its whole show deleted and written
  again each time. A title that makes it into the library now stays at least a day, unless it is watched.

### Changed

- **The nightly track scan is small and slow on purpose** (`TrackScan`). It reads only the movies and **one episode
  of each season** with none read yet (the other episodes are read when opened, as before), rests 20 seconds between
  titles, gives a reading 90 seconds, waits while the video cache is downloading as well as while anybody watches,
  and ends before the 4:00 sync. `TrackScanPerRun` now defaults to 300. As first released it asked the portal for a
  title every six seconds for hours.
- **With the video cache on, the next episode is fetched once.** For people whose app plays titles as their own
  playlist, the next episode was read whole to index it and then downloaded again for the cache; it is now saved
  first and indexed from disk. The cache's run after a playback start or stop is only queued for portal titles (not
  live channels or local files).
- **The "Siguiendo" sync runs every two hours by default** (it was every 30 minutes); it still runs when an episode
  stops. A server that already has the task keeps the trigger it has.
- A title's reading ahead of playback (next episodes, the scan) is given up after 90 seconds instead of holding its
  task for as long as the CDN stays silent.

## 1.3.7.0 — 2026-12-12

### Added

- **A title's languages and subtitles can be known before anyone plays it** (`TrackScan`, off by default). A nightly
  task ("Leer pistas de Portalito", 1:30) reads the audio and subtitle tracks of the library titles that have none
  yet -- until now they were only read when a title's page was opened. Movies and each season's first episode go
  first, then the rest; `TrackScanPerRun` (3000) limits a night. Each title is one request to the portal, so a large
  catalog takes weeks; the task waits while anybody is watching and stops for the night if the portal keeps failing.

### Changed

- **The tracks read from a portal title of the channel are kept across restarts** (30 days), where they were kept in memory for a
  week: after a restart, a title already played shows its audio and subtitle tracks at once and starts without
  being probed again.

## 1.3.6.1 — 2026-12-12

### Fixed

- **Filling the video cache no longer keeps the server busy between downloads** (`VodCache`). What people are watching
  was read again before every title saved -- about 2 s of database work per active person on a large server, half a
  minute between downloads. It is now read once every five minutes during a run, and a run started by somebody
  pressing play waits 45 seconds, so that work stays out of the start itself.

## 1.3.6.0 — 2026-12-12

### Added

- **Whole titles can be kept on the server's disk and played from there** (`VodCache`, off by default). A title whose
  file is complete is read from the server's disk instead of the CDN, and its start doesn't ask the portal either:
  what the portal said about the title (container, subtitles) is kept with the file. Measured on a test server, a
  start that took 3.7-6.7 s took 0.1-0.5 s.
- **What is kept is chosen for you.** A task ("Guardar títulos Portalito en disco": every 30 minutes, and when
  somebody starts or stops a title) keeps, for each person active in the last `VodCacheActiveDays` (30): the episode
  after the one playing, what they are part-way through, the episode after each of those, and their next episodes.
  One download at a time; one that breaks carries on from where it stopped, and a file still downloading is never
  played. A kept title nobody needs any more is deleted after two days.
- **Limits.** `VodCacheMaxGb` (150) limits the disk used, nothing is saved when the disk would be left with less than
  50 GB free, and `VodCachePath` chooses the folder (the files get a folder of their own inside it). The settings
  page shows what is kept and can delete it.

## 1.3.5.2 — 2026-12-11

### Fixed

- **A title you watched no longer waits a day to be marked on a copy that just arrived** (`ShareWatchState`). A title
  added to another library, or to your "Para ti" when it is rebuilt, was a new copy with no mark until the daily pass:
  watched shows were offered again as unwatched. The pass over what arrived now runs ten minutes after titles stop
  being added.
- **The daily pass is made up on a start when it was missed.** A server that was restarting at its hour skipped it
  until the next day.
- **A movie or episode watched from the channel's own folders is marked on its library copies.** The channel's item
  carries no provider id, so its copies weren't found; they are now told by the portal id in its channel id. What was
  already watched that way is carried over on the next pass. "Next Up" likewise leaves out an episode that is in
  progress on the channel's item.

## 1.3.5.1 — 2026-12-11

### Changed

- **Wholphin's home has "Continue watching" and "Next Up" as two rows** (`WholphinHome`), not one mixed row: what you
  are in the middle of first, then the next episode of each show you follow.

### Fixed

- **An episode in progress no longer also comes up as not started in "Next Up".** A portal show in two home-screen
  libraries is two copies, and a resume point stays on the copy it was made on (`ShareWatchState`): the other copy
  offered the same episode from the start, so it was listed twice. "Next Up" asked without what is in progress (as
  Wholphin asks) now leaves out an episode in progress on any copy.

## 1.3.5.0 — 2026-12-10

### Changed

- **The settings page, reorganised.** "Home & libraries" had grown to 27 settings in one list. The page now has seven
  tabs -- Connection, Home screen, Libraries, Playback, Channel, IPTV, Users & server -- each made of cards about one
  subject ("Order of the rows", "This server's own libraries", "By app"...). No setting was added, removed or renamed
  in the configuration: `.env` files and saved configurations work as before.
- **Find a setting.** A search box above the tabs shows every setting whose name, explanation or id has the words,
  from every tab.
- **People and libraries are picked, not typed.** "Live TV first for", "Direct playback in Wholphin for", "Subtitles
  inside the stream for" and the two settings that name this server's own libraries show the server's users or
  libraries as buttons to tick, with "Everyone" where the setting has it. A name saved that the server doesn't have is
  kept and marked; "Type names instead" brings the text box back.
- **Shorter explanations.** Each setting shows one sentence; "More" opens the rest.
- **Settings say what they wait on.** One that needs another switch ("Arrange everyone's home rows", "Wholphin home
  built per person") is dimmed and says which while that is off; one that needs the TMDB key links to it while the key
  is missing. The TMDB and fanart.tv keys moved to the Connection tab, and the status strip says when there is no TMDB
  key.
- **Setup steps for a new server**: connect to the portal, add a TMDB key, choose libraries -- shown until done.
- **The Save bar counts the unsaved changes and can discard them.** The long lists of live folders and IPTV categories
  open showing only the ticked ones.

## 1.3.4.0 — 2026-12-10

### Changed

- **The Wholphin home no longer offers what you have watched** (`HideWatchedInRows`; on by default). Its library rows
  ("Comedia", "En familia", "Netflix"...) listed every title, watched or not -- the owner had 12 watched titles among
  the first 24 of "Ciencia ficción". They now leave out the movies you watched and the series you finished (one under
  way stays), as the web home already did. "Top 10 de hoy" is a ranking and keeps every title.

## 1.3.3.0 — 2026-12-10

### Changed

- **"Unificar vistos Portalito" goes over everything only once.** The first pass marks the copies of every title each
  person has watched (on the family server: over an hour). After it the task runs daily and looks only at the
  change: the copies that arrived since the last pass -- a title added to another library, a local file -- get the
  mark their other copies have (an arrival is an item the last pass didn't know, kept in
  `portalito/watch-share.known`; not one with a recent date, since a library copy is dated by its premiere), and a
  save that couldn't be shared is tried again. Seconds. Deleting `portalito/watch-share.done` starts over.

### Fixed

- **A watched mark saved just before a restart is no longer lost.** What was left to share is kept on disk when the
  server stops and shared on the next start.

## 1.3.2.0 — 2026-12-10

### Added

- **Watched once, watched everywhere** (`ShareWatchState`; on by default). Jellyfin keeps watch data per item, and a
  portal title is an item in every home-screen library that holds it: a movie watched in "Comedia" was still offered,
  unwatched, in "En familia". A movie or episode marked watched or unwatched, or finished, on one copy is now marked
  on its other copies for that person, with the same date: the same title in another of the plugin's libraries, and
  the copy a local library has (a movie by its TMDB id; an episode by its season and number, when both copies number
  the earlier seasons alike). The resume point is not shared. The task "Unificar vistos Portalito" marks the copies
  of everything already watched: once on the first start, then weekly.
- **"Next Up" shows a show once** when several of the plugin's libraries hold it (with the setting above, each copy
  would otherwise be at the same next episode).

## 1.3.1.1 — 2026-12-10

### Fixed

- **A show in a local library and in the portal no longer shows twice in "Next Up" on a home row.** The home row asks
  for the first 24, and a list cut by its limit was left as it came -- so someone with more next episodes than that
  kept both copies. A page is now cut from the list after the copies are taken out, so it stays full and later pages
  don't repeat. And when both copies are at the same episode, the one shown is the portal's (it was whichever
  Jellyfin listed first); at different episodes it is still the one watched last.

## 1.3.1.0 — 2026-12-10

### Added

- **A title that is in a local library and in the portal shows once** (`LocalDuplicateLibraries`, "Show the portal's
  copy instead of the libraries"; empty by default). In search the copy shown is the one you have progress on, else the
  portal's; a local episode is left out only when the portal's same episode is in the results. In "Next Up" the copy
  kept is the one watched last, and so in "Continue watching" for the same episode or movie; in "More like this" and
  the suggestions, the portal's. Two copies are told as one title by their TMDB id or, for the channel's items, by name
  and year -- a local title's names include TMDB's Spanish, Portuguese and English ones, asked once per title. A local
  title the portal doesn't have shows as before, and nothing is hidden without a sure match.

## 1.3.0.0 — 2026-12-09

### Added

- **Local fill** (`LocalFillLibraries`, "Local fill from the libraries"; empty by default). An episode the portal doesn't
  have yet but a local library on the same server does appears inside the portal's show, for everyone: only in the
  portal's latest season, right after its last episode and in an unbroken run, the show matched by its TMDB id. It is
  a link to the local file (with its subtitle files) and plays as that file. When the portal publishes the episode,
  its copy takes over and what was watched carries over. Runs daily, a few minutes after a local library gets an
  episode, and when the portal's copy of a filled episode arrives (task "Relleno local Portalito").

## 1.2.14.8 — 2026-12-09

### Fixed

- **Wholphin no longer loops when a direct play fails.** When Wholphin can't play the direct playlist (it couldn't pick
  the audio or subtitle track it wanted, or the player stopped on an error) it asks again for the server's copy; it was
  given the direct playlist again and restarted the title over and over (50 times in 2 minutes). Such a request now
  plays as before direct playback.

## 1.2.14.7 — 2026-12-09

### Changed

- **Direct playback in Wholphin reads a title only when it is played**, not when its page opens: reading its keyframes
  downloads the whole file from the portal once, and most pages opened aren't played. The first play of a title goes
  as before while it is read; the next episode of a series is read while the current one plays, so a series runs on
  directly (channel series too, and even with "Warm up on open" off). To turn it on for everyone using Wholphin, set
  `DirectHlsUsers` to `*` (still empty by default); other apps are unchanged.

## 1.2.14.6 — 2026-12-09

### Added

- **Direct playback in Wholphin, to try** (`DirectHlsUsers`, "Direct playback in Wholphin for"; empty by default).
  For the people listed, Wholphin plays a title as Portalito's own HLS playlist cut on the file's keyframes: no ffmpeg
  and no encoding on the server, the original picture, and a jump back can't repeat a scene or put the sound out of
  step, because every part is the same bytes whenever it is asked for. A title's keyframes are read once (opening its
  page starts it: about 7 s for an episode, 30 s for a movie); until then it plays as before.

## 1.2.14.5 — 2026-12-09

### Changed

- **The web app gets the video encoded to H.264** (`WebSafePlayback`, "Smooth playback on the web", on by default).
  Copied as it comes, the portal's HEVC can only be cut on its own keyframes, and after a jump back the new parts didn't
  fit the ones the player held: a scene played twice, a gap, the sound out of step (reported on the web, reproduced);
  some browsers also decode HEVC poorly (artifacts in Firefox). Encoded, every part starts on a keyframe of its own,
  the way the LG and Samsung TV apps already get it. Uses the server's hardware encoder: four at once ran at about 3x
  real time each. Also for Jellyfin Media Player (desktop); not without a hardware encoder (the web app then keeps
  copying). Wholphin and the Android TV apps are left as they were.

## 1.2.14.4 — 2026-12-09

### Changed

- **Subtitles inside the stream also for titles found through search or the channel.** A title in no home-screen
  library plays as the channel's own item, which kept its subtitles as a separate file, so they could still end up off
  after a pause or a jump. They now go inside the stream too, when the title's length is known: the portal's, or the
  one learned the first time it plays (that first play may still use the separate file). Subtitles chosen during
  playback are timed right as well (the web app restarts the stream with them). Only with **Playback source** on the
  portal.

## 1.2.14.3 — 2026-12-09

### Fixed

- **Subtitles inside the stream were 10 seconds late in the web app.** Jellyfin times every WebVTT piece as if the
  stream were cut in MPEG-TS, whose parts start 10 seconds in; the web app (and others that play HEVC) gets the stream
  cut in fragmented MP4, which starts at 0, so every line came 10 s after its moment (measured in Chrome). For
  Portalito's titles cut that way (with a subtitle chosen when the stream starts), the pieces are now timed from 0,
  for the people in `StreamSubtitlesUsers`.

## 1.2.14.2 — 2026-12-09

### Fixed

- **"Porque viste X" rows have arrows on the web.** The row could only be moved with a trackpad, a touch screen or the
  keyboard; it now has the same previous/next arrows as the web client's own rows (hidden on touch screens and when
  everything fits).
- **The same movie no longer shows twice in "Top 10 de hoy" (or "Para ti").** The portal often has two copies of a
  movie, and the match could land on the other copy from one day to the next; the copy someone was watching was kept
  for them next to the new one. A movie someone is watching now stays as that copy.
- **Search shows each title once.** A portal title is an item of the channel and a copy in every home-screen library
  that holds it, and search listed them all ("El aro" twice, "Vikingos" three times). Copies of a title are now shown
  once: the one you have progress on, else the library copy (it has the art and feeds "Continue watching").

## 1.2.14.1 — 2026-12-09

### Added

- **Subtitles that stay in step after a pause or a jump (to try, per person).** A title plays with its video copied,
  and a copied stream can only resume on a keyframe; after rewinding a few seconds, subtitles sent as a separate file
  ended up 0.5-4 seconds off the picture. For the people named in **Subtitles inside the stream for**
  (`StreamSubtitlesUsers`, `*` for everyone; empty by default) the subtitles now travel inside the stream, timed by
  the video itself. The video is still copied, not encoded. Whether an app shows subtitles sent this way depends on
  the app, so it starts off and is tried with one person first.

## 1.2.14.0 — 2026-12-09

### Added

- **Home rows of live channels from the IPTV account.** Under **Home & libraries**, a new "TV en vivo · IPTV" card
  lists the account's live categories with their channel counts; each one ticked becomes an "En vivo · Name" row
  after the portal's own live rows, and a ticked category can be given a shorter name for its row
  (`IptvLiveLibraryFolders`). For channels the portal doesn't carry. Channel names are cleaned of country, quality and
  operator tags, each channel shows once first (its best copy), and logos come from the community set or the account.

### Changed

- **Everyone watching the same IPTV live channel now shares one of the account's connections.** Before, each viewer
  held up to two, so three viewers could use up an account of eight. Applies to the "TV IPTV" tab too.
- **An IPTV live channel no longer ends when the IPTV server restarts it or runs late.** The server restarts a
  channel now and then; the player then waited on a list that had stopped moving and closed the stream after about 20
  seconds, with no error. The plugin now holds a list that has nothing new instead of handing it out, asks for the
  channel again when it stays stuck, and keeps the segment numbers going across the restart.
- An IPTV channel nobody was watching may take up to 30 s to start (the server starts it on request; it used to be
  given up at 10 s).
- Live rows are filled first when libraries sync, so a folder just ticked shows up in seconds.

## 1.2.13.0 — 2026-12-09

### Added

- **Several different live channels at once.** The portal plays one live channel per device or account: when a second
  person opened another channel, the first one froze and the two took the license from each other every few seconds.
  The plugin now registers extra free devices (`LiveExtraDevices`, default 2) and gives each channel being watched its
  own, so 3 different channels play at once; the same channel watched twice still shares one. When all are busy, a new
  channel is refused instead of cutting off someone who is watching (a channel nobody has asked for in 25 s, such as one
  just flipped past, gives its device up at once). A device that is signed out, or whose license is in use elsewhere,
  hands its channel to a free one within the same request. **Save and test connection** signs each device in and says
  how many channels can play at once.

### Changed

- Live TV no longer needs an account: a free device opens the same channels (measured). The connection test no longer
  warns without one, and the docs say so.

## 1.2.12.3 — 2026-12-08

### Fixed

- **A portal live channel froze and restarted on Android TV boxes.** Wholphin reported "Unexpected audio track
  timestamp discontinuity" and Jellyfin's ffmpeg thousands of "Non-monotonic DTS". The portal's CDN now and then lists
  the same segments one sequence number off; ffmpeg follows a live playlist by number, so it read a segment it had
  already played (its copied audio went seconds back in time) or skipped one. The proxy now keeps each portal channel's
  numbers steady: it follows the CDN's numbering, and corrects a shift of up to two only when files already served
  confirm it. Reproduced with real segments and ffmpeg's own command: a one-number shift gave 935 "Non-monotonic DTS"
  and 4 re-reads; through the proxy, none.
- **A portal live segment the CDN broke off part-way is no longer passed on short.** Each segment is read whole before
  it is relayed and fetched again when the CDN breaks off or stalls (10 s without a byte), within 20 s once it has
  started; the log says when and why. IPTV channels are unchanged.

## 1.2.12.2 — 2026-12-08

### Fixed

Code review of 1.2.12.x:

- **A movie could match the copy filed under another language's name.** With the wider year window, a Portuguese-named
  copy one year closer beat the Latin American one; the name preference now decides first, the year after.
- **A series could match a same-named remake or live-action version.** The portal's bracketed year ("One Piece
  (2023)") is stripped for comparing names, so it now has to agree with TMDB's year.
- **AniList refusing for a while could stall "Para ti" for an hour.** After a call fails even on its retry, AniList is
  left alone for 10 minutes and every anime seed uses TMDB's recommendations at once.
- **An anime seed could skip AniList for a week** when Jellyfin dated a mirrored series by a later season: AniList is
  now searched with TMDB's first year.
- AniList music videos are no longer recommended; a recommendation without an English title no longer passes its
  romaji as the English one; a `nolang=` row that filters to nothing is cached like any other answer; the "Para ti"
  check counts failed lookups per scoring.

## 1.2.12.1 — 2026-12-08

### Fixed

- **"Series animadas" held half the titles it could.** Popular animated series on TMDB are mostly anime, and `nolang=`
  drops those after fetching, so the 8 pages a series library read left only ~80 western candidates (73 titles). A
  library whose row leaves languages out now reads 20 pages (~200 candidates).

## 1.2.12.0 — 2026-12-08

### Added

- **Anime rows of their own.** New built-in libraries "Películas de anime" and "Anime" (Japanese-language titles) and
  "Series animadas" (western animated series, children's shows included). "Animación" is now western only.
- **"Para ti" recommends anime like an anime fan would.** For anime someone watched, recommendations come from
  AniList's fan-voted lists (public API, no key) instead of TMDB's; each is looked up on TMDB so it is matched,
  excluded when seen and faded like any other. TMDB's are used when AniList has too few or can't be reached.
- **`nolang=` row parameter** leaves out original languages (`nolang=ja,ko,zh`); TMDB's discover can't exclude one, so
  it is filtered after fetching.

### Changed

- **"Anime nuevo" holds Japanese shows only.** The portal's anime catalog also files western cartoons (South Park,
  Miraculous, Phineas y Ferb…); a show is kept when TMDB lists Japan among its countries of origin, or TMDB doesn't
  know it. One someone is in the middle of stays until they finish.
- **The default Destacado rows "Anime del momento" and "Películas de anime" ask for Japanese titles** (`lang=ja`)
  instead of anything from Japan or Korea; a configuration still on the previous default is upgraded.

### Fixed

- **Well-known titles the portal has were missing from TMDB-built rows.** Portal names carrying a version label or a
  year ("Attack on Titan - Español Latino (2013)", "Solo Leveling (2024)") now match, and a film the portal dates by
  its Latin American release (Spirited Away as 2003) matches up to 3 years off, the closest year winning. On the top
  100 Japanese animated films: 57 → 64 found (Spirited Away, Princess Mononoke, My Neighbor Totoro, Nausicaä…).

## 1.2.11.0 — 2026-12-08

### Changed

- **"Para ti" weighs what was actually watched.** A series counts by its distinct episodes played (full from 6); a
  title started and dropped (a movie left before 20%, a series left after at most 2 episodes with more waiting, 14
  days untouched, not a favorite) now counts against what it recommends. Live TV items are no longer seeds.
- **"Para ti" is more varied.** One watched title brings at most 3 recommendations before every other one has had as
  many, so the row isn't all "more of the last show".
- **"Para ti" titles you keep skipping fade.** A title left unplayed in the row's first 16 places loses 10% per day
  you were active (`portalito/parati/shown-<user>.json`), trending top-ups included; forgotten after 30 days out of
  the row.
- **Home rows move a little every day.** Platform, genre, series and custom rows lead with up to 2 titles released in
  the last 30 days, then titles from the whole library that stay about 3 days each (about a third changes daily), in a
  new order each day. The new movies, series and anime rows keep their titles and move each up to 6 places a day.

### Added

- **`GET Portalito/Admin/ForYouCheck`** (admin): hides each user's 5 latest watched titles and counts how many the
  current and the previous "Para ti" scoring recommend back in the first 24. Read-only.

## 1.2.10.1 — 2026-12-08

### Fixed

- **One slow image CDN no longer aborts the whole image repair.** A header fetch that hits its 20 s timeout surfaces as
  a cancellation, and the repair's error handlers let cancellations through, so a single stalled poster host ended the
  run as "Cancelled" before any healed poster was saved. Timeouts are now treated like any other failed fetch (that
  poster or folder is skipped); only stopping the task itself ends the run.

## 1.2.10.0 — 2026-12-07

### Fixed

- **The image repair now heals title posters stranded on a retired CDN host.** The portal rotates its image CDN
  domains over time; because Jellyfin copies a title's poster only when it first saves the item, and because the
  TMDB blank-filler only fills a *missing* poster (never a present-but-broken one), posters saved months ago kept
  pointing at now-dead domains and showed as broken. The weekly "Reparar imágenes Portalito" task now detects a
  poster whose upstream host no longer resolves, re-resolves it against the portal (the same image lives at the same
  `/public/images/<id>` path on the current host, confirmed with a header-only fetch through the SSRF-guarded image
  proxy), and falls back to the title's TMDB poster when the portal no longer has the image. Movies, series folders,
  seasons and episodes are covered. Network probes run concurrently; saved items are written one at a time.

### Security

- **Xtream credential masking now also covers the query-parameter form.** Some panels put the account
  `username`/`password` in a segment URL's query string rather than its path; those are now masked out of the served
  playlist and restored server-side too, closing a residual leak from 1.2.9.1.
- **Image proxy no longer turns a malformed poster host into a 500.** A bad hostname that fails DNS resolution now
  degrades to the graceful upstream error, as before the DNS-rebinding guard was added. (The guard stays best-effort:
  it stops a host that resolves to the LAN, but the shared upstream client re-resolves on connect, so it is not a
  complete rebinding defense — noted in the code.)

### Fixed

- **Credential masking is a no-op when no IPTV credentials are configured**, so it can't build a degenerate pattern
  that corrupts an unrelated segment URL.
- **Best-effort state files don't swallow unexpected errors silently in their normal (synchronous) save path:** the
  broad catch is confined to the fire-and-forget debounce task, where an escaping exception would otherwise go
  unobserved; a direct `Flush()` still surfaces an unexpected fault.

## 1.2.9.1 — 2026-12-07

### Security

- **IPTV account credentials no longer appear in the live playlist the server hands out.** An Xtream (IPTV) live
  channel's rewritten `.m3u8` embedded each segment's full upstream URL, which for some panels carries the account
  `user`/`pass` in its path. The segment URL is now masked before it is signed into the served playlist and restored
  server-side before the fetch, so those credentials stay on the server.
- **Image proxy hardened.** A recognized-image response with no declared length is now capped like every other path
  (an oversized body is a clean 502, never an unbounded stream), and a poster hostname that resolves to a
  private/loopback address is rejected (DNS-rebinding guard), not just a literal private host.

### Fixed

- **"Para ti" can page past its first window:** the API reported the page length as the total record count, so a
  client paginating on it stopped early. It now reports the full filtered count.
- **Title-name overrides take effect without waiting:** saving `TitleNames` now bumps the channel's listing cache
  stamp, so a corrected name shows on the next load instead of only after the 3-hour cache expiry or the daily
  rollover.
- **Resolved CDN sessions follow "newest wins" strictly:** a slow store (a seeded or late-resolving license) can no
  longer overwrite a fresher session another path cached first.
- Minor robustness: the probe-wait timer is released as soon as the probe wins its race, and the best-effort state
  files swallow any serialization error on their fire-and-forget save rather than leaving it unobserved.

## 1.2.9.0 — 2026-12-07

### Changed

- **"En vivo" rows open on the channels people watch most, one copy each.** The portal lists a channel several times
  ("RCN HD", "RCN HD+", "RCN FHD", "RCN COL HD") in no useful order, so "En vivo · Colombia" opened on four RCNs and
  six Win Sports. Now each channel shows once, in its best copy (FHD over HD+ over HD), with the most watched first:
  Caracol, RCN and Canal 1 as Colombia's ratings rank them, then the region's main sports, news, kids and
  entertainment channels. Channels not on that list follow in the portal's order. The other copies, and the numbered
  feeds of a channel also listed plainly ("Win Sports 1-4"), go at the end. Web and Wholphin show the same order.

## 1.2.8.0 — 2026-12-07

### Added

- **Live TV first for whoever prefers it** (`LiveFirstUsers`, "Live TV first for" on the settings page): the people
  listed get their live TV libraries ("En vivo") at the top of their home, ahead of "Para ti", instead of last. It
  works on the web and in Wholphin, and each sync keeps that order. Needs `ArrangeLibraries`.

## 1.2.7.0 — 2026-12-07

Fixes from the review of 1.2.6.0. Measured on the test server, alternating titles nobody had played, a start now takes
4.0 s on average after opening the title's page (9.0 s at worst), against 7.3 s (14.3 s) without.

### Fixed

- **Opening a channel title's page didn't save the portal call when play was pressed.** The start now uses the session
  the page's warm-up left with the proxy.
- **The proxy kept the older session** when a newer one came in at play time. The newest license the portal hands
  out now replaces it, since the older one may no longer be valid.
- **A warm-up could download a whole film** if the CDN ignored the range it asked for. It now reads only a 206
  answer, and never more than a megabyte.
- **A TS title could lose a track the probe had found.** ffmpeg's analysis is now 3 s only for mp4, whose index lists
  every track. TS gets the same 10 s the probe used, instead of 200 s; on one TS title, 200 s took 8.9 s before the
  first segment.
- **Warm-ups only run for titles the person can open**, and their library lookups now run in the background.
  Before, an episode's playback info first listed the whole series. They also start before a mirrored episode's page
  preparation, which can take up to 10 s.
- The probe works on its own copy of the source. The "took over … s" log line now gives the wait that was actually
  used.

## 1.2.6.0 — 2026-12-07

Faster playback starts.

### Changed

- **Titles start sooner, above all ones nobody has played lately.** Measured on the test server, alternating titles
  nobody had played:

  | | Average start | Slowest start |
  |---|---|---|
  | Before | 7.3 s | 18 s |
  | Now, after opening the title's page | 3.3 s | 5.3 s |

  The time went to two places: the portal's answer, and the CDN sending a part of the file it hadn't served yet
  (1.7-5.9 s, against 0.08 s once it had).
  - **The page gets the title ready** (setting **Get titles ready while their page is open**, on by default). Opening
    a title's page asks the portal for it in the background and reads the first and last megabyte of the file, the
    parts ffprobe and ffmpeg read first. A mirrored series' page does the same for the first episode not watched, and
    starting an episode does it for the next one. At most two run at once, each title once every 10 minutes.
  - **One portal answer per start instead of two.** The answer to the play call is handed to the proxy, so the track
    probe and ffmpeg no longer ask again. The CDN route from `get_slb` is reused across titles for 5 minutes.
  - **ffmpeg starts converting sooner** on titles whose tracks are known: it analyses 3 s of the stream, not Jellyfin's
    200 s default (in 1.2.7.0: 3 s for mp4, 10 s for TS).
  - **A slow track probe no longer holds up the start** of a title played before. The start waits 6 s, then goes ahead
    with the runtime remembered from earlier plays, and the probe finishes in the background for the next start. A
    title never played still waits for its probe, because Jellyfin can't build the HLS playlist without a runtime.

### Added

- **The log shows where a slow start spent its time.** A start that takes over 5 s writes "Playback start: … took …"
  with the portal, track-probe and subtitle times. Opening a file that takes over 3 s writes "the portal and CDN took …".

## 1.2.5.0 — 2026-12-06

Smooth playback on LG and Samsung TVs, stand-up rows, and new people's homes in order from the start.

### Fixed

- **LG (webOS) and Samsung (Tizen) TVs stopped 40-60 seconds into a title.** Their app couldn't play the portal's
  HEVC as it comes and retried. The retry ran under a play session the app never reported, so Jellyfin deleted that
  stream's files. These TVs now get the video encoded to H.264 from the first request (setting **Smooth playback on
  LG and Samsung TVs**, on by default). Other apps are unchanged. Hardware acceleration on the server is recommended.
- **A new person's home listed the libraries A-Z** until the whole "Para ti" run finished (about 15 minutes on a
  20-person server). It is now in the plugin's order within a minute of creating them.

### Added

- **The log names any player that loses its stream:** "Playback: … asked for a part of a stream Jellyfin had already
  deleted". A TV that still stops shows up in the log even if nobody reports it.
- **Two new options for TMDB rows** (`CategoryLibraries`, `FeaturedRows`):
  - `person=` lists titles with any of those people in the cast.
  - `maxruntime=` sets the longest runtime, in minutes.

  Together they make a Latin American stand-up row. TMDB tags those specials with no "stand-up" keyword, but each
  one lists its comedian. Example in DESTACADO.md.

## 1.2.4.0 — 2026-12-06

Steadier playback and resume, a nightly sync that fetches only what changed, and less work for the server.

### Fixed

- **Channel titles never showed in "Continuar viendo".** Their position was saved, but hiding each person's "Para ti"
  from the others used a Jellyfin setting that, when set, limits Continue Watching to library titles. That setting is
  no longer used (and is cleared on the next sync); "Para ti" stays hidden as before.
- **A movie could stop partway when the portal's server dropped the connection.** The stream is now picked up again
  from where it broke, up to three times, without the player noticing.
- **Seeking or resuming after a long pause could fail for hours** when the portal answered the stale session with an
  unusual error; the session is renewed.
- **A wrong runtime estimate could mark a title watched early** or misplace where it resumes; a probe much shorter than
  the known runtime is ignored. An mp4/mkv probe, which is exact, always wins, so a portal duration that was too long
  no longer keeps a finished movie in "Continuar viendo".
- **"Nombres de títulos" now also renames channel titles without a TMDB key**, as it does in the libraries.
- **A movie or series lost its TMDB artwork and synopsis** when only TMDB's Portuguese-title answer failed; that
  answer is now optional.
- **A title's Latin American name lookup that failed once could never be retried** until a restart.
- **Running "Para ti" by hand from the Dashboard refreshes everyone's**, not only the people waiting for a refresh.
- **Episodes of "Siguiendo" could take too long to start** when the portal was slow to give subtitles: playback now
  waits at most 6 seconds for them.
- A rare race could open two sessions for the same live channel (a "license in use" error against itself).
- The log no longer fills with "the response has already started" warnings each time a player closes a stream.

### Changed

- **An imported history now shapes everything personal.** Imported history is what was brought in from another server
  or from Netflix. "Para ti" draws on up to 100 titles, up from 25, so a whole year of Netflix counts. A title watched
  a season ago still counts half; before, it counted half after only a month. The order of the genre and series rows
  follows the imported titles too. A library of one country's titles ("Series coreanas") moves up for someone who
  mostly watches that country's shows.

- **"Para ti" refreshes only for the person who watched or marked something**, instead of everyone's (21 libraries on
  a family server) each time.
- **The nightly sync fetches only the series with something new.** Every listing of the portal says, per season, how
  many episodes are up and when it last changed; a series whose season says the same as when it was last fetched isn't
  asked for again (a weekly refetch catches anything else). The ones that are fetched go three at a time. Measured on
  the test server: 1 min 20 s on a night with nothing new (10 of 1,050 series fetched), 11 min when everything is due
  — it took 17–37 min one series at a time.
- **TMDB's answers survive a restart** (`portalito/tmdb-cache.json` in the data folder, about 5 MB), so a restart
  doesn't start thousands of lookups over.
- Lighter recurring work: the Wholphin home is built from cached library kinds (about 10× faster after the first
  request), "Siguiendo" reads only recent plays, the "Porque viste" index reads only Portalito's libraries, TMDB answers
  are kept for a whole nightly sync, and the new-movie rows rate candidates without fetching artwork for all of them.

## 1.2.3.0 — 2026-12-06

### Added

- **Title names** (`TitleNames`, empty by default). Names to show instead of the portal's, one per line as
  `Portal name = Name to show`, for the libraries and the channel. For the Portuguese names TMDB can't place
  ("Guardiões da Galáxia = Guardianes de la Galaxia"); a name here wins over TMDB's. In the channel, a title renamed
  to the name of its Spanish copy in the same folder shows once.

### Fixed

- **"Top 10 de hoy" didn't show in Wholphin.** Wholphin's library row shows nothing for a library mixing movies and
  series, so the row now reads the library as a plain item list, newest first (its ranking).

## 1.2.2.0 — 2026-12-06

No Portuguese names, in the libraries or the channel.

### Fixed

- **Series in the libraries named in Portuguese** get their Latin American title too, as movies did in 1.2.1.0 (their
  files are rewritten once).
- **The Portalito VOD channel showed titles under the portal's Portuguese names** (about a thousand movies and eight
  hundred series). A title whose name looks Portuguese is checked on TMDB once and shown by its Latin American title;
  when the portal has its Spanish-named copy in the same folder, the Portuguese one is left out. The answers are kept
  (`portalito/latin-names.json` in the data folder), so each title is checked only once; those not checked while a
  folder lists are checked in the background, and folders list again as names are learned. A Brazilian title with no
  Spanish name keeps its own.

  A title TMDB can't find by its Spanish name is searched by its Portuguese one. Titles already saved by Jellyfin get
  the new name too (Jellyfin copies a channel title's name only when it first saves it), so search shows it as well.

  To rename the whole channel at once rather than as people browse, run "Indexar catálogo Portalito" twice: the first
  run learns the names, the second puts them on every title.

## 1.2.1.0 — 2026-12-06

Movie names as Latin America knows them, and a smaller "Destacados" in Wholphin.

### Fixed

- **Some movies were named in Portuguese** ("Vingadores: Ultimato", "Homem-Formiga e a Vespa"). The portal holds some
  titles twice, once under their Portuguese name with the English one as an alias, and the libraries sometimes took that
  one. Now:
  - the libraries' movies are shown by their Latin American title from TMDB when TMDB translates it, or when the
    portal's name is the Portuguese one ("Avengers: Endgame", "Ant-Man y la Avispa"); a Spanish name TMDB has no
    translation for stays. Only the name shown changes: the folder, the item and its watch history stay;
  - when the portal has a title twice, the copy named in Spanish is used for the TMDB rows ("Para ti", "Top 10 de hoy",
    genres, platforms, "Porque viste X").

  The channel's own listing (Portalito VOD) still shows the portal's names.

### Changed

- **"Destacados" in Wholphin is as large as "Para ti"** (it was larger).

## 1.2.0.0 — 2026-12-06

A home screen like a streaming service's, on the web and in Wholphin: a banner, a Top 10, rows that change every day
and follow each person's taste, and rows built from what each person just watched.

### Added

- **"Destacados"** (`FeaturedRow`, on by default). Each person's home opens on their first six "Para ti" titles:
  - on the web, as a rotating banner with backdrop, logo and synopsis (a script the plugin serves and adds to the web
    client's page);
  - in Wholphin, as a first row of extra-large cards, so the app's header shows the title's backdrop, logo and
    synopsis. The "Para ti" row then continues from the seventh title.
- **"Top 10 de hoy"** (key `top-10`). TMDB's ten most popular movies and series of the day that the portal has, ranked,
  right after "Para ti", as wide cards with the place drawn large beside the image. Refreshed daily.
- **"Porque viste X"** (`BecauseYouWatchedRows`, on by default). Up to two rows per person, after the new titles: TMDB's
  recommendations for something they watched lately (or in their imported history), among Portalito's libraries. Web
  and Wholphin. New endpoints `GET Portalito/BecauseYouWatched?slot=n` and `GET Portalito/BecauseYouWatched/Rows`.
- **Rows that change every day** (`RotateRows`, on by default). Platform, genre, series and custom rows keep their four
  newest titles first and bring twelve others from the whole library right after, different each day and the same for
  everyone all day.
- **Genre and series rows in each person's order** (`PersonalRowOrder`, on by default). Someone who watches horror gets
  "Terror" first; someone who watches family films, "En familia". Matched from the genres of what they watched lately.
- **Logos on wide cards** (`LogoOnCards`, on by default). A title with no landscape image of its own, whose wide card
  was its plain backdrop, gets its logo drawn on it.

### Changed

- Series' `tvshow.nfo` now carries their TMDB id in a `portalito_tmdb` element, which Jellyfin ignores (a TMDB provider
  id could change what a series' watch data is keyed by). It fills in as series are refreshed, within a day.
- `GET Portalito/ForYou` takes `startIndex`.
- The web client's page is always sent fresh (`no-cache`, no `Last-Modified`), so switching "Destacados" and "Porque
  viste X" off reaches browsers that loaded it before.

### Fixed

- A library the plugin renames (1.1.2.0's "Series nuevas", "En familia"...) could stay listed under its old name next to
  the new one until the server restarted. The sync now queues Jellyfin's library scan after a rename, which drops the
  old entry.

## 1.1.2.0 — 2026-12-06

A home screen that reads like a streaming service on the web and in Wholphin alike, "Para ti" without what people
already watched, and new users who see everything from the start.

### Added

- **Wholphin home per person** (`WholphinHome`, on by default). With the Wholphin Companion plugin installed, Portalito
  answers Wholphin's home request with the person's own rows:
  - "Continue watching" (wide, with titles), then their "Para ti" (wider);
  - then their libraries in the same order as the web home, as posters, and live TV as small square logos.

  A library added later, or "Navidad" moving up in December, reaches the TV without editing Wholphin Companion.
- **Home order for everyone** (`ArrangeLibraries`, on by default). Each sync sets every user's library order, which the
  web home and Wholphin follow:
  - "Para ti", then libraries in season, then the server's own libraries;
  - then Portalito's: new series, movies and anime, then streaming platforms, then genres, then series;
  - live TV last.
- **Seasonal libraries** (`SeasonalLibraries`, default `Navidad: 12-01 - 01-06`). A library moves up to right after
  "Para ti" during its days.
- **New users are set up** (`NewUserSetup`, on by default). About 20 seconds after a user is created, once, they get
  every library and channel without live TV, and their "Para ti" is built right away.
  - The config page flags users who can't open the Portalito channel, who see every Portalito library empty, with a
    button that gives them the same access (`POST Portalito/Admin/FixUsers`).
- **Users hidden from the sign-in screen** (`HideUsersFromLogin`, on by default). Nobody sees who else uses the server;
  people sign in with their name and password, or Quick Connect. Done once per user.
- **Web home starts with "Continue watching".** For users who never chose their home sections, the library tiles move
  from the top to the end, so the rows come first.

### Changed

- **Clearer library names.** "Novedades · Series", "· Películas" and "· Anime" become "Series nuevas", "Películas
  nuevas" and "Anime nuevo", and "Familiares" becomes "En familia". Libraries are renamed in place, so their titles and
  watch history stay.
- **Streaming platforms come before genres.**
- **"Para ti" says when it isn't personal yet.** While someone has watched too little for recommendations, their row is
  called "Populares para empezar". The library names on the web are just "Para ti", without the user's name.

### Fixed

- **Finished titles stayed in "Para ti".** The library kept anything played lately, so a finished or marked-watched
  title lingered, and Wholphin showed it. Now it keeps only what someone is in the middle of, and `Portalito/ForYou`
  leaves out what the caller watched.
- **Marking a title watched didn't refresh "Para ti".** Marking a title watched or unwatched, or a favorite, now
  refreshes it like finishing it does, at most every 30 minutes.

## 1.1.1.0 — 2026-12-04

"Para ti" in Wholphin: one home row for everyone that shows each person their own picks, and Wholphin rows that keep the
size and shape set on the server.

### Added

- **`GET Portalito/ForYou`.** It returns the calling user's own "Para ti" titles, best first, as a regular item list.
  - A client home row defined once for everyone shows each person theirs. In Wholphin that's a `CustomEndpoint` row
    with endpoint `Portalito/ForYou`.
  - The library is found from who is asking, never from a parameter.

### Fixed

- **Wholphin rows ignored their server-side size, shape and image type.** The Wholphin Companion plugin (0.1.1.0)
  serves each row's `viewOptions` with PascalCase keys, which the Wholphin app ignores. Portalito now turns those keys
  camelCase in `/wholphin/homesettings`, so a row's height, aspect ratio and poster/landscape choice reach the app.

- **"Para ti" series kept TMDB art after a fanart.tv key was added.** A series was marked as having its
  high-resolution art on every run, rebuilt or not, so it never fetched the fanart.tv art. The mark now goes on only
  once the series is rebuilt with it.

## 1.1.0.0 — 2026-12-03

**"Para ti"**: every person gets their own home row of movies and series picked from what they watched, first of all,
with bigger cards and high-resolution art. Home rows now read like a streaming service ("Netflix", not "Recently added
in Netflix"), and the plugin no longer breaks playback when its Docker container restarts.

### Added

- **"Para ti": a home row for each person, first of all.** Every user who can open the Portalito channel gets their own
  library of movies and series recommended from what they watched.
  - **Where the picks come from:** TMDB's recommendations for their recent, favorite and in-progress titles, from any
    library or the channel. Titles they already saw are left out, and only titles the portal has are kept.
  - **Who sees it:** only that user. It is first in their list and home screen, drawn as **wide 16:9 cards** that stand
    out from the other rows.
  - **New users** get trending titles until they have some history.
  - **Refresh:** nightly, and within about half an hour after someone finishes a movie or an episode (new task
    **Actualizar Portalito · Para ti**).
  - **Settings:** one checkbox per person under **Para ti**, and the group checkbox turns it off for everyone, people
    added later included. It needs the TMDB key.
  - **History from another server:** an admin can import it for a user with `POST Portalito/Admin/ForYouSeeds`, so
    their row starts out personal.

- **Home rows titled by library name.** A row now reads "Netflix" instead of "Agregado recientemente en Netflix".
  - It applies to browsers and the apps that load the server's web client, not to Wholphin, Android TV or Swiftfin.
  - It applies to every library's row. It's on by default; turn it off in **Home & libraries**.
  - The plugin rewrites that one translated string as the server sends it, so nothing on disk changes and server or
    container updates keep it.
- **Bigger cards in the "Para ti" rows**, about 1.5 times the usual wide card in the web client.
- **High-resolution art in "Para ti".**
  - **Posters** are 1000×1426 instead of the portal's 262×370.
  - **Card images** are landscape art with the title drawn in, 1000 px wide or more.
  - **Backgrounds** are 1920×1080 (some 4K).
  - **Sources:** fanart.tv first, with a free personal key in the new **fanart.tv API key** setting
    (`PORTALITO_FANART_API_KEY`). Otherwise TMDB at its larger sizes. A fanart.tv card under 960 px wide loses to TMDB's.
  - **Existing titles:** their art is refreshed once. The other libraries keep their current images.

### Upgrade notes

- **First sync after updating.** It builds one "Para ti" library per user (each person's library list grows by one
  that only they see) and rewrites the existing `.strm` files with the new proxy address. Expect a longer first sync
  on servers with many users.
- **History from another server.** Optionally, import it per user with `POST Portalito/Admin/ForYouSeeds` so their
  row starts out personal.
- **Page reload.** People may need to reload Jellyfin Web once to see the shorter row titles.

### Known issues

- **Clients that use their own layout.** Wholphin, Jellyfin for Android TV and Swiftfin show the "Para ti" row with
  their usual card size and keep their own "Recently added in" titles.
- **Matching depends on names.** A title the portal names very differently from TMDB can't be recommended, and keeps
  the portal's poster.

### Fixed

- **Movies, episodes and live channels stopped playing after a Docker restart.** The proxy address was left empty and
  then resolved to the server's LAN IP. Every `.strm` file was written with that IP, and in Docker the IP changes when
  the container restarts. ffmpeg then failed with "No route to host" and the player gave up after three retries. An
  empty proxy address now means loopback (`127.0.0.1`, with Jellyfin's own port, HTTPS and base path), which never
  changes because ffmpeg runs on the same server.
  - **Upgrade note:** after updating, run "Sincronizar Portalito · Siguiendo" and "Sincronizar Portalito · Novedades"
    (or wait for their nightly runs) so existing `.strm` files are rewritten.
  - Servers with a hand-set proxy address are unaffected.

## 1.0.0.0 — 2026-12-02

**Portalito 1.0** — the first stable release. Jellyfin's home screen now fills up like a streaming service, with rows of
new releases, genres, series, streaming platforms and live TV, and every setting lives in a redesigned page with a
checkbox for each row.

Portalito turns an IPTV portal into Jellyfin content: a **Portalito VOD** channel (Descubrir, Destacado, TV en vivo
and, optionally, TV IPTV), a **Live TV** tuner with guide, the whole catalog in Jellyfin's search, Next Up and Continue
Watching for what you watch in the channel, and now home-screen rows. Every stream goes through the plugin's own
signed proxy, so no portal credential ever reaches a client.

### New: home-screen rows

Jellyfin builds its "Recently added" home rows from libraries only, never from channels. Portalito now keeps small
libraries of its own -- `.strm` links, `.nfo` files and artwork, no video files, nothing recorded -- so each one gets
its own row:

- **Novedades · Series / Películas / Anime**: the best-rated recent releases of a catalog you pick ("del momento":
  released in the last 30 days, widening to 60 and 90 when the month is thin, with enough TMDB votes that obscure
  titles stay out), best first. Up to 40 shows (with every episode) or 60 movies. Without a TMDB key, simply the newest.
- **Movie genres**: Acción, Comedia, Terror, Ciencia ficción, Romance, Animación, Documentales, Familiares.
- **Series**: Series populares, Series mejor valoradas, Series coreanas, En emisión hoy.
- **Streaming platforms**: Netflix, Apple TV, Disney+, Prime Video, HBO Max, Paramount+ -- each platform's own series.
- **TV en vivo**: a row per folder of the channel's live TV that you choose (Colombia and Deportes by default), its
  channels as logo cards that play live straight from the home screen. A live channel never lands in "Continue
  watching" and never counts as watched.
- **Custom libraries**: any Destacado-style row of your own (`Western | discover-movies | genre=37`), one per line.

How they behave:

- Up to **150 titles** per genre, series or platform row (only titles your portal has), newest release first.
- **Refreshed daily at 04:00**, and as soon as you save a change. Run "Sync libraries now" to refresh by hand.
- Placed **after your server's own libraries**, in a fixed order: Novedades, genres, series, platforms, custom, live TV
  last. A row you move yourself stays where you put it; one switched off and back on returns to its place.
- Movie posters fall back to TMDB when the portal's are dead, and movies and shows get TMDB artwork (backdrops,
  landscape thumbs, logos) for the home and details pages.
- A title someone is watching, finished or marked favorite lately stays in its library after dropping out of the row.
- A series watched in a home row shares its progress with the same series in the channel and in Next Up.
- Users who can't open the Portalito channel don't see these libraries either.

### New: a checkbox for every row

- One checkbox per library, one per group, and a master switch. **Everything is on by default.**
- **Switching a library off removes it right away** -- the library, its files and its titles, gone from the home screen
  within seconds. Switching one on fills it within a few minutes.
- Only what you switch off is ever removed. A library that's on but can't be built right now (no TMDB key for a while,
  a catalog cleared, a Destacado row renamed) is kept as it is and picked up again once it can be. Nothing is removed
  while the plugin isn't configured, and a library of your own that happens to include one of Portalito's folders
  loses only that folder, never itself.
- Each library shows its title count, or why it can't be built ("Choose a catalog", "Needs a TMDB API key").

### New: a redesigned settings page

- **Five tabs**: Connection, Home & libraries, Channel, IPTV, Maintenance. Portal protocol details, host discovery, CDN
  signing and device extras are folded under their own sections, so a new install sees only what it needs.
- **A status strip** at the top: the last connection test, how many libraries are on, and the library sync's progress,
  last run and next run. A tab with something to look at shows a dot.
- **A Save bar that stays in view** and says when there are unsaved changes.
- **Required fields marked**, inline checks before saving (3DES key length, URLs) and warnings that don't block
  (time zone, hosts). Every secret is masked, with a Show/Hide control.
- **Lists one per line**: the Destacado rows and custom libraries are edited as multi-line lists instead of one long
  `;`-separated line.
- **Catalog pickers** for the Novedades libraries, filled from your VOD catalogs.
- **Import / export** now ignores `# comments` after a value (as in `.env.example`), accepts quoted values, treats a
  blank yes/no as its default, keeps your provisioned device serial when the pasted value is empty, and exports the
  same keys `.env.example` uses.
- Works in every Jellyfin theme, on phones (360 px) and with the keyboard (arrow keys between tabs).

### Fixed and improved

- Saving the settings no longer changes values you didn't touch: a playback source written in other casing, a catalog
  saved by its label, a disabled-library key in other casing or a catalog list saved on several lines all survive a
  save as they were.
- The settings page stops asking the server for its status once you leave it.
- Destacado's title matches are cached for a week (misses for a day), so the daily refresh doesn't search the portal
  again for titles it already placed; TMDB list lookups are cached more widely.
- Rotating the stream signing secret now also rewrites the home-screen libraries' links.

### Upgrading from 0.x

- **Expect a long first fill.** With everything on by default and a TMDB key set, the first 04:00 run (or the first save
  of the settings) creates the genre, series, platform and live TV libraries: a few thousand portal calls, around an
  hour. Later runs are much shorter.
- **Novedades needs its catalogs.** Open **Home & libraries** and pick the catalog each Novedades library reads; until
  then they show "Choose a catalog".
- **Prefer fewer rows?** Untick what you don't want before the first run, or anytime later: it's removed on save.
- Settings carry over. The old free-text "Destacado rows as libraries" field is now **Custom libraries**; the built-in
  genre, series and platform rows replace what you may have listed there, so clear entries that duplicate them.

### Known issues

- A series that's both in a home row and being followed for Next Up is one series to Jellyfin's watch data, but whether
  Next Up or Continue Watching ever lists it twice hasn't been verified.
- Live TV rows show square logo cards in Jellyfin's web app; other clients may draw them differently.
- Live channels play like the channel's own and need the portal's live TV to be reachable from the server.

## 0.6.0.0 — 2026-11-23

Cleans up the decorated channel names in the TV IPTV tab.

- **Normalized live-channel names.** Panel names come heavily decorated — country/provider prefixes (`AR |`,
  `CO |`, `CR:`), unicode look-alikes (`E$PN`, `F⚽X`, `TⓝΤ`), leetspeak (`$P0RTS`, `L1GA`, `P3RU`), quality
  tags (`HD`/`SD`/`FHD`/`4K`), operator/backup tags (`OP 02`) and emoji (`⭐`). Each channel now shows a clean,
  readable name that keeps the brand, the channel number and the original casing, with country, quality and
  operator moved into a tidy `· AR HD #2` suffix so channels that differ only by those stay distinct.
- **Existing channels get renamed too.** The weekly "Reparar imágenes Portalito" task now also re-applies the
  cleaned name to channels Jellyfin already saved (names are sticky like images), so installs don't need a full
  channel rebuild to pick up the change.

## 0.5.1.0 — 2026-11-23

Makes the TV IPTV channel-logo backfill actually work and feeds it into the folder collages.

- **Fixed the logo source.** The community set (iptv-org) moved logos into a separate file; 0.5.0.0 looked for
  them in the old place and so found none. The backfill now joins the channel list and the logo list (preferring
  a channel's in-use, largest logo).
- **Matches the messy channel names.** Panel channel names are decorated with country/provider prefixes
  (`AR |`), quality suffixes (`HD`/`SD`/`FHD`), and unicode look-alikes (`C∆N∆L`, small-caps `ʜᴅ`); these are now
  stripped before matching, which greatly increases how many channels get a logo.
- **"24/7 &lt;show&gt;" loop channels get the show's artwork.** These aren't real broadcasters (no channel-logo set
  has them), so the show/movie title is read from the name ("24/7 Betty la fea" -> Betty la fea) and its TMDB
  poster is used (needs the TMDB key). A real show/movie wins a poster; a genre loop or an unmatched name keeps a
  generated name tile.
- **Dead panel-icon hosts no longer leave a broken image.** Many channels ship an icon URL on a host that's down;
  a backfilled logo is preferred over the panel icon, and a panel icon is only used when its host actually serves
  it (checked once per host) — otherwise the channel gets a name tile instead of a broken image.
- **Wikimedia logos now load.** Some community logos are on Wikimedia Commons, which answers 403 without a
  User-Agent; poster/logo fetches now send a descriptive one.
- **Folder collages use the backfilled logos too,** so a category of channels the panel shipped without logos no
  longer shows the same logo four times, and the TV IPTV category thumbnails are kept current.
- **The weekly "Reparar imágenes" task now also refreshes live-channel logos** (portal and TV IPTV), so a channel
  whose logo was filled in after it was first browsed picks it up instead of keeping Jellyfin's first saved image.
- Backfill runs within a short per-listing time budget so a slow source never holds a listing open; results are
  stored and reused for good.

## 0.5.0.0 — 2026-11-23

Nicer thumbnails for the TV IPTV tab. No effect unless the TV IPTV tab is enabled.

- **Category folders now show a 4-image collage** of the channels inside them (the same style as the portal's
  own folders), instead of a single channel's logo — so a folder's tile actually represents what's in it.
- **Channels with no logo are filled in automatically.** When the IPTV account ships a channel without a logo,
  Portalito looks it up once in a public community IPTV logo set (matched by channel name), stores the result,
  and reuses it from then on. Channels with no match get a clean generated name tile instead of a blank. The
  lookup runs in the background, so opening the tab stays fast and a found logo appears on a later open.

## 0.4.0.2 — 2026-11-23

Opening the Portalito channel is fast again when the TV IPTV tab is enabled.

- The TV IPTV tab's root thumbnail is now built **in parallel** with the portal tabs' thumbnails (it was added
  after them) and is **bounded by a short timeout**, so a slow or large IPTV account can no longer delay the
  channel from opening. If the thumbnail isn't ready in time the tab simply opens without it that once; a warm
  cache makes the next open instant. No effect unless the TV IPTV tab is enabled.

## 0.4.0.1 — 2026-11-23

Fixes TV IPTV live playback. Panels that serve live channels as HLS (an `.m3u8` playlist) rather than a raw TS
stream now play — the first-release direct relay only worked for raw-TS panels, so on an HLS panel channels failed
to start or spun on "loading".

- **TV IPTV live now goes through the plugin's HLS proxy**: the channel's playlist is fetched server-side, a master
  playlist is followed to its best variant, and every segment URL is rewritten back through a signed proxy route —
  the same mechanism the portal's own "TV en vivo" uses. The IPTV account's credentials never reach a client.

## 0.4.0.0 — 2026-11-20

A new optional **"TV IPTV"** tab that lists the live channels from your IPTV (Xtream) account directly, alongside
the existing Destacado / Descubrir / TV en vivo tabs. Off by default.

- **New: "TV IPTV" live tab** (under **Dashboard → Plugins → Portalito → Secondary source**, off by default,
  shown only when the IPTV account is configured). It browses the IPTV account's own live categories and channels
  and plays them through the plugin's signed proxy, like the portal's own live channels. This is independent of
  the **Playback source** setting (which governs movie/series playback): the IPTV tab always plays from the IPTV
  account.
- Grid of channels only — no EPG/guide. Channel logos come from the IPTV account.

## 0.3.1.0 — 2026-11-20

Optional self-healing for automatic host discovery, so the plugin keeps working after a portal retires the seed
hosts you first configured. No effect unless you turn it on.

- **New: keep discovery seeds fresh automatically** (under **Dashboard → Plugins → Portalito**, off by default).
  With it on, each successful host discovery also records the current discovery-service hosts as extra bootstrap
  seeds, so discovery can still start after the hosts you configured are retired. The learned seeds are tried
  **after** your configured hosts, are kept newest-first and capped, and never change which hosts the portal API
  is actually called on — so your configured hosts are never overwritten.
- A companion **discovery seed service name** setting (default `dcs`) names which discovered service answers the
  discovery request; leave it unless your portal names that service differently.

## 0.3.0.0 — 2026-11-19

Rebuilt for **Jellyfin 12**. Jellyfin 12 runs on .NET 10 and won't load plugins built for the 10.11 line, so
this release retargets Portalito to it; the 10.11-compatible build stays available as 0.2.0.1.

- **Requires Jellyfin 12** (target ABI `12.0.0.0`). Install this on a 12.x server; keep 0.2.0.1 on 10.11.x.
- Retargeted to **.NET 10** and built against `Jellyfin.Controller` 12.0.0 (the 12.0 ABI floor), so it loads on
  any 12.x server.
- No functional changes to Live TV, VOD, discovery, signing or the proxy — the migration is build-only. The one
  API that Jellyfin reworked (the user list) was already resolved at runtime, so no behavior changed.

## 0.2.0.1 — 2026-11-18

Robustness fixes for the 0.2.0.0 host-discovery and request-signing features. No effect on installs that don't
use them.

- A wrong-length discovery AES key no longer throws on every request; discovery just falls back to the
  configured hosts (and is retried later), instead of leaving the plugin unable to call the portal.
- Discovered host values are now normalized (any scheme or path stripped) the same way configured hosts are, so
  a host returned as a full URL still works.
- After every host fails, discovery now waits a short cooldown before re-resolving, instead of paying a fresh
  discovery round-trip on each call during an outage.
- The discovery request is now signed too when a signature secret is set, in case the portal enforces the
  signature on that endpoint.

## 0.2.0.0 — 2026-11-18

Keeps Portalito working against portals that have tightened their API — they now sign every request and hand
out their real hosts dynamically instead of publishing fixed ones. Two new, optional settings under **Dashboard
→ Plugins → Portalito** (advanced), both empty by default, so **existing installs keep working unchanged** until
you fill them in.

- **Signed requests.** Some portals now reject any call that isn't signed. Set a **Request signature secret** and
  Portalito signs every request the way the portal's own app does (a per-request `X-Request-Trace` token plus an
  `X-Client-Meta` hash of it). Leave it empty to send requests exactly as before.
- **Automatic host discovery.** Some portals no longer talk on fixed hosts — the app has to ask for the live
  ones at startup, and they rotate. Set a **discovery AES key** and **discovery path** and the hosts you
  configure become *seeds*: Portalito asks them for the current hosts and uses those, re-checking automatically
  when they change, so playback doesn't break when the portal moves. Leave them empty to call your configured
  hosts directly, as before.

## 0.1.2.14 — 2026-11-13

- **New: a secondary IPTV source, so you can keep watching when the portal is down.** You can now point
  Portalito at an Xtream Codes (IPTV) account as a backup. When the portal is unavailable, the Destacado rows
  still browse, play and resume — the movie or series is matched to your IPTV account (by TMDB id for series,
  title + year for movies) and streamed from there instead, through Portalito's own proxy. Set it up under
  **Dashboard → Plugins → Portalito**: fill in the IPTV base URL, username and password, and pick a **Playback
  source** (Portal only / IPTV only / Portal then IPTV / IPTV then Portal). Movies and series are supported;
  live TV from the IPTV account is a later step. Leave the fields empty to keep Portalito portal-only exactly
  as before.
- **Movies and series now play in their best quality (real 1080p).** The portal offers each title in several
  renditions (480p / 720p / 1080p); Portalito was picking whichever the portal listed first — usually the
  lowest. It now selects the highest available rendition, so playback uses the full quality your account is
  entitled to.

## 0.1.2.13 — 2026-10-29

- **The year now reaches series you already had.** 0.1.2.12 added the year to series names ("One Piece (1999)"
  vs "One Piece (2023)"), but Jellyfin only applies a channel item's name when it first creates it, so shows
  already in your library kept their bare title. The startup "Reparar series Portalito" task now gives those
  existing series their year too — so after installing this and restarting, your whole catalog is labelled, not
  just newly-seen shows. Runs again weekly; nothing to do by hand.

## 0.1.2.12 — 2026-10-28

- **Series now show their year, so a show and its remake tell themselves apart.** The portal carries some shows
  twice — the 1999 *One Piece* anime and the 2023 Netflix live-action both list simply as "One Piece", and the
  plain one was the live-action. Series folders now carry their year ("One Piece (1999)" vs "One Piece (2023)"),
  in browse and in Jellyfin's global search. Movies keep their bare title.

## 0.1.2.11 — 2026-10-27

- **The anime sub-genre rows are now part of the default home.** 0.1.2.10 added them as an option; now a fresh
  install (and any install still on the default rows) gets Shōnen, Seinen, Shōjo y Josei, Isekai, Vida escolar,
  Recuentos de la vida, Ciencia ficción y espacio, Sobrenatural y mitología, Deportes, Mecha and "Anime mejor
  valorado" out of the box, alongside the existing rows. Existing installs still on a previous default are
  upgraded automatically on this release; customized rows are left untouched.

## 0.1.2.10 — 2026-10-27

- **More anime "Destacado" rows, by sub-genre.** The home can now browse anime the way fans think of it —
  Shōnen, Seinen, Shōjo, Isekai, Vida escolar, Recuentos de la vida, Ciencia ficción, Sobrenatural, Deportes,
  Mecha — not just one "Anime del momento" row. These use TMDB keywords, so they stay current on their own as
  new titles are tagged; only titles your portal actually has are listed.
- **New "BBC" row in the default home**, alongside Netflix, Disney+, HBO and the rest — British series like
  Doctor Who, Red Dwarf, Sherlock and Peaky Blinders. Existing installs still on the default rows get it
  automatically on upgrade; if you customized your rows, they're left untouched (add
  `BBC | discover-tv | network=bbc country=GB` yourself).
- For custom rows, two new `discover` parameters: `keyword=` / `nokeyword=` (TMDB keyword ids, comma = OR) and
  a new `network=bbc`.

## 0.1.2.9 — 2026-10-21

- **A "Siguiendo" episode picked out of order -- skipping filler, jumping ahead -- starts with your audio and
  subtitles the first time.** Opening an episode that isn't ready yet now gets it ready (subtitles fetched, stream
  inspected) before its page loads. That first open can take a few seconds longer, at most 10; after that it's
  instant. The upcoming episodes the sync prepares in the background open as fast as before.

## 0.1.2.8 — 2026-10-21

- **Fix: the player's "next episode" button started a "Siguiendo" episode with the default audio and no subtitles.**
  0.1.2.7 got the Next Up episode ready ahead of time, but not the one after it, which is what that button opens
  while the Next Up one plays. Each sync now gets both ready.

## 0.1.2.7 — 2026-10-20

- **Fix: a "Siguiendo" episode started from Next Up or Continue Watching played with the default audio and no
  subtitles the first time**, and only offered every language after stopping and starting it again. An episode's
  tracks were only learned at its first playback, after the app had already picked them from the (empty) episode it
  had. Each sync now gets every Next Up episode ready ahead of time -- subtitles fetched and the stream inspected --
  and a sync also runs right after stopping a "Siguiendo" episode, not only a channel one.

## 0.1.2.6 — 2026-10-20

- **Fix: live channels in the channel's "TV en vivo" folder stayed black in Jellyfin for Android TV.** Same cause as
  0.1.2.5's VOD fix: their source didn't carry the item's own id, so Jellyfin found no match and the player never
  started. Live channels in Jellyfin's own Live TV section weren't affected.

## 0.1.2.5 — 2026-10-19

- **Fix: VOD movies and episodes wouldn't start in Jellyfin for Android TV** -- the player opened and never began.
  The app asks Jellyfin for the item's own id as the media source to play, but the channel gave its source a different
  id, so Jellyfin found no match and answered that there was no compatible stream. The source now carries the item's
  id. The web app wasn't affected.

## 0.1.2.4 — 2026-10-02

- **"Siguiendo" shows get the images a library series has**, so Next Up, Continue Watching and the home carousels
  show a picture instead of a blank card: a backdrop, a landscape thumbnail and a logo for each show, and each
  episode's still. They come from TMDB (when a TMDB key is set), else the show's landscape image from the portal.
  An episode only gets a TMDB still when TMDB numbers its season the same way the portal does (same episode count);
  otherwise it shows the series' art rather than another episode's picture. Every followed show is rewritten once
  after updating to fetch them.

## 0.1.2.3 — 2026-10-02

- **Fix: subtitles picked for a "Siguiendo" episode never showed** in Wholphin and Jellyfin for Android TV (the audio
  track change worked). For a .strm episode Jellyfin took the subtitle file next to it for a remote URL and handed the
  apps its path on the server's disk, which they can't open. The plugin now gives them Jellyfin's subtitle link, as for
  any local file. The web app wasn't affected.

## 0.1.2.2 — 2026-10-02

- **Fix: "Siguiendo" episodes wouldn't play from Continue Watching or Next Up in the web app** ("Unable to find a
  valid media source to play"). 0.1.1.6 gave each show a stable id, and Jellyfin re-keyed the series by it while their
  episodes kept the old key, so the series listed no episodes -- and the web app plays an episode from its series'
  list. The sync now points every season and episode at its series' current key (once per start and after changes),
  which repairs servers already affected on the first sync after updating.

## 0.1.2.1 — 2026-10-02

- **Destacado rows are listed best-rated first** instead of A–Z. TMDB rows use TMDB's rating (from 10 votes up), else
  the portal's; unrated titles go last. Another order picked in the app's sort menu still applies. New setting
  `SortFeaturedByRating` (on by default) turns it off.

## 0.1.2.0 — 2026-10-02

The rest of the 2026-10-02 code review.

- **Each series is one item in Jellyfin.** A show's folder was named after whichever season a listing happened to show
  first, so the same show appeared as several series, and the old one was deleted with its seasons when a newer season
  took the lead. Shows are now identified by their name, the same in every folder. Upgrading: old duplicates go away
  as their folders are browsed again.
- **New: "Rotate signing secret"** (config page, Advanced). Revokes every stream URL the plugin has handed out,
  including the permanent ones in the "Siguiendo" files, which are rewritten right away. Use it if a link leaked.
- **Saving a setting no longer interrupts playback or signs the account in again** unless the setting is about the
  portal itself (a TMDB key or a Destacado row used to restart everything).
- **A TMDB outage no longer leaves titles without synopsis or poster for a week**, and a Destacado row built while
  the portal hiccuped is no longer kept for six hours.
- **"Siguiendo": playback is forced through the server for every client call**, subtitles are only fetched for users
  who can see the episode, and copying progress from the channel never undoes newer progress.
- Streams: a CDN that connects but never answers now fails over after 20 s instead of hanging; a live channel whose
  license is in use elsewhere no longer re-registers every few seconds; posters can't point the server at its own LAN.
- Faster start-up (the series repair no longer looks up 30,000 seasons), fewer portal calls when the channel is opened
  cold, runtimes saved in batches, and a damaged runtimes file is kept aside instead of overwritten.
- Destacado rows with the same name stay separate; a film with no TMDB year only matches an unambiguous portal title.
- The log now records any Portalito movie or episode Jellyfin removes (to measure whether movies need the same
  treatment as series).
- Known issue (Jellyfin): a portal subtitle that has to be burned into the video (a client that can't show SRT)
  fails to play; Jellyfin reads the local subtitle file as if it were remote. Clients that show subtitles themselves
  (web, Android TV) aren't affected.

## 0.1.1.6 — 2026-10-02

Fixes from a code review.

- **"Siguiendo" keeps your progress if a show is renamed.** Jellyfin tied a show's watch history to its folder, and
  the folder follows the show's name; each show now carries a stable id that Jellyfin keys the history by.
- **"Siguiendo" series are hidden from users who can't open the Portalito channel.** Someone allowed into every
  library (a kids profile with channels turned off, say) could find and play them in search; such users now get the
  series blocked.
- **Changing the plugin's signing secret or server address no longer breaks "Siguiendo" playback** for up to 12
  hours: the episode links are rewritten on the next sync.
- **A wrong "Siguiendo library folder" can't take over a real library.** A folder that is another library's, inside
  or around one, or full of other files is refused (with a log message); after changing the folder, the library left
  on the old one is removed.
- **A portal hiccup that returns a season with no episodes no longer deletes that season** from "Siguiendo".
- **With a Portalito account, "signed in on another device" no longer breaks the plugin until a restart.** It now
  waits 10 minutes, then signs back in (once; another takeover starts a new wait).
- **Saving the settings no longer registers a new free device each time** when Device SN is left blank.
- **TMDB posters are no longer deleted** by the weekly "Reparar imágenes Portalito".
- **Destacado works with fewer than four catalogs** (without TMDB rows it used to fail entirely).
- Lighter "Siguiendo" syncs; the release workflow now checks the tag matches the version.
- Repository: the scrub guard no longer lists the values it guards against (it stores hashes), and the
  repository's history was rewritten to remove them.

## 0.1.1.5 — 2026-10-01

- **The channel gets the Portalito logo on its own.** Jellyfin only asks a channel for its images when it first
  creates it, so a server that had the channel before 0.1.0.8 never got the logo without a manual "Refresh metadata".
  A new task, **"Logo del canal Portalito"** (at startup and weekly), fills in whichever of the channel's images are
  missing: the square logo, the banner and the backdrop. An image you set by hand is kept.

## 0.1.1.4 — 2026-10-01

- **Each Destacado row shows its own picture again.** Rows were identified by their position in the list, so adding
  rows (like 0.1.1.3's platform rows) gave the rows after them the position, and the picture Jellyfin had stored, of
  another row: Disney+ showed "Películas de anime", HBO showed "Series coreanas". Rows are now identified by their
  name, so reordering or adding rows never mixes them up. Renaming a row gives it a fresh picture.

## 0.1.1.3 — 2026-10-01

- **Destacado rows by streaming platform.** Six new default rows list each platform's own series, most popular
  first, keeping only what your portal has: **Originales Netflix, Apple TV+, Disney+, HBO, Prime Video and
  Paramount+**. Measured on a test server: 34 to 60 playable series per row.
- **New row options** for your own rows: `network=` (a platform's own series: `netflix`, `apple`, `disney`, `hbo`,
  `prime`, `paramount`, …) and `provider=` with `region=` (what you can stream on a platform in your country, movies
  too, e.g. `provider=netflix region=CO`). See docs/DESTACADO.md.
- Upgrading: if your Destacado rows are still the previous default, they get the platform rows automatically. If you
  changed them, they're left alone; add the rows you want from docs/DESTACADO.md.

## 0.1.1.2 — 2026-10-01

- **Subtitles in "Next Up" episodes.** Episodes played from the hidden "Portalito · Siguiendo" library now offer the
  portal's subtitle files (e.g. Spanish and English), like the channel does. They're fetched the first time an
  episode is played.
- **A series you're watching no longer drops out of "Siguiendo".** Only finished or half-watched episodes counted as
  watching, so an episode stopped in the first minute, or one that failed to start, could make the sync drop the
  series and delete its files. Any play in the last 60 days now counts.
- **A series that leaves the library really leaves.** When the last series was removed, Jellyfin skipped scanning the
  now-empty folder and kept listing its episodes, which then failed to play. The folder now always holds a small
  `portalito-siguiendo.txt`, so Jellyfin always scans it.
- Upgrading: a series dropped by mistake comes back on the next sync (at startup).

## 0.1.1.1 — 2026-10-01

- **Resuming or jumping into the middle of a movie or episode no longer fails at random.** To seek, Jellyfin's
  ffmpeg makes 20-30 quick requests, each opening a new connection to the portal's CDN; when one of them took longer
  than 4 seconds to connect, the seek failed and playback stopped with an error (about 1 try in 5 when resuming an
  episode). The plugin now retries such a connection up to 3 times. Measured: 0 failures in 15 resumes, from 2 in 10.

## 0.1.1.0 — 2026-10-01

- **Portalito series now show up in Jellyfin's "Next Up".** Jellyfin builds Next Up only from libraries, never
  from channels, so the plugin now keeps a library called **"Portalito · Siguiendo"** with just the series people
  are watching (played in the last 60 days, or marked favorite), not the whole catalog. It's hidden from everyone's
  menus; its episodes appear only in Next Up and Continue Watching, and play through the plugin like the channel.
  Each person sees only the series they watched.
- What you already watched in the channel carries over, and the sync runs right after you stop an episode, so the
  next one is waiting on the home screen. New episodes and seasons appear within 12 hours.
- New settings: **Keep the hidden "Portalito · Siguiendo" library** (on by default) and its folder. New scheduled
  task **"Sincronizar Portalito · Siguiendo"** (at startup, every 30 minutes).
- Known issue: if the portal's CDN times out when an episode starts, the player shows an error; pressing play again
  works. The channel has the same behavior.

## 0.1.0.9 — 2026-10-01

- **Movies and episodes now show up in Jellyfin's "Continue Watching" and resume where you left off.** Jellyfin
  only keeps a playback position when it knows a title's length; Portalito never told it, so Jellyfin marked
  everything as watched the moment it started. The plugin now gives each title its runtime as it starts playing
  (measured once, then remembered) and in later listings.
- **Episodes now carry their season number and show name**, so they sort properly inside a series.
- New scheduled task **"Reparar series Portalito"** fills in the runtime and season on titles Jellyfin already had;
  it runs automatically once after updating, then weekly.
- Upgrading: a title becomes resumable the first time it's played after updating. Series still don't appear in
  Jellyfin's "Next Up" row — Jellyfin only builds that row from libraries, never from channels; a later version
  will address it.

## 0.1.0.8 — 2026-10-01

- **A logo for the channel.** "Portalito VOD" now shows the Portalito logo (a lit doorway with a play button)
  instead of a blank tile: the square logo as its main image, a banner as its thumb and backdrop. They're
  built in, so they work even before the portal is configured. The plugin also shows the banner in Jellyfin's
  plugin catalog.
- **New optional setting "Channel image URL"** to use your own image instead.
- Upgrading: Jellyfin keeps the channel's old (empty) image until it refreshes it — open the channel's
  ⋮ menu → **Refresh metadata** → *Replace existing images*, or wait for the next library scan.

## 0.1.0.7 — 2026-09-30

- Fix 0.1.0.6's cache key: it was a hash of the configuration, so reverting a setting to an earlier value
  within 3 hours reused that value's old cache file — and on a cache hit Jellyfin serves the folder's last
  stored items, i.e. the in-between listing. The key is now a change counter plus a per-start nonce, so it
  never repeats.

## 0.1.0.6 — 2026-09-30

- **Setting changes show up immediately in the channel.** Jellyfin caches every channel folder's listing for
  3 hours; the channel now gives Jellyfin a cache key that follows the configuration, so saving the Destacado
  rows (or catalogs, or the TMDB key) is reflected in the next listing. Before, the old rows could stay for
  up to 3 hours.
- **Configs saved by 0.1.0.4 get the default Destacado rows.** 0.1.0.4 saved an empty `FeaturedRows`, which
  kept 0.1.0.5's new default from applying. A one-time migration fills an empty, never-seeded field with the
  default rows; clearing the field afterwards still turns them off.

## 0.1.0.5 — 2026-09-30

- **Default Destacado rows.** `FeaturedRows` now comes pre-filled with 11 TMDB rows (Tendencias, Estrenos en
  cine, Próximamente, Películas/Series populares, En emisión hoy, Anime del momento, Películas de anime,
  Series coreanas, Películas/Series mejor valoradas), active as soon as a TMDB key is set. Clear the field
  to use the portal's own rows.

## 0.1.0.4 — 2026-09-30

- **Destacado rows from TMDB.** New `FeaturedRows` setting: each row is a TMDB list (trending, popular,
  top rated, now playing, upcoming, airing today, on the air, or discover by country/language/genre),
  reconciled with the portal so only titles the portal has are listed. Empty keeps the portal's own rows.
  See [docs/DESTACADO.md](docs/DESTACADO.md).

## 0.1.0.3 — 2026-09-30

- **Device self-provisioning.** With `DeviceSn` blank, the plugin registers a fresh free-tier device
  (`v3/snToken` → serial → `v8/active`) and saves the serial. A saved serial that stops working
  (`aaa100080`) is re-provisioned once. New optional `SnTokenSalt` setting.

## 0.1.0.2 — 2026-09-30

- **Import / export box** on the config page: paste a `.env` or JSON object to fill every field; export the
  current values to move them to another server.

## 0.1.0.1 — 2026-09-29

- First working release: built against the Jellyfin 10.11 ABI floor so it loads on any 10.11.x server.

## 0.1.0.0 — 2026-09-29 (withdrawn)

- Initial public release. Loaded as `NotSupported` on servers older than 10.11.11; replaced by 0.1.0.1.
