using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Crypto;
using Jellyfin.Plugin.Portalito.Proxy;

namespace Jellyfin.Plugin.Portalito.Portal;

/// <summary>
/// The portal client (port of the relevant parts of reference/the reference client): encrypted request bodies, host
/// failover, anonymous device activation or account login, and one automatic re-auth when the portal declares the
/// session dead.
/// </summary>
public sealed partial class PortalClient : IStreamResolver
{
    // aaa100027 / aaa100028: session dead. aaa100083: account logged in elsewhere -- for the device tier,
    // re-activating is harmless and is what unsticks it (with a real account it is not retried, see ReauthAsync).
    private static readonly string[] SessionErrorCodes = { "aaa100027", "aaa100028", "aaa100083" };

    /// <summary>
    /// Whether <paramref name="ex"/> says this client's identity can't play right now, as opposed to a fault of what was
    /// asked for or of the network (a transport error: the same identity may well work on the next try).
    /// </summary>
    public static bool IsIdentityError(Exception ex) => IdentityFailurePause(ex) is not null;

    /// <summary>
    /// How long to leave an identity out after <paramref name="ex"/>, or <c>null</c> when it is not the identity's fault:
    /// <list type="bullet">
    /// <item>10 min when its session is dead or taken over (<c>aaa100027/28/83</c>), or it can't be provisioned at all;</item>
    /// <item>1 min when the portal answered its sign-in with any other error (a refusal, or the portal itself hiccuping).</item>
    /// </list>
    /// </summary>
    public static TimeSpan? IdentityFailurePause(Exception ex)
    {
        if (ex is not PortalException || ex is LiveChannelException or LiveIdentityLostException)
        {
            return null;
        }

        var portalError = ex.Message.Contains("portal error ", StringComparison.Ordinal);
        if ((portalError && SessionErrorCodes.Any(code => ex.Message.Contains(code, StringComparison.Ordinal)))
            || ex.Message.StartsWith(ProvisionNoSerial, StringComparison.Ordinal))
        {
            return LastingIdentityPause;
        }

        return portalError && NoReauthPaths.Any(path => ex.Message.StartsWith(path + " failed", StringComparison.Ordinal))
            ? BriefIdentityPause
            : null;
    }

    private static readonly TimeSpan LastingIdentityPause = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BriefIdentityPause = TimeSpan.FromMinutes(1);

    private const string ProvisionNoSerial = "The portal issued an snToken but no device serial";

    // Paths that establish or close a session: re-authing on these makes no sense.
    private static readonly string[] NoReauthPaths = { "v8/active", "v8/login", "v5/loginOut", "v3/snToken" };

    // Replaced (never mutated) once a provisioned serial is known, so a later re-activation takes the fast path with it
    // instead of registering yet another device.
    private volatile PortalOptions _options;
    private readonly IPortalTransport _transport;
    private readonly PortalCipher _cipher;
    // Replaced, never mutated: requests enumerate it without the auth lock while a re-provisioning may swap in a new serial.
    private volatile JsonObject _device;
    private readonly TimeProvider _clock;

    // Until when an "aaa100083" (account signed in elsewhere) is accepted as final instead of logging back in.
    private DateTimeOffset? _takeoverBlockedUntil;
    private readonly Action<string>? _onDeviceProvisioned;
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private volatile PortalSession? _session;
    private volatile string? _preferredHost;

    // SLB host discovery (optional): the live hosts resolved from the seed Hosts, and a cooldown so a failed
    // resolve (or a total host failure) falls back to the seeds without re-attempting on every call. The cooldown is
    // kept as UTC ticks so the lock-free fast-path read is atomic (a DateTimeOffset struct could tear).
    private readonly IHostDiscovery? _discovery;
    private readonly SemaphoreSlim _discoveryLock = new(1, 1);
    private volatile IReadOnlyList<string>? _discoveredHosts;
    private long _discoveryRetryAfterTicks;
    private static readonly TimeSpan DiscoveryRetryCooldown = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long the VOD CDN route from get_slb is reused across titles. It is the same for every title (only play_vod's
    /// media code and license are per title), so caching it makes resolving a title one portal call instead of two.
    /// </summary>
    internal static readonly TimeSpan VodRouteTtl = TimeSpan.FromMinutes(5);

    // A route is dropped this long before the expiry its auth URL carries, so a title resolved now never gets one about to lapse.
    private static readonly TimeSpan VodRouteExpiryMargin = TimeSpan.FromMinutes(10);

    // The cached VOD route (cfl host + auth URL) and when it stops being reused; replaced whole, never mutated.
    private volatile VodRoute? _vodRoute;

    private sealed record VodRoute(string Host, string Url, DateTimeOffset Until);

    /// <param name="onDeviceProvisioned">
    /// Called with the device serial when a fresh free-tier device is provisioned (see <see cref="ProvisionDeviceAsync"/>),
    /// so the host can persist it into configuration and later activations use the fast path. Optional.
    /// </param>
    /// <param name="clock">Time source for the account-takeover cooldown; the system clock when not given.</param>
    /// <param name="discovery">Optional SLB host discovery; when given and enabled, the resolved hosts are tried before the seeds.</param>
    public PortalClient(PortalOptions options, IPortalTransport transport, Action<string>? onDeviceProvisioned = null, TimeProvider? clock = null, IHostDiscovery? discovery = null)
    {
        options.Validate();
        _options = options;
        _transport = transport;
        _cipher = new PortalCipher(options.TripleDesKeyHex);
        _device = BuildDeviceFields(options);
        _onDeviceProvisioned = onDeviceProvisioned;
        _clock = clock ?? TimeProvider.System;
        _discovery = discovery;
    }

    /// <summary>
    /// How long an account signed in elsewhere is left alone before the plugin logs back in (once; each takeover restarts
    /// it). Refusing forever, as before, left a plugin with an account dead until Jellyfin restarted after the owner opened
    /// the portal's own app a single time; logging straight back in would bounce the session between the two devices.
    /// </summary>
    public static readonly TimeSpan AccountTakeoverCooldown = TimeSpan.FromMinutes(10);

    /// <summary>Gets a value indicating whether this client logs in with an account (live TV) rather than as an anonymous device.</summary>
    public bool HasAccount => _options.HasAccount;

    /// <summary>Gets the current session, or <c>null</c> before the first activation.</summary>
    public PortalSession? Session => _session;

    // ---- transport ----

    /// <summary>Calls a portal endpoint, activating first if there is no session and re-authing once on a dead session.</summary>
    public async Task<PortalResponse> CallAsync(
        string path,
        JsonObject? bean = null,
        bool baseFields = true,
        CancellationToken cancellationToken = default)
    {
        var managesSession = NoReauthPaths.Any(p => path.StartsWith(p, StringComparison.Ordinal));

        if (!managesSession && _session is null)
        {
            await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        }

        var sessionUsed = _session;
        var response = await CallOnceAsync(path, bean, baseFields, sessionUsed, cancellationToken).ConfigureAwait(false);

        if (!managesSession
            && response.ErrorCode is not null
            && Array.IndexOf(SessionErrorCodes, response.ErrorCode) >= 0
            && await ReauthAsync(sessionUsed, response.ErrorCode, cancellationToken).ConfigureAwait(false))
        {
            response = await CallOnceAsync(path, bean, baseFields, _session, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private async Task<PortalResponse> CallOnceAsync(
        string path,
        JsonObject? bean,
        bool baseFields,
        PortalSession? session,
        CancellationToken cancellationToken,
        JsonObject? deviceOverride = null)
    {
        PortalMeter.Add(PortalMeter.Api, path);
        var body = new JsonObject();
        if (baseFields)
        {
            body["portalCode"] = _options.Portal;
            body["userId"] = session?.UserId ?? string.Empty;
            body["userToken"] = session?.UserToken ?? string.Empty;
        }

        if (bean is not null)
        {
            foreach (var (key, value) in bean)
            {
                body[key] = value?.DeepClone();
            }
        }

        // Device fields go last so they win over same-named bean fields, as in the reference.
        foreach (var (key, value) in _device)
        {
            body[key] = value?.DeepClone();
        }

        // Provisioning overrides specific device fields (e.g. a blank/derived sn) for one call.
        if (deviceOverride is not null)
        {
            foreach (var (key, value) in deviceOverride)
            {
                body[key] = value?.DeepClone();
            }
        }

        var wire = _cipher.Encrypt(body.ToJsonString());

        await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false);

        string? lastError = null;
        foreach (var host in HostOrder())
        {
            try
            {
                var text = await _transport.PostAsync(host, path, wire, cancellationToken).ConfigureAwait(false);
                var response = ParseResponse(path, text);
                _preferredHost = host;
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        // Every host failed: drop the discovered set so the next call re-resolves (the hosts may have rotated), but hold
        // off for the cooldown so a sustained outage doesn't pay a fresh discovery round-trip on every single call.
        _discoveredHosts = null;
        _preferredHost = null;
        Volatile.Write(ref _discoveryRetryAfterTicks, (_clock.GetUtcNow() + DiscoveryRetryCooldown).UtcTicks);
        return new PortalResponse(path, null, TransportError: lastError ?? "no portal hosts");
    }

    /// <summary>Resolves the live hosts once (when discovery is enabled), with a short cooldown after a failed resolve.</summary>
    private async Task EnsureDiscoveredAsync(CancellationToken cancellationToken)
    {
        if (_discovery is null || _discoveredHosts is { Count: > 0 } || _clock.GetUtcNow().UtcTicks < Volatile.Read(ref _discoveryRetryAfterTicks))
        {
            return;
        }

        await _discoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_discoveredHosts is { Count: > 0 } || _clock.GetUtcNow().UtcTicks < Volatile.Read(ref _discoveryRetryAfterTicks))
            {
                return;
            }

            var hosts = await _discovery.ResolvePortalHostsAsync(cancellationToken).ConfigureAwait(false);
            if (hosts.Count > 0)
            {
                _discoveredHosts = hosts;
            }
            else
            {
                Volatile.Write(ref _discoveryRetryAfterTicks, (_clock.GetUtcNow() + DiscoveryRetryCooldown).UtcTicks);
            }
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    private PortalResponse ParseResponse(string path, string text)
    {
        if (JsonNode.Parse(text) is not JsonObject envelope)
        {
            throw new PortalException("portal response is not a JSON object");
        }

        var returnCode = ReadScalar(envelope["returnCode"]);
        if (returnCode is not null && returnCode != "0")
        {
            return new PortalResponse(path, null, returnCode, ReadScalar(envelope["errorMessage"]));
        }

        if (envelope["data"] is JsonValue value
            && value.TryGetValue<string>(out var blob)
            && blob.Length > 0)
        {
            if (JsonNode.Parse(_cipher.Decrypt(blob)) is not JsonObject payload)
            {
                throw new PortalException("decrypted portal payload is not a JSON object");
            }

            return new PortalResponse(path, payload);
        }

        return new PortalResponse(path, envelope);
    }

    private static string? ReadScalar(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var s))
        {
            return s;
        }

        // The number's own JSON text: going through double lost digits of long ids and printed large ones as "1E+16".
        return value.GetValueKind() == JsonValueKind.Number ? value.ToJsonString() : null;
    }

    private IEnumerable<string> HostOrder()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var preferred = _preferredHost;
        if (preferred is not null && seen.Add(preferred))
        {
            yield return preferred;
        }

        // Discovered (live) hosts come before the configured seeds; when discovery is off this is null.
        foreach (var host in _discoveredHosts ?? Array.Empty<string>())
        {
            if (seen.Add(host))
            {
                yield return host;
            }
        }

        foreach (var host in _options.Hosts)
        {
            if (seen.Add(host))
            {
                yield return host;
            }
        }
    }

    private static JsonObject BuildDeviceFields(PortalOptions o) => new()
    {
        ["loginType"] = "2",
        ["appLanguage"] = "en",
        ["apkVersion"] = o.ApkVersion,
        ["sysVersion"] = o.SpkgVer,
        ["appId"] = o.AppId,
        ["hardwareInfo"] = "ranchu",
        ["model"] = "sdk_gphone64_arm64",
        ["product"] = "sdk_gphone64_arm64",
        ["cpu"] = "arm64-v8a",
        ["B29"] = string.Empty,
        ["reserve1"] = o.DeviceReserve1,
        ["deviceToken"] = o.DeviceToken,
        ["sn"] = o.DeviceSn,
        ["drmId"] = o.DeviceDrmId,
        ["sdkVer"] = 36,
    };

    // ---- session ----

    private async Task EnsureSessionAsync(CancellationToken cancellationToken)
    {
        await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null)
            {
                // Without this, a failed login/activation went unnoticed and the next call went out with an empty
                // userToken, which the portal answers with a generic "请求参数异常" that hides the real cause.
                var auth = await AuthenticateCoreAsync(cancellationToken).ConfigureAwait(false);
                if (_session is null)
                {
                    var detail = auth.ErrorCode is not null
                        ? $"portal error {auth.ErrorCode}: {auth.ErrorMessage}"
                        : auth.TransportError ?? "no userToken in the response";
                    throw new PortalException($"{auth.Path} failed ({detail})");
                }
            }
        }
        finally
        {
            _authLock.Release();
        }
    }

    // Returns true when a usable session exists to retry with. Several concurrent requests can hit a dead
    // session together; only the first re-authenticates, the rest see the already-refreshed session.
    private async Task<bool> ReauthAsync(PortalSession? stale, string errorCode, CancellationToken cancellationToken)
    {
        // aaa100083 with a real account means someone else (the owner's phone, say) signed in with it since.
        // Logging straight back in would sign THEM out, and they'd do the same -- a ping-pong the reference
        // clients (the reference client's session layer) deliberately refuse. Fail for AccountTakeoverCooldown, then
        // take the session back once.
        var takeover = _options.HasAccount && errorCode == "aaa100083";

        await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_session, stale))
            {
                return true;
            }

            if (takeover)
            {
                var now = _clock.GetUtcNow();
                var blockedUntil = _takeoverBlockedUntil;
                _takeoverBlockedUntil = blockedUntil is { } until && now >= until ? now + AccountTakeoverCooldown : blockedUntil ?? now + AccountTakeoverCooldown;
                if (blockedUntil is null || now < blockedUntil)
                {
                    return false;
                }
            }

            return (await AuthenticateCoreAsync(cancellationToken).ConfigureAwait(false)).IsSuccess;
        }
        finally
        {
            _authLock.Release();
        }
    }

    /// <summary>Free-tier device activation: mints a fresh userToken from the device SN.</summary>
    public async Task<PortalResponse> ActivateAsync(CancellationToken cancellationToken = default)
    {
        await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ActivateCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<PortalResponse> ActivateCoreAsync(CancellationToken cancellationToken)
    {
        // No device serial yet: register a fresh free-tier device and persist the serial it gets.
        if (string.IsNullOrEmpty(_options.DeviceSn))
        {
            return await ProvisionDeviceAsync(cancellationToken).ConfigureAwait(false);
        }

        var response = await CallOnceAsync("v8/active", ActivationBean(string.Empty), false, null, cancellationToken).ConfigureAwait(false);

        // The configured device is gone or expired (aaa100080: snToken invalid). Re-provision once -- but only when a
        // salt is set, since otherwise we may not be able to derive the new serial.
        if (response.ErrorCode == "aaa100080" && !string.IsNullOrEmpty(_options.SnTokenSalt))
        {
            return await ProvisionDeviceAsync(cancellationToken).ConfigureAwait(false);
        }

        StoreSession(response);
        return response;
    }

    private JsonObject ActivationBean(string snToken) => new()
    {
        ["snToken"] = snToken,
        ["authVersion"] = string.Empty,
        ["authCode"] = string.Empty,
        ["preCode"] = string.Empty,
        ["macAddr"] = "02:00:00:00:00:00",
        ["reserve1"] = _options.DeviceReserve1,
        ["openNum"] = 4,
        ["channel"] = "default",
        ["matadata"] = string.Empty,
        ["signdata"] = string.Empty,
    };

    /// <summary>
    /// Registers a brand-new free-tier device: <c>v3/snToken</c> with a fresh fingerprint, then the serial the portal
    /// returns (or <c>MD5(snToken + SnTokenSalt)</c> when it returns none), then <c>v8/active</c> with that snToken.
    /// On success the serial is reported via the provisioning callback so the host persists it and later activations
    /// use the fast path (empty snToken + stored serial). Port of the reference client's <c>new_anonymous_device</c>.
    /// </summary>
    private async Task<PortalResponse> ProvisionDeviceAsync(CancellationToken cancellationToken)
    {
        // Ask for an snToken with a fresh fingerprint and no stored device identity.
        var cleared = new JsonObject
        {
            ["sn"] = string.Empty,
            ["drmId"] = string.Empty,
            ["deviceToken"] = string.Empty,
            ["reserve1"] = string.Empty,
        };
        var snTokenResponse = await CallOnceAsync("v3/snToken", BuildFingerprint(), false, null, cancellationToken, cleared).ConfigureAwait(false);
        var snToken = ReadScalar(snTokenResponse.Data?["snToken"]);
        if (string.IsNullOrEmpty(snToken))
        {
            return snTokenResponse; // carries the portal/transport error for the caller to report
        }

        var sn = ReadScalar(snTokenResponse.Data?["sn"]);
        if (string.IsNullOrEmpty(sn))
        {
            if (string.IsNullOrEmpty(_options.SnTokenSalt))
            {
                throw new PortalException(ProvisionNoSerial + ", and no snToken salt is configured to derive one.");
            }

            sn = Md5Hex(snToken + _options.SnTokenSalt);
        }

        var response = await CallOnceAsync("v8/active", ActivationBean(snToken), false, null, cancellationToken, new JsonObject { ["sn"] = sn }).ConfigureAwait(false);
        StoreSession(response);
        if (_session is not null)
        {
            var device = (JsonObject)_device.DeepClone();
            device["sn"] = sn;                  // later fast-path activations reuse the provisioned serial
            _device = device;
            _options = _options with { DeviceSn = sn };
            _onDeviceProvisioned?.Invoke(sn);   // the host persists it into configuration
        }

        return response;
    }

    // A generic Android-emulator fingerprint (no service-identifying values), regenerated per provisioning.
    private static JsonObject BuildFingerprint() => new()
    {
        ["androidId"] = RandomHex(8),
        ["board"] = "goldfish_arm64",
        ["brand"] = "google",
        ["cpuAbi"] = "arm64-v8a",
        ["cpuId"] = RandomHex(8),
        ["device"] = "emu64a",
        ["diskInfo"] = "8GB",
        ["display"] = "sdk_gphone64_arm64",
        ["etheMac"] = RandomMac(),
        ["fingerprint"] = "google/sdk_gphone64_arm64/emu64a:14/UE1A.230829.036/11228894:user/release-keys",
        ["gatewayMac"] = RandomMac(),
        ["hardware"] = "ranchu",
        ["host"] = "abfarm",
        ["manufacturer"] = "Google",
        ["ramSize"] = "4GB",
        ["romSize"] = "8GB",
        ["serialNumber"] = RandomHex(8),
        ["tags"] = "release-keys",
        ["verId"] = string.Empty,
        ["wifiMac"] = RandomMac(),
    };

    private static string RandomHex(int bytes)
        => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static string RandomMac()
        => string.Join(":", System.Security.Cryptography.RandomNumberGenerator.GetBytes(6).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    private static string Md5Hex(string value)
        => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Account login: mints a userToken for the configured account (needed for live TV).</summary>
    public async Task<PortalResponse> LoginAsync(CancellationToken cancellationToken = default)
    {
        await _authLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoginCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _authLock.Release();
        }
    }

    private Task<PortalResponse> AuthenticateCoreAsync(CancellationToken cancellationToken)
        => _options.HasAccount ? LoginCoreAsync(cancellationToken) : ActivateCoreAsync(cancellationToken);

    // Bean from the reference client's PortalitoSession.loginWithoutLock, itself from the decompiled app. Logging in does not
    // activate the device, so it doesn't use up an activation of the configured SN.
    private async Task<PortalResponse> LoginCoreAsync(CancellationToken cancellationToken)
    {
        var bean = new JsonObject
        {
            ["accountType"] = "2",
            ["userName"] = _options.AccountEmail,
            ["password"] = PasswordHash(_options.AccountPassword),
            ["type"] = "1",
            ["macAddr"] = "02:00:00:00:00:00",
            ["areaCode"] = string.Empty,
            ["verificationCode"] = string.Empty,
            ["verificationToken"] = string.Empty,
            ["matadata"] = string.Empty,
            ["signdata"] = string.Empty,
            ["channel"] = "default",
        };

        var response = await CallOnceAsync("v8/login", bean, false, null, cancellationToken).ConfigureAwait(false);
        StoreSession(response);
        return response;
    }

    /// <summary>
    /// The password as the portal expects it: lowercase hex MD5 of the password plus the configured login salt. Some
    /// portals reject correct credentials without their fixed salt; it is supplied through config.
    /// </summary>
    internal string PasswordHash(string password)
        => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(password + _options.LoginPasswordSalt))).ToLowerInvariant();

    private void StoreSession(PortalResponse response)
    {
        // ReadScalar, not GetValue<string>(): the portal sends ids as strings or numbers, and GetValue<string>() on a
        // number throws InvalidOperationException, which escaped every caller's PortalException handling.
        var userToken = ReadScalar(response.Data?["userToken"]);
        if (response.IsSuccess && !string.IsNullOrEmpty(userToken))
        {
            _session = new PortalSession(
                ReadScalar(response.Data!["userId"]) ?? string.Empty,
                userToken,
                ReadScalar(response.Data["jwtToken"]) ?? string.Empty);
        }
    }

    // ---- catalog / browse ----

    public Task<PortalResponse> ConfigAsync(string group = "ApkConfig", string module = "Config", CancellationToken cancellationToken = default)
        => CallAsync("config/get", new JsonObject { ["groupName"] = group, ["moduleName"] = module }, cancellationToken: cancellationToken);

    public Task<PortalResponse> NextColumnsAsync(string columnCode, int page = 1, int size = 50, string version = "", CancellationToken cancellationToken = default)
        => CallAsync(
            "getNextColumns",
            new JsonObject { ["columnCode"] = columnCode, ["pageNum"] = page, ["pageSize"] = size, ["version"] = version },
            cancellationToken: cancellationToken);

    public Task<PortalResponse> ColumnContentsAsync(long columnId, int page = 1, int size = 30, string special = "", int numDisplay = 0, string isAv1 = "", CancellationToken cancellationToken = default)
        => CallAsync(
            "v3/getColumnContents",
            new JsonObject
            {
                ["columnId"] = columnId,
                ["pageNum"] = page,
                ["pageSize"] = size,
                ["specialFlag"] = special,
                ["numDisplay"] = numDisplay,
                ["isAv1"] = isAv1,
            },
            cancellationToken: cancellationToken);

    public Task<PortalResponse> SearchAsync(string value, string type = "0", string columnId = "", int page = 1, int size = 20, string filter = "", CancellationToken cancellationToken = default)
        => CallAsync(
            "v3/searchByName",
            new JsonObject
            {
                ["value"] = value,
                ["type"] = type,
                ["columnId"] = columnId,
                ["filter"] = filter,
                ["pageNum"] = page,
                ["pageSize"] = size,
            },
            cancellationToken: cancellationToken);

    /// <summary>
    /// The filter vocabulary for <see cref="FilterByContentAsync"/>: <c>tags</c> (24 genres, English names),
    /// <c>year</c> (this year down to 1990) and <c>audio</c>/<c>originalCountry</c> lists. Measured live 2026-09-23.
    /// </summary>
    public Task<PortalResponse> FilterGenreAsync(string language = "es", CancellationToken cancellationToken = default)
        => CallAsync("v3/filterGenre", new JsonObject { ["language"] = language }, cancellationToken: cancellationToken);

    /// <summary>
    /// The full catalog behind one root's shelves, paginated -- unlike the shelves themselves (10-item carousels),
    /// this genuinely pages: measured live 2026-09-23, columnId 76177 (movies' parent) returned 30,839 total,
    /// newest first, 200 honoured in one call. <paramref name="columnId"/> is NOT a shelf's own columnId; it is the
    /// shelf's <c>parentId</c> (see <see cref="RecommendColumnContentsAsync"/>). <paramref name="tags"/>/<paramref
    /// name="year"/> come from <see cref="FilterGenreAsync"/>'s vocabulary; empty means unfiltered.
    /// </summary>
    public Task<PortalResponse> FilterByContentAsync(long columnId, string tags = "", string year = "", int page = 1, int size = 30, CancellationToken cancellationToken = default)
        => CallAsync(
            "v3/filterByContent",
            new JsonObject
            {
                ["columnId"] = columnId,
                ["tags"] = tags,
                ["year"] = year,
                ["language"] = string.Empty,
                ["audio"] = string.Empty,
                ["originalCountry"] = string.Empty,
                ["pageNum"] = page,
                ["pageSize"] = size,
            },
            cancellationToken: cancellationToken);

    /// <summary>
    /// A shelf's own metadata, including <c>parentId</c> -- the id <see cref="FilterByContentAsync"/> actually
    /// wants (measured live 2026-09-23: a shelf's own <c>columnId</c>/<c>code</c> are carousel ids, not the
    /// paginated catalog's).
    /// </summary>
    public Task<PortalResponse> RecommendColumnContentsAsync(long columnId, int page = 1, int size = 1, CancellationToken cancellationToken = default)
        => CallAsync(
            "getRecommendColumnContents",
            new JsonObject { ["columnId"] = columnId, ["pageNum"] = page, ["pageSize"] = size },
            cancellationToken: cancellationToken);

    public Task<PortalResponse> DetailAsync(string contentId, string type = "1", string sortType = "0", string lang = "en", CancellationToken cancellationToken = default)
        => CallAsync(
            "v4/getItemData",
            new JsonObject
            {
                ["contentId"] = contentId,
                ["type"] = type,
                ["sortType"] = sortType,
                ["language"] = lang,
                ["macAddr"] = "02:00:00:00:00:00",
            },
            cancellationToken: cancellationToken);

    /// <summary>Episodes of a series (<c>assetData.simpleProgramList</c> of the type-0 detail).</summary>
    public async Task<IReadOnlyList<JsonObject>> EpisodesAsync(string seriesId, CancellationToken cancellationToken = default)
        => (await SeasonAsync(seriesId, cancellationToken).ConfigureAwait(false)).Episodes;

    /// <summary>
    /// One season's episodes plus what an episode needs to sit in a series: the season number -- from the season's own
    /// entry in <c>sameSeasonSeriesList</c>, else its name's marker ("… T2"), else 1 -- and the show's name (the season
    /// name without that marker). Measured live 2026-10-01: a season's detail carries <c>name</c> "Show T1" and the
    /// list of every season with its <c>seasonNumber</c>; episodes carry only <c>seriesNumber</c>.
    /// </summary>
    public async Task<SeasonListing> SeasonAsync(string seasonId, CancellationToken cancellationToken = default)
    {
        var detail = (await DetailAsync(seasonId, type: "0", cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var asset = detail["assetData"] as JsonObject ?? detail;
        var name = PortalJson.NonBlank(asset["name"]);
        var number = PortalJson.Objects(asset["sameSeasonSeriesList"])
            .Where(s => PortalJson.Str(s["contentId"]) == seasonId)
            .Select(s => PortalJson.Int(s["seasonNumber"]))
            .FirstOrDefault() ?? SeasonGrouping.SeasonFromName(name);
        var show = SeasonGrouping.StripSeasonForDisplay(name);
        return new SeasonListing(PortalJson.Objects(asset["simpleProgramList"]).ToArray(), number, show.Length > 0 ? show : null);
    }

    // ---- live / EPG ----

    public Task<PortalResponse> LiveCategoriesAsync(CancellationToken cancellationToken = default)
        => NextColumnsAsync(_options.LiveColumnCode, size: 30, cancellationToken: cancellationToken);

    /// <summary>The configured live column holding every channel; 0 if the portal has no such column.</summary>
    public long AllChannelsColumnId => _options.AllChannelsColumnId;

    /// <summary>A live column's channels; <c>columnId</c> 0 uses <see cref="AllChannelsColumnId"/> (every channel).</summary>
    public Task<PortalResponse> LiveDataAsync(long columnId = 0, int page = 1, int size = 1000, string dataVersion = "", string expire = "", CancellationToken cancellationToken = default)
        => CallAsync(
            "v6/getLiveData",
            new JsonObject
            {
                ["columnId"] = columnId == 0 ? _options.AllChannelsColumnId : columnId,
                ["pageNum"] = page,
                ["pageSize"] = size,
                ["dataVersion"] = dataVersion,
                ["expireTimeStr"] = expire,
            },
            cancellationToken: cancellationToken);

    public Task<PortalResponse> EpgAsync(string channelCode, long columnId = 0, string type = "2", CancellationToken cancellationToken = default)
        => CallAsync(
            "v3/getProgram",
            new JsonObject { ["channelCode"] = channelCode, ["columnId"] = columnId, ["type"] = type },
            cancellationToken: cancellationToken);

    // ---- playback ----

    public Task<PortalResponse> PlayLiveAsync(string channelCode, long columnId = 0, string type = "1", CancellationToken cancellationToken = default)
        => CallAsync(
            "v4/startPlayLive",
            new JsonObject { ["channelCode"] = channelCode, ["columnId"] = columnId, ["type"] = type },
            cancellationToken: cancellationToken);

    public Task<PortalResponse> PlayVodAsync(string contentId, string seriesContentId = "", int startTime = 0, string type = "1", long columnId = 0, string authType = "", CancellationToken cancellationToken = default)
        => CallAsync(
            "v10/startPlayVOD",
            new JsonObject
            {
                ["contentId"] = contentId,
                ["seriesContentId"] = seriesContentId,
                ["startTime"] = startTime,
                ["type"] = type,
                ["columnId"] = columnId,
                ["authType"] = authType,
            },
            cancellationToken: cancellationToken);

    /// <summary>SLB / load balancing: <c>cdn_list</c> with the real CDN hosts per tag (vod / live / record).</summary>
    public Task<PortalResponse> GetSlbAsync(string type = "merge", IEnumerable<string>? liveCodes = null, string hasPay = "0", CancellationToken cancellationToken = default)
        => CallAsync(
            "v14/getSlbInfo",
            new JsonObject
            {
                ["hasPay"] = hasPay,
                ["userIdentity"] = "1",
                ["type"] = type,
                ["appVer"] = _options.ApkVersion,
                ["lang"] = "es",
                ["encMediaSupported"] = 1,
                ["liveCodeList"] = new JsonArray((liveCodes ?? new[] { _options.LiveColumnCode }).Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                ["appParams"] = string.Empty,
                ["reserve1"] = "02:00:00:00:00:00",
                ["pipFlag"] = "0",
            },
            cancellationToken: cancellationToken);

    // ---- stream resolution ----

    /// <summary>play_live + get_slb → the cfl CDN entry, license and Content-Auth token for a live channel.</summary>
    public async Task<LiveStream> ResolveLiveAsync(string channelCode, CancellationToken cancellationToken = default)
    {
        var play = (await PlayLiveAsync(channelCode, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var (playCode, license) = LiveSignal(play);
        if (string.IsNullOrEmpty(license))
        {
            throw new LiveChannelException($"play_live returned no liveAddressList license for {channelCode}");
        }

        var slb = (await GetSlbAsync("merge", new[] { channelCode }, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();

        // Every cfl CDN the portal returned, each with its own 32-hex Content-Auth token; entries with no token are unusable
        // and dropped. The proxy fails over through them, so the primary is just the first (see LiveStream.Cdns).
        var cdns = FindCflEntries(slb, "live")
            .Select(e => (Entry: e, Token: TokenRegex().Match(e.Url) is { Success: true } m ? m.Groups[1].Value : string.Empty))
            .Where(x => x.Token.Length > 0)
            .Select(x => new LiveCdn(x.Entry.Host, x.Entry.Url, x.Token))
            .ToList();
        if (cdns.Count == 0)
        {
            throw new LiveChannelException("get_slb has no cfl CDN entry for live with a 32-hex token");
        }

        var primary = cdns[0];
        return new LiveStream(channelCode, primary.Host, primary.AuthUrl, license, primary.Token, ParseExpiry(primary.AuthUrl), playCode, cdns.Skip(1).ToList());
    }

    /// <summary>
    /// The playCode and license from THE SAME <c>liveAddressList</c> entry, never crossed: the license authorizes one
    /// signal, and pairing it with another entry's playCode is exactly what the CDN rejects. Port of the reference client's
    /// <c>PortalitoLive.signalFrom</c> (itself from the decompiled app): the first entry with both wins; failing that, the
    /// first license with no playCode, since some channels get no playCode and work with the channel code.
    /// </summary>
    private static (string? PlayCode, string? License) LiveSignal(JsonObject play)
    {
        string? firstLicense = null;
        foreach (var address in (play["liveAddressList"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
        {
            var license = ReadScalar(address["license"]);
            var playCode = ReadScalar(address["playCode"]);
            firstLicense ??= license;
            if (!string.IsNullOrEmpty(playCode) && !string.IsNullOrEmpty(license))
            {
                return (playCode, license);
            }
        }

        return (null, firstLicense);
    }

    /// <summary>play_vod + get_slb → the cfl CDN entry, license and media code for a VOD item.</summary>
    public async Task<VodStream> ResolveVodAsync(string contentId, string seriesContentId = "", CancellationToken cancellationToken = default)
    {
        PortalMeter.Add(PortalMeter.Permit, PortalMeter.Feature ?? "proxy");
        var play = (await PlayVodAsync(contentId, seriesContentId, cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var episode = (play["episodeList"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        var movie = SelectBestMovie(episode?["totalMovieList"] as JsonArray);
        var mediaCode = ReadScalar(movie?["contentId"]);
        var license = ReadScalar((movie?["licenseList"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["license"]);
        if (string.IsNullOrEmpty(mediaCode) || string.IsNullOrEmpty(license))
        {
            throw new PortalException($"play_vod returned no media code/license for {contentId}");
        }

        var videoFormat = ReadScalar(movie?["videoFormat"]);
        var subtitles = SubtitleFiles(episode);

        var route = await VodRouteAsync(cancellationToken).ConfigureAwait(false);
        return new VodStream(mediaCode, route.Host, route.Url, license, ParseExpiry(route.Url), videoFormat, subtitles);
    }

    /// <summary>
    /// Forgets the cached VOD CDN route, so the next resolve asks get_slb again. The proxy calls it when the CDN rejected
    /// a session: the route itself may be what went stale.
    /// </summary>
    public void ForgetVodRoute() => _vodRoute = null;

    /// <summary>The VOD cfl CDN route: get_slb's answer, reused for <see cref="VodRouteTtl"/> (see there).</summary>
    private async Task<VodRoute> VodRouteAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (_vodRoute is { } cached && now < cached.Until)
        {
            return cached;
        }

        var slb = (await GetSlbAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Require();
        var entry = FindCflEntries(slb, "vod").FirstOrDefault()
            ?? throw new PortalException("get_slb has no cfl CDN entry for vod");

        var until = now + VodRouteTtl;
        if (ParseExpiry(entry.Url) is { } expires && expires - VodRouteExpiryMargin < until)
        {
            until = expires - VodRouteExpiryMargin;
        }

        var route = new VodRoute(entry.Host, entry.Url, until);
        _vodRoute = route;
        return route;
    }

    /// <summary>
    /// The portal groups a title's sources into quality tiers (<c>totalMovieList[] = {quality, movieList[]}</c>,
    /// e.g. <c>480p</c> / <c>720p</c> / <c>1080p</c>) and lists them ascending. This returns the first playable
    /// source from the <b>highest</b> tier that has one, so playback uses the best rendition the account is
    /// entitled to instead of the first (lowest) tier the array starts with. The reference apps pick by the
    /// quality string's resolution and skip empty tiers; so do we. Ties and unknown/absent qualities keep the
    /// portal's order (the earlier tier wins), which reproduces the old "first tier" behaviour when nothing can
    /// be ranked; empty tiers are skipped, so a later non-empty tier is still found.
    /// </summary>
    internal static JsonObject? SelectBestMovie(JsonArray? totalMovieList)
    {
        if (totalMovieList is null)
        {
            return null;
        }

        JsonObject? best = null;
        var bestRank = int.MinValue;
        foreach (var tier in totalMovieList.OfType<JsonObject>())
        {
            var movie = (tier["movieList"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            if (movie is null)
            {
                continue;
            }

            var rank = QualityRank(ReadScalar(tier["quality"]));
            if (best is null || rank > bestRank)
            {
                best = movie;
                bestRank = rank;
            }
        }

        return best;
    }

    /// <summary>
    /// Orders quality tiers by vertical resolution so the highest wins: a 3-4 digit resolution in the quality
    /// string (<c>480p</c>/<c>720p</c>/<c>1080p</c>/<c>2160p</c>) is used directly, then the common word labels,
    /// else 0. A short digit run like the "4K" label's leading <c>4</c> is ignored in favour of the word.
    /// </summary>
    private static int QualityRank(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
        {
            return 0;
        }

        var i = 0;
        while (i < quality.Length && !char.IsDigit(quality[i]))
        {
            i++;
        }

        var j = i;
        while (j < quality.Length && char.IsDigit(quality[j]))
        {
            j++;
        }

        if (j - i >= 3 && int.TryParse(quality.AsSpan(i, j - i), out var n))
        {
            return n;
        }

        return quality.Trim().ToLowerInvariant() switch
        {
            "4k" or "uhd" => 2160,
            "fhd" => 1080,
            "hd" => 720,
            "sd" => 480,
            _ => 0,
        };
    }

    /// <summary>
    /// <c>subtitleList[]</c> = <c>{language, file:[{url, fileType}]}</c> (the reference client's stream resolver,
    /// PortalitoResolve.readSubtitles). Entries with no url are dropped: the portal sometimes lists a language that never
    /// got uploaded. The format comes from the URL's extension first (the reference client measured <c>.srt</c> files parsing as
    /// SubRip), then <c>fileType</c>, then srt.
    /// </summary>
    internal static IReadOnlyList<SubtitleFile> SubtitleFiles(JsonObject? episode)
    {
        var files = new List<SubtitleFile>();
        foreach (var sub in (episode?["subtitleList"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
        {
            var file = (sub["file"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            var url = ReadScalar(file?["url"]);
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                continue;
            }

            var extension = System.IO.Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
            var fileType = ReadScalar(file?["fileType"])?.ToLowerInvariant();
            var format = extension is "srt" or "vtt" ? extension : fileType is "srt" or "vtt" ? fileType : "srt";
            files.Add(new SubtitleFile(ReadScalar(sub["language"]) ?? string.Empty, url, format));
        }

        return files;
    }

    private sealed record CflEntry(string Host, string Url);

    /// <summary>
    /// Every cfl CDN url the portal lists for <paramref name="tag"/> (live / vod), in the portal's order, deduped by
    /// (host, url). The reference clients keep only the first; keeping all of them lets the proxy fail over when one
    /// CDN is down or fronted by a stale Cloudflare negative cache.
    /// </summary>
    private static IReadOnlyList<CflEntry> FindCflEntries(JsonObject slb, string tag)
    {
        var entries = new List<CflEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (slb["cdn_list"] is not JsonArray cdnList)
        {
            return entries;
        }

        foreach (var cdn in cdnList.OfType<JsonObject>())
        {
            if (ReadScalar(cdn["tag"]) != tag || cdn["url_list"] is not JsonArray urls)
            {
                continue;
            }

            var host = HostOf(ReadScalar(cdn["main_addr"]) ?? string.Empty);
            foreach (var u in urls.OfType<JsonObject>())
            {
                var url = ReadScalar(u["url"]) ?? string.Empty;

                // the reference client's PortalitoLive.liveCdns accepts either marker: in the URL, or as the entry's own field.
                if ((url.Contains("sign_type=cfl", StringComparison.Ordinal) || ReadScalar(u["sign_type"]) == "cfl")
                    && seen.Add($"{host}\n{url}"))
                {
                    entries.Add(new CflEntry(host, url));
                }
            }
        }

        return entries;
    }

    private static string HostOf(string mainAddr)
    {
        var h = mainAddr.Replace("http://", string.Empty, StringComparison.Ordinal)
            .Replace("https://", string.Empty, StringComparison.Ordinal);
        var slash = h.IndexOf('/');
        return slash >= 0 ? h[..slash] : h;
    }

    /// <summary>Reads <c>expired=&lt;epoch&gt;</c> from an auth URL (seconds; milliseconds are tolerated).</summary>
    internal static DateTimeOffset? ParseExpiry(string authUrl)
    {
        var m = ExpiredRegex().Match(authUrl);
        if (!m.Success || !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
        {
            return null;
        }

        return epoch > 100_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(epoch)
            : DateTimeOffset.FromUnixTimeSeconds(epoch);
    }

    [GeneratedRegex("token=([0-9A-Fa-f]{32})")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"(?:^|[?&])expired=(\d+)")]
    private static partial Regex ExpiredRegex();
}

/// <summary>A minted portal session.</summary>
public sealed record PortalSession(string UserId, string UserToken, string JwtToken);
