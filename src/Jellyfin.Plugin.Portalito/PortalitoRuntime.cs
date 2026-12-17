using System.Security.Cryptography;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Portal;
using Jellyfin.Plugin.Portalito.Proxy;
using Jellyfin.Plugin.Portalito.Xtream;

namespace Jellyfin.Plugin.Portalito;

/// <summary>The live object graph for the current plugin configuration.</summary>
public sealed record PortalitoServices(
    PortalClient Portal,
    ProxyUrlSigner Signer,
    PortalitoProxyService Proxy,
    CatalogBrowser Catalogs,
    Metadata.TmdbClient? Tmdb = null,
    TimeZoneInfo? EpgTimeZone = null,
    string? EpgTimeZoneProblem = null,
    DiscoveryBrowser? Discovery = null,
    string? ChannelImageUrl = null,
    XtreamCatalog? Xtream = null,
    Configuration.PlaybackSourceMode PlaybackSource = Configuration.PlaybackSourceMode.PortalOnly,
    bool ShowIptvLiveTab = false,
    IReadOnlyList<PortalClient>? LiveDevices = null);

public interface IPortalitoServicesProvider
{
    /// <summary>Returns the services for the current configuration; throws <see cref="PortalException"/> if it is incomplete.</summary>
    PortalitoServices Get();

    /// <summary>
    /// A short value that changes every time the configuration changes (and on every Jellyfin start). The channel hands it
    /// to Jellyfin as its cache key, so a saved setting shows up in the next listing instead of after Jellyfin's 3-hour
    /// channel cache expires. Never throws.
    /// </summary>
    string CacheStamp() => string.Empty;
}

/// <summary>
/// Builds <see cref="PortalitoServices"/> from the plugin configuration and rebuilds them when the configuration changes, so
/// saving the config page takes effect without restarting Jellyfin. Also mints the proxy signing secret on first use.
/// </summary>
public sealed class PortalitoRuntime : IPortalitoServicesProvider
{
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly Action _saveConfig;
    private readonly TimeProvider _clock;
    private readonly Func<string>? _localBaseUrl;
    private readonly Microsoft.Extensions.Logging.ILogger? _liveLogger;
    private readonly object _gate = new();
    // Every configuration write from a background callback (a device serial, discovery seeds) and from Get: several clients
    // may register devices at once (the connection test signs every extra device in together), and two saves writing the
    // plugin's XML at the same time can fail or tear it.
    private readonly object _saveGate = new();

    // Created once and shared by every rebuild: none of them depends on the configuration (the portal's one only on
    // the TLS switch, so there are at most two). Rebuilding them on every config save leaked a connection pool per
    // save, and disposing the old ones instead would cut off a VOD stream still reading through them.
    // ConnectTimeout (the reference client measured cold channels waiting ~13s on a dead CDN address) bounds just the TCP/TLS
    // handshake, so a dead CDN fails fast and the live proxy fails over. Timeout is infinite, not a fixed duration:
    // this client streams whole VOD files (900MB+, easily minutes to transfer) through OpenVodAsync, and
    // HttpClient.Timeout bounds the ENTIRE request INCLUDING body-read time even with ResponseHeadersRead -- a fixed
    // 30s value here silently aborted every VOD stream partway through (reported live, 2026-09-21, "stops" at
    // inconsistent points typically under ~6 minutes). Real cancellation comes from the ASP.NET request's own token
    // (ffmpeg's connection via RequestAborted), and the live playlist has its own per-request timeout.
    // PooledConnectionLifetime: a long-lived pooled connection otherwise keeps a CDN's old DNS answer forever.
    private readonly HttpClient _upstream = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(4), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _tmdbHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    // Live segment numbers outlive a proxy rebuild (a settings change): players keep following the same numbers.
    private readonly Proxy.LiveSequencers _liveSequencers = new();

    // The Xtream player_api.php calls (not the streams themselves -- those go through the proxy's _upstream). The full
    // VOD list is large, so the timeout is generous.
    private readonly HttpClient _xtreamHttp = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly Dictionary<bool, HttpClient> _portalHttp = new();

    private readonly string _stampNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private string? _fingerprint;
    private PortalitoServices? _current;

    // The parts rebuilt only when their own settings change (see Build): a new portal client means a new login -- with an
    // account that signs out whatever else holds it -- and a new proxy drops the live/VOD sessions of whatever is playing,
    // so a TMDB key or a Destacado row must not cause either.
    private Core? _core;
    private int _coreLiveExtraDevices;
    private string? _coreFingerprint;
    private string? _coreDeviceSn;
    private volatile string? _selfProvisionedSn;
    private (string Key, Metadata.TmdbClient? Client)? _tmdb;
    private (string Key, XtreamCatalog? Client)? _xtream;
    private (string Catalogs, CatalogBrowser Browser)? _catalogs;
    private string? _stampFingerprint;
    private long _stampGeneration;

    /// <summary>Where the TMDB client's answers are kept across restarts (<see cref="Metadata.TmdbClient.SaveCache"/>); null: memory only.</summary>
    public static string? TmdbCachePath { get; set; }

    /// <param name="localBaseUrl">
    /// This server's own address as ffmpeg (running on it) reaches it, used when the proxy base URL is left empty.
    /// Jellyfin knows its port, HTTPS setting and base path; a hand-typed default doesn't.
    /// </param>
    /// <param name="liveLogger">Where the live identity pool logs which channel plays on which identity; null: nowhere.</param>
    public PortalitoRuntime(Func<PluginConfiguration> getConfig, Action saveConfig, TimeProvider clock, Func<string>? localBaseUrl = null, Microsoft.Extensions.Logging.ILogger? liveLogger = null)
    {
        _liveLogger = liveLogger;
        _getConfig = getConfig;
        _saveConfig = saveConfig;
        _clock = clock;
        _localBaseUrl = localBaseUrl;
    }

    public PortalitoServices Get()
    {
        lock (_gate)
        {
            var config = _getConfig();
            if (string.IsNullOrEmpty(config.ProxySigningSecret))
            {
                lock (_saveGate)
                {
                    config.ProxySigningSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    _saveConfig();
                }
            }

            var fingerprint = Fingerprint(config);
            if (_current is null || fingerprint != _fingerprint)
            {
                _current = null;
                _current = Build(config);
                _fingerprint = fingerprint;
            }

            return _current;
        }
    }

    // Not a hash of the configuration: on a cache hit Jellyfin doesn't ask the channel at all and serves the items it last
    // stored under that folder, so a key that came back to an earlier value (config A -> B -> A within 3 hours) would
    // reuse A's old cache file and show B's listing (measured 2026-09-30). A change counter never repeats; the per-start
    // nonce keeps a restarted counter from colliding with the previous process's files.
    public string CacheStamp()
    {
        lock (_gate)
        {
            var fingerprint = StampFingerprint(_getConfig());
            if (fingerprint != _stampFingerprint)
            {
                _stampFingerprint = fingerprint;
                _stampGeneration++;
            }

            return _stampNonce + _stampGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private PortalitoServices Build(PluginConfiguration config)
    {
        // The serial the current client provisioned and saved itself is not a new device: rebuilding for it threw away
        // the session that client had just made.
        var coreFingerprint = CoreFingerprint(config);
        var deviceChanged = config.DeviceSn != _coreDeviceSn && config.DeviceSn != _selfProvisionedSn;
        if (_core is null || coreFingerprint != _coreFingerprint || deviceChanged)
        {
            _core = BuildCore(config);
            _coreFingerprint = coreFingerprint;
            _selfProvisionedSn = null;
        }
        else if (LiveDeviceCount(config) != _coreLiveExtraDevices)
        {
            // Only the number of live devices changed. Between two non-zero counts the pool is resized in place, so the
            // proxy and every session playing stay; to or from 0 (no pool at all) the proxy is rebuilt around the same main
            // client -- a new main client would sign in again, and with an account sign out whatever else uses it.
            _core = _core.Pool is { } pool && LiveDeviceCount(config) > 0
                ? ResizeLiveDevices(_core, pool, config)
                : WithLiveDevices(_core, config);
        }

        _coreLiveExtraDevices = LiveDeviceCount(config);
        _coreDeviceSn = config.DeviceSn;
        var (portal, signer, proxy, liveDevices) = (_core.Portal, _core.Signer, _core.Proxy, _core.LiveDevices);

        if (_catalogs is not { } catalogs || catalogs.Catalogs != config.Catalogs)
        {
            _catalogs = catalogs = (config.Catalogs, new CatalogBrowser(_clock, CatalogBrowser.ParseCatalogs(config.Catalogs)));
        }

        // Optional: without a key the TMDB fallback is simply off. Kept across other changes, with its caches.
        var key = config.TmdbApiKey?.Trim() ?? string.Empty;
        if (_tmdb is not { } tmdbEntry || tmdbEntry.Key != key)
        {
            _tmdb = tmdbEntry = (key, key.Length == 0 ? null : new Metadata.TmdbClient(new Metadata.HttpTmdbTransport(_tmdbHttp), key, _clock));
            if (tmdbEntry.Client is { } created && TmdbCachePath is { } cachePath)
            {
                created.LoadCache(cachePath);
            }
        }

        var tmdb = tmdbEntry.Client;

        // Optional secondary source: built only when all three Xtream fields are set; otherwise off. Kept across other
        // changes. Its own HttpClient is shared (not rebuilt), like TMDB's.
        var xtreamOptions = XtreamOptions.FromConfiguration(config);
        var xtreamKey = xtreamOptions.IsConfigured ? $"{xtreamOptions.BaseUrl}\u001f{xtreamOptions.Username}\u001f{xtreamOptions.Password}" : string.Empty;
        if (_xtream is not { } xtreamEntry || xtreamEntry.Key != xtreamKey)
        {
            _xtream = xtreamEntry = (xtreamKey, xtreamKey.Length == 0 ? null : new XtreamCatalog(new XtreamClient(_xtreamHttp, xtreamOptions), _clock));
        }

        var xtream = xtreamEntry.Client;
        var epgZone = Live.EpgMapper.ResolveZone(config.EpgTimeZone, out var epgZoneProblem);

        // TMDB-driven "Destacado" rows: only with a TMDB key and at least one valid configured row.
        var featuredRows = DiscoveryBrowser.ParseRows(config.FeaturedRows);
        var discovery = tmdb is not null && featuredRows.Count > 0 ? new DiscoveryBrowser(tmdb, _clock, featuredRows) : null;
        var channelImage = Uri.TryCreate(config.ChannelImageUrl.Trim(), UriKind.Absolute, out var image) && image.Scheme is "http" or "https"
            ? image.ToString()
            : null;
        // The "TV IPTV" live tab only makes sense when the IPTV source is configured; the flag is ignored otherwise.
        var showIptvLiveTab = xtream is not null && config.ShowIptvLiveTab;
        return new PortalitoServices(portal, signer, proxy, catalogs.Browser, tmdb, epgZone, epgZoneProblem, discovery, channelImage, xtream, config.PlaybackSourceMode(), showIptvLiveTab, liveDevices);
    }

    private Core BuildCore(PluginConfiguration config)
    {
        var options = PortalOptions.FromConfiguration(config);
        if (!_portalHttp.TryGetValue(config.SkipPortalTlsVerification, out var portalHttp))
        {
            portalHttp = HttpPortalTransport.CreateHttpClient(config.SkipPortalTlsVerification);
            _portalHttp[config.SkipPortalTlsVerification] = portalHttp;
        }

        var transport = new HttpPortalTransport(portalHttp, options);
        var slbDiscovery = options.DiscoveryEnabled
            ? new SlbDiscovery(portalHttp, options, seeds =>
            {
                // A discovery turned up fresher bootstrap seeds: record them so a later restart can still reach the
                // discovery service after the configured Hosts are retired. Into the current configuration (see the
                // device-serial note below); kept out of the fingerprint, so this write never rebuilds the runtime.
                lock (_saveGate)
                {
                    _getConfig().DiscoveredSeeds = string.Join(',', seeds);
                    _saveConfig();
                }
            })
            : null;
        var portal = new PortalClient(options, transport, provisionedSn =>
        {
            // A fresh free-tier device was registered: persist its serial so later activations reuse it. Into the current
            // configuration, not the one this client was built from: Jellyfin swaps the instance on every save, and a
            // serial written to a replaced one was lost (so every re-authentication provisioned yet another device).
            lock (_saveGate)
            {
                _selfProvisionedSn = provisionedSn;
                _getConfig().DeviceSn = provisionedSn;
                _saveConfig();
            }
        },
        _clock,
        slbDiscovery);
        var signer = new ProxyUrlSigner(config.ProxySigningSecret, ProxyBaseUrl(config), _clock);
        var contentAuth = BuildContentAuthSigner(config);
        return WithLiveDevices(new Core(portal, signer, null!, Array.Empty<PortalClient>(), null, options, transport, slbDiscovery, contentAuth), config);
    }

    private Core ResizeLiveDevices(Core core, LiveIdentityPool pool, PluginConfiguration config)
    {
        var liveDevices = BuildLiveDevices(config, core.Options, core.Transport, core.Discovery, core.LiveDevices);
        pool.Resize(new IStreamResolver[] { core.Portal }.Concat(liveDevices).ToList());
        return core with { LiveDevices = liveDevices };
    }

    /// <summary><paramref name="core"/> with the configured extra live devices, their pool and a proxy using them.</summary>
    private Core WithLiveDevices(Core core, PluginConfiguration config)
    {
        var liveDevices = BuildLiveDevices(config, core.Options, core.Transport, core.Discovery, core.LiveDevices);
        var pool = liveDevices.Count == 0 ? null : new LiveIdentityPool(new IStreamResolver[] { core.Portal }.Concat(liveDevices).ToList(), _liveLogger);
        var options = core.Options;
        var proxy = new PortalitoProxyService(_upstream, core.Portal, core.Signer, core.ContentAuth, new ProxyIdentity(options.AppId, options.ApkVersion, options.CdnUserAgent), _clock, _liveSequencers, pool, _liveLogger);
        return core with { Proxy = proxy, LiveDevices = liveDevices, Pool = pool };
    }

    /// <summary>The parts rebuilt only when their own settings change (see <see cref="Build"/>), and what they were built from.</summary>
    private sealed record Core(
        PortalClient Portal,
        ProxyUrlSigner Signer,
        PortalitoProxyService Proxy,
        IReadOnlyList<PortalClient> LiveDevices,
        LiveIdentityPool? Pool,
        PortalOptions Options,
        IPortalTransport Transport,
        IHostDiscovery? Discovery,
        IContentAuthSigner ContentAuth);

    /// <summary>The most extra live devices honoured, whatever the setting says: each is a device registered with the portal.</summary>
    public const int MaxLiveExtraDevices = 12;

    /// <summary>
    /// The extra free-tier devices live TV plays on (<see cref="PluginConfiguration.LiveExtraDevices"/>): the main options
    /// without the account, each with its own serial from <see cref="PluginConfiguration.LiveDeviceSerials"/>. A device with
    /// no serial yet registers itself on first use and the serial is saved in its slot, so a restart reuses it.
    /// </summary>
    private List<PortalClient> BuildLiveDevices(PluginConfiguration config, PortalOptions options, IPortalTransport transport, IHostDiscovery? discovery, IReadOnlyList<PortalClient> previous)
    {
        var count = LiveDeviceCount(config);
        var serials = SplitSerials(config.LiveDeviceSerials);
        var devices = new List<PortalClient>(count);
        for (var i = 0; i < count; i++)
        {
            // A slot that already has a client keeps it (with its session, and a registration in progress): a second
            // client for the slot could register a second device and lose one serial.
            if (i < previous.Count)
            {
                devices.Add(previous[i]);
                continue;
            }

            var slot = i;
            var deviceOptions = options with
            {
                // A device of its own: the main device's optional ids would make every extra one look like it.
                DeviceSn = slot < serials.Count ? serials[slot] : string.Empty,
                DeviceDrmId = string.Empty,
                DeviceToken = string.Empty,
                DeviceReserve1 = string.Empty,
                AccountEmail = string.Empty,
                AccountPassword = string.Empty,
            };
            PortalClient? device = null;
            device = new PortalClient(
                deviceOptions,
                transport,
                provisionedSn =>
                {
                    // Into the current configuration (see the main device's note above). Not part of any fingerprint, so
                    // this save never rebuilds the runtime. Only while this client is still the slot's: one discarded by a
                    // rebuild mid-registration must not overwrite the serial its successor saved.
                    lock (_saveGate)
                    {
                        if (_core is not { } core || slot >= core.LiveDevices.Count || !ReferenceEquals(core.LiveDevices[slot], device))
                        {
                            return;
                        }

                        var current = _getConfig();
                        var saved = SplitSerials(current.LiveDeviceSerials);
                        while (saved.Count <= slot)
                        {
                            saved.Add(string.Empty);
                        }

                        saved[slot] = provisionedSn;
                        current.LiveDeviceSerials = string.Join(',', saved);
                        _saveConfig();
                    }
                },
                _clock,
                discovery);
            devices.Add(device);
        }

        return devices;
    }

    private static int LiveDeviceCount(PluginConfiguration config) => Math.Clamp(config.LiveExtraDevices, 0, MaxLiveExtraDevices);

    private static List<string> SplitSerials(string serials)
        => serials.Trim().Length == 0 ? new List<string>() : serials.Split(',', StringSplitOptions.TrimEntries).ToList();

    /// <summary>The settings the portal client, the URL signer and the proxy are built from (the device serial is compared apart).</summary>
    private static string CoreFingerprint(PluginConfiguration c)
        => string.Join(
            '\u001f',
            c.TripleDesKeyHex,
            c.Hosts,
            c.AppId,
            c.ApkVersion,
            c.DeviceDrmId,
            c.DeviceToken,
            c.DeviceReserve1,
            c.SnTokenSalt,
            c.SkipPortalTlsVerification,
            c.ProxyBaseUrl,
            c.AccountEmail,
            c.AccountPassword,
            c.ProxySigningSecret,
            c.ContentAuthMethod,
            c.ContentAuthSaltHex,
            c.ContentAuthMd5Schedule,
            c.ContentAuthMd5KOverrides,
            c.PortalCode,
            c.ApiBasePath,
            c.PortalApkVer,
            c.PortalSpkgVer,
            c.RequestSignSecret,
            c.DiscoveryAesKey,
            c.DiscoveryPath,
            c.DiscoveryService,
            c.PersistDiscoveredSeeds,
            c.DiscoverySeedService,
            c.PortalUserAgent,
            c.CdnUserAgent,
            c.LoginPasswordSalt,
            c.LiveColumnCode,
            c.AllChannelsColumnId);

    /// <summary>Builds the CDN Content-Auth signer from config: signing method, salt bytes, and any non-standard MD5 deviation.</summary>
    private static IContentAuthSigner BuildContentAuthSigner(PluginConfiguration config)
    {
        var salt = string.IsNullOrWhiteSpace(config.ContentAuthSaltHex)
            ? Array.Empty<byte>()
            : ParseHex(config.ContentAuthSaltHex.Trim(), nameof(config.ContentAuthSaltHex));

        int[]? schedule = null;
        if (!string.IsNullOrWhiteSpace(config.ContentAuthMd5Schedule))
        {
            schedule = config.ContentAuthMd5Schedule
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out var n) ? n : throw new PortalException($"Content-Auth MD5 schedule has a non-number: '{s}'."))
                .ToArray();
        }

        Dictionary<int, uint>? overrides = null;
        if (!string.IsNullOrWhiteSpace(config.ContentAuthMd5KOverrides))
        {
            overrides = new Dictionary<int, uint>();
            foreach (var pair in config.ContentAuthMd5KOverrides.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[0], out var index)
                    || !uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    throw new PortalException($"Content-Auth MD5 override must be 'index:hex', got '{pair}'.");
                }

                overrides[index] = value;
            }
        }

        try
        {
            return new ConfigurableContentAuthSigner(config.ContentAuthMethod?.Trim() ?? string.Empty, salt, schedule, overrides);
        }
        catch (ArgumentException ex)
        {
            throw new PortalException($"Content-Auth signing config is invalid: {ex.Message}");
        }
    }

    private static byte[] ParseHex(string hex, string field)
    {
        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            throw new PortalException($"{field} must be hex, got '{hex}'.");
        }
    }

    /// <summary>The configured proxy base URL, or this server's own when it's left empty; either way a real http(s) URL.</summary>
    private string ProxyBaseUrl(PluginConfiguration config)
    {
        var configured = config.ProxyBaseUrl?.Trim();
        var url = string.IsNullOrEmpty(configured)
            ? _localBaseUrl?.Invoke() ?? throw new PortalException("The proxy base URL is empty and this server's own address isn't known; set it on the config page.")
            : configured;

        // Checked here: a typo (no scheme, a stray space) otherwise only showed up as ffmpeg failing every stream.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new PortalException($"The proxy base URL '{url}' isn't an http(s) address like http://127.0.0.1:8096.");
        }

        return url;
    }

    // The listing stamp covers everything Fingerprint does, plus settings that change the channel's listing but not its
    // portal services -- those must relist at once when saved, without rebuilding the client (which Fingerprint drives).
    // TitleNames is one: deliberately absent from Fingerprint (no client rebuild), it would otherwise only reach the
    // channel on the 3 h cache expiry or the daily DataVersion rollover (the 2026-12-07 note).
    private static string StampFingerprint(PluginConfiguration c)
        => Fingerprint(c) + '\u001f' + c.TitleNames;

    private static string Fingerprint(PluginConfiguration c)
        => string.Join(
            '\u001f',
            c.TripleDesKeyHex,
            c.Hosts,
            c.AppId,
            c.ApkVersion,
            c.DeviceSn,
            c.DeviceDrmId,
            c.DeviceToken,
            c.DeviceReserve1,
            c.SnTokenSalt,
            c.SkipPortalTlsVerification,
            c.ProxyBaseUrl,
            c.AccountEmail,
            c.AccountPassword,

            // Without it here, saving a key on the config page wouldn't take effect until a restart (the 2026-09-22 bug).
            c.TmdbApiKey,
            c.FeaturedRows,
            c.SortFeaturedByRating,
            c.ChannelImageUrl,
            c.EpgTimeZone,
            c.ProxySigningSecret,
            c.ContentAuthMethod,
            c.ContentAuthSaltHex,
            c.ContentAuthMd5Schedule,
            c.ContentAuthMd5KOverrides,
            c.PortalCode,
            c.ApiBasePath,
            c.PortalApkVer,
            c.PortalSpkgVer,
            c.RequestSignSecret,
            c.DiscoveryAesKey,
            c.DiscoveryPath,
            c.DiscoveryService,
            c.PersistDiscoveredSeeds,
            c.DiscoverySeedService,
            c.PortalUserAgent,
            c.CdnUserAgent,
            c.LoginPasswordSalt,
            c.LiveColumnCode,
            c.AllChannelsColumnId,
            c.LiveExtraDevices,
            c.Catalogs,
            c.XtreamBaseUrl,
            c.XtreamUsername,
            c.XtreamPassword,
            c.PlaybackSource,
            c.ShowIptvLiveTab);
}
