# Portalito

<p align="center"><img src="assets/branding/portalito-banner.png" alt="Portalito" width="480"></p>

A [Jellyfin](https://jellyfin.org) channel plugin for self-hosted IPTV **portal** middleware — the
kind that exposes Live TV and VOD (movies and series) over an HTTP JSON API and serves streams from a
CDN behind a per-request signed token.

Portalito is a **blank framework**. It ships with **no service built in**: no portal name, no hosts,
no keys, no signing secrets, no catalog. You point it at *your own* portal and paste *your own*
parameters into the plugin's configuration page. Until it is fully configured it stays inert — the
channel hides itself and the connection test reports "not configured".

> **You must supply everything yourself.** This plugin includes no credentials, no server addresses,
> and no proprietary algorithm constants. It is a client shell for a protocol you already have lawful
> access to. Only use it with a service you are authorized to use.

## What it does

- Adds a **channel** with your portal's VOD catalogs (movies / series / kids / anime, whatever you
  configure) and a **Live TV** section with the portal's channels and EPG.
- Plays streams through an **in-plugin re-signing proxy**: Jellyfin's player talks to the plugin, and
  the plugin mints a fresh CDN Content-Auth signature per playlist and per segment. No external
  helper service is required — everything runs inside Jellyfin.
- Optional **TMDB** enrichment for artwork and metadata (you supply your own TMDB API key), and an optional
  **Destacado** section built from TMDB lists (trending, popular, Korean series, anime…), showing only the
  titles your portal actually has.
- Optional **home-screen libraries**: new releases and categories, a per-person "Para ti" built from what each person
  watches, and a hidden library that puts the portal's series in Jellyfin's "Next Up".
- Works beside your **own media**: a title that is both in a local library and in the portal shows once in the home
  rows, local episodes can fill gaps in the portal's series, and a watched mark reaches every copy of a title.
- Optional **video cache**: what each person is part-way through and their next episodes are saved to the server's
  disk ahead of time and start from there.
- Asks the portal and its CDN for as little as it can -- images downloaded once, tracks read once per title, short
  readings at start -- and logs once an hour what it did ask for.
- **Self-provisions** a free-tier device when no device serial is configured.
- An **import / export** box on the config page, so a whole configuration is one paste.

## Requirements

- Jellyfin **12** (target ABI `12.0.0.0`) for Portalito **0.3.x**.
- A portal account and the protocol parameters it uses (see below).

> **Jellyfin version compatibility.** Portalito **0.3.x requires Jellyfin 12** — it is built for .NET 10 and
> will **not load** on older servers (it shows as *NotSupported*). If you are still on **Jellyfin 10.11**, stay
> on Portalito **0.2.0.1** and do **not** move to 0.3.x until you have upgraded Jellyfin to 12. Jellyfin's plugin
> catalog hides 0.3.x from 10.11 servers automatically, so a normal **Update** will not offer it and you will not
> be prompted — the only ways to break this are installing the zip by hand or upgrading Jellyfin to 12 without
> then updating the plugin. Upgrade order on the server: **Jellyfin 10.11 → 12 first, then update Portalito to 0.3.x.**

| Portalito | Jellyfin | Runtime |
| --- | --- | --- |
| 0.3.x | 12.x | .NET 10 |
| 0.2.0.1 and earlier | 10.11.x | .NET 9 |

## Install

### From the plugin repository (recommended)

1. In Jellyfin: **Dashboard → Plugins → Repositories → +**.
2. Add this repository's raw manifest URL:
   `https://raw.githubusercontent.com/jaheaga/portalito/main/manifest.json`
3. **Catalog** tab → find **Portalito** → **Install**.
4. Restart Jellyfin when prompted.

### Manual

Download the release zip, extract `Jellyfin.Plugin.Portalito.dll` and `meta.json` into a
`plugins/Portalito/` folder under your Jellyfin data directory, and restart.

## Configure

Open **Dashboard → Plugins → Portalito** and fill in your values. The essentials:

- **3DES key (hex)** — the portal's request-body cipher key.
- **Hosts** — one or more API hosts (comma-separated).
- **App id**, **APK version** — the client identity your portal expects.
- **Device serial** — leave blank to let the plugin provision a device (with the snToken salt set), or
  enter a known one.
- **Account** / anonymous activation — how you log in.

Then, under the **Advanced** sections, the protocol details your portal uses:

- **Portal protocol** — portal code, API base path, `apkVer`/`spkgVer`, User-Agents, the login
  password salt, the live column code and the all-channels column id, and your catalog list
  (`code:Label` pairs).
- **CDN Content-Auth signing** — the signing method name and salt. The signer is ordinary MD5 by
  default; if your portal uses a non-standard MD5, you can supply the round-1 schedule and K
  overrides. **No reverse-engineered constant is baked into this plugin** — unconfigured, it is plain
  RFC-1321 MD5.
- **TMDB API key** (optional).
- **Destacado rows from TMDB** (optional, needs the TMDB key): build the "Destacado" section from TMDB
  lists — trending, popular, upcoming, airing today, top rated, or a *discover* query by country/language/genre.
  **It comes pre-filled with 17 default rows** (Tendencias, Estrenos en cine, Próximamente, Películas/Series
  populares, the series of Netflix, Apple TV+, Disney+, HBO, Prime Video and Paramount+, En emisión hoy, Anime del
  momento, Películas de anime, Series coreanas, Películas/Series mejor valoradas), so they appear as soon as the TMDB key is set. Rows are `;`-separated, each
  `Label | source | key=value ...`, for example:

  ```
  Tendencias | trending | window=week; Anime del momento | discover-tv | lang=ja genre=16;
  Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20
  ```

  Each TMDB title is searched for in your portal and **only titles the portal has are listed**, so every item
  plays. Sources: `trending`, `popular-movies`, `popular-tv`, `top-movies`, `top-tv`, `upcoming`, `now-playing`,
  `airing-today`, `on-air`, `discover-movies`, `discover-tv`. Discover rows can also pick a platform's own series
  (`network=netflix`) or what streams on it in your country (`provider=netflix region=CO`). Clear it to use the portal's own rows instead.

Press **Save**, then **Save and test connection** — it walks activation, login and a catalog fetch and
reports exactly where it stops.

**Filling it faster:** the config page has an **Import / export configuration** box at the top. Paste a
`.env` (`PORTALITO_*=value` lines) or a JSON object and press **Import into form** to fill every field
at once, then review and **Save**. **Export current values** dumps the current settings back out so you
can copy them to another server. Nothing is saved until you press Save, and the import runs entirely in
your browser — no values are sent anywhere.

## Documentation

- [docs/CONFIGURATION.md](docs/CONFIGURATION.md) — every setting, the connection test, troubleshooting
- [docs/DESTACADO.md](docs/DESTACADO.md) — building Destacado rows from TMDB lists
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — how the plugin works inside
- [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) — building, testing, the no-secrets rule, conventions
- [docs/RELEASING.md](docs/RELEASING.md) — cutting a release and installing it
- [CHANGELOG.md](CHANGELOG.md)

## Build from source

```sh
dotnet build src/Jellyfin.Plugin.Portalito -c Release
dotnet test  Jellyfin.Plugin.Portalito.sln -c Release
python3 packaging/package.py        # -> artifacts/Portalito_<version>.zip (+ its md5)
```

`scripts/scrub-check.sh` guards the tree against service-specific or private tokens; it also runs as an
xUnit test (`ScrubGuardTests`) and in CI.

## License

[MIT](LICENSE) © 2026 Jaime Aguilar.
