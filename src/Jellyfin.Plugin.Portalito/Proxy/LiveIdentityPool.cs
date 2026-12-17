using Jellyfin.Plugin.Portalito.Portal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>A live channel's hold on one portal identity for one request: which one, and since when the channel has it.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Index">The identity's position in the pool (0 = the main client).</param>
/// <param name="Resolver">The identity's client.</param>
/// <param name="Since">When the channel got this identity: a session for it resolved earlier is from an earlier turn, and the
/// identity has played another channel since.</param>
/// <param name="Tenure">This turn of the channel on the identity (a request from an earlier turn must not end a later one's).</param>
public sealed record LiveLease(string Channel, int Index, IStreamResolver Resolver, DateTimeOffset Since, object Tenure);

/// <summary>
/// Hands each live channel being watched its own portal identity (device or account). The portal grants one live license
/// per identity: a second channel on the same identity takes the license away from the first, and the two then bounce it
/// between them every few seconds. With one identity per channel, N identities play N different channels at once.
/// <list type="bullet">
/// <item>The same channel keeps its identity, so two viewers of one channel share it (the proxy shares one session per channel).</item>
/// <item>Every request holds its lease until <see cref="Leave"/>; a channel with a request in progress is never released or
/// taken over, however slow the CDN is.</item>
/// <item>A channel with no request in progress for <see cref="IdleRelease"/> gives its identity back.</item>
/// <item>When every identity is busy, a new channel takes the identity of one quiet for <see cref="ReclaimAfter"/> (somebody
/// flipping channels: the old one's player is gone), else gets none: taking one away would cut off someone watching.</item>
/// <item>An identity that was signed out or whose license is in use elsewhere is avoided for <see cref="FailedPause"/>; its
/// channel moves to a healthy free one, or keeps it while there is none (so a refused channel can't snatch it).</item>
/// <item>Resolves are one at a time per identity, and only while the channel still holds it (<see cref="ResolveAsync"/>):
/// a late resolve for a channel that moved off would take the license of the channel playing there now.</item>
/// </list>
/// </summary>
public sealed class LiveIdentityPool
{
    /// <summary>
    /// How long a channel keeps its identity with no request in progress. A player reloads the playlist every few seconds,
    /// so a minute of silence means nobody is watching it any more.
    /// </summary>
    public static readonly TimeSpan IdleRelease = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a channel with no request in progress may stay quiet before, with every identity busy, a new channel may
    /// take its identity. A playing channel asks for a playlist or a segment every few seconds, paused or not: Jellyfin
    /// doesn't throttle an ffmpeg reading a remote (http) live input, so it keeps pulling until the player stops and
    /// Jellyfin kills it. A segment is read within 20 s of its open, and an open in progress counts as a request.
    /// </summary>
    public static readonly TimeSpan ReclaimAfter = TimeSpan.FromSeconds(25);

    /// <summary>How long an identity that failed is left out before it is offered again.</summary>
    public static readonly TimeSpan FailedPause = TimeSpan.FromMinutes(10);

    private IReadOnlyList<IStreamResolver> _identities;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, Holder> _byChannel = new(StringComparer.Ordinal);
    private DateTimeOffset[] _failedUntil;
    private SemaphoreSlim[] _resolving;

    // When each refused channel was last logged: a refused player retries its playlist every few seconds.
    private readonly Dictionary<string, DateTimeOffset> _refusalLogged = new(StringComparer.Ordinal);

    public LiveIdentityPool(IReadOnlyList<IStreamResolver> identities, ILogger? logger = null)
    {
        if (identities.Count == 0)
        {
            throw new ArgumentException("A pool needs at least one identity.", nameof(identities));
        }

        _identities = identities;
        _logger = logger ?? NullLogger.Instance;
        _failedUntil = new DateTimeOffset[identities.Count];
        _resolving = identities.Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    }

    /// <summary>Gets how many identities the pool holds (different channels that can play at once).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _identities.Count;
            }
        }
    }

    /// <summary>
    /// Changes the identities in place (the setting for extra devices changed): the first ones must be the same clients as
    /// before, in the same order. Channels on identities that remain keep them, with their state; a channel on one that is
    /// gone gives it up (its next playlist request gets another).
    /// </summary>
    public void Resize(IReadOnlyList<IStreamResolver> identities)
    {
        if (identities.Count == 0)
        {
            throw new ArgumentException("A pool needs at least one identity.", nameof(identities));
        }

        lock (_gate)
        {
            var kept = Math.Min(identities.Count, _identities.Count);
            _failedUntil = Enumerable.Range(0, identities.Count).Select(i => i < kept ? _failedUntil[i] : default).ToArray();
            _resolving = Enumerable.Range(0, identities.Count).Select(i => i < kept ? _resolving[i] : new SemaphoreSlim(1, 1)).ToArray();
            foreach (var gone in _byChannel.Where(p => p.Value.Index >= identities.Count).Select(p => p.Key).ToList())
            {
                _byChannel.Remove(gone);
            }

            _identities = identities;
        }
    }

    /// <summary>
    /// The identity a request for <paramref name="channel"/> runs on; the caller must <see cref="Leave"/> it when done.
    /// <list type="number">
    /// <item>The one it holds -- unless that one failed and a healthy one is free, which it moves to.</item>
    /// <item>Else a free healthy one, else (a <paramref name="playlist"/> request) a free one that failed lately, since
    /// trying it beats refusing.</item>
    /// <item>Else (a <paramref name="playlist"/> request) the identity of the channel quiet longest, once quiet for
    /// <see cref="ReclaimAfter"/>.</item>
    /// <item>Else <c>null</c>.</item>
    /// </list>
    /// A segment request (<paramref name="playlist"/> false) only takes a healthy free identity: a stray segment of a
    /// channel that let its identity go must not push anyone out.
    /// </summary>
    public LiveLease? Acquire(string channel, DateTimeOffset now, bool playlist = true)
    {
        lock (_gate)
        {
            ReleaseIdle(now);
            var busy = _byChannel.Values.Select(h => h.Index).ToHashSet();
            var free = Enumerable.Range(0, _identities.Count).Where(i => !busy.Contains(i)).ToList();
            var healthy = free.Where(i => _failedUntil[i] <= now).ToList();
            if (_byChannel.TryGetValue(channel, out var held))
            {
                if (_failedUntil[held.Index] > now && healthy.Count > 0)
                {
                    return Assign(channel, healthy[0], now, $"moves from failed identity {held.Index + 1}");
                }

                held.InFlight++;
                held.LastSeen = now;
                return new LiveLease(channel, held.Index, _identities[held.Index], held.Since, held);
            }

            if (healthy.Count > 0)
            {
                return Assign(channel, healthy[0], now, "plays");
            }

            if (!playlist)
            {
                return null;
            }

            if (free.Count > 0)
            {
                return Assign(channel, free[0], now, "plays");
            }

            var quiet = _byChannel.Where(p => p.Value.InFlight == 0 && now - p.Value.LastSeen >= ReclaimAfter).ToList();
            if (quiet.Count > 0)
            {
                var (from, holder) = quiet.MinBy(p => p.Value.LastSeen);
                _byChannel.Remove(from);
                return Assign(channel, holder.Index, now, $"takes over from {from} (quiet {(now - holder.LastSeen).TotalSeconds:0} s)");
            }

            LogRefusal(channel, now);
            return null;
        }
    }

    /// <summary>
    /// Gives <paramref name="channel"/>'s identity back now instead of after <see cref="IdleRelease"/> (a channel's check is
    /// done with it); nothing while one of its requests is still running, or when it holds none. Returns whether it did.
    /// </summary>
    public bool Release(string channel)
    {
        lock (_gate)
        {
            if (!_byChannel.TryGetValue(channel, out var held) || held.InFlight > 0)
            {
                return false;
            }

            _byChannel.Remove(channel);
            _logger.LogInformation("Live: {Channel} released portal identity {Number} (checked)", channel, held.Index + 1);
            Live.LiveActivity.Add(Live.LiveActivityKind.Identity, channel, $"devolvió la identidad {held.Index + 1} (revisado)");
            return true;
        }
    }

    /// <summary>Ends a request's <paramref name="lease"/>: the channel's quiet time starts counting from now.</summary>
    public void Leave(LiveLease lease, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_byChannel.TryGetValue(lease.Channel, out var held) && ReferenceEquals(held, lease.Tenure) && held.InFlight > 0)
            {
                held.InFlight--;
                held.LastSeen = now;
            }
        }
    }

    /// <summary>
    /// Records that the identity of <paramref name="lease"/> could not play its channel (signed out, or its license is in
    /// use elsewhere): it is left out for <see cref="FailedPause"/>, and the channel moves off it on its next request if a
    /// healthy one is free. Ignored when the channel no longer holds it: the failure may be the license the identity's new
    /// channel just took.
    /// </summary>
    /// <returns>Whether it was recorded (the channel still held the identity).</returns>
    /// <param name="pause">How long to leave it out; <see cref="FailedPause"/> by default.</param>
    public bool Failed(LiveLease lease, DateTimeOffset now, TimeSpan? pause = null)
    {
        lock (_gate)
        {
            if (!(_byChannel.TryGetValue(lease.Channel, out var held) && ReferenceEquals(held, lease.Tenure)))
            {
                return false;
            }

            // A shorter pause never cuts a longer one short (a signed-out device whose re-activation then fails briefly).
            var length = pause ?? FailedPause;
            if (now + length > _failedUntil[lease.Index])
            {
                _failedUntil[lease.Index] = now + length;
            }

            _logger.LogWarning("Live: portal identity {Number} of {Count} failed on {Channel}; left out for {Minutes} min", lease.Index + 1, _identities.Count, lease.Channel, length.TotalMinutes);
            Live.LiveActivity.Add(Live.LiveActivityKind.Problem, lease.Channel, $"la identidad {lease.Index + 1} falló (sesión cerrada o licencia en otro lado); fuera {length.TotalMinutes:0} min");
            return true;
        }
    }

    /// <summary>
    /// Resolves the live session of <paramref name="lease"/>'s channel on its identity, one resolve at a time per identity
    /// and only while the channel still holds it, checked before and after: a resolve for a channel that moved off would
    /// take the license of the channel playing there now (<see cref="LiveIdentityLostException"/>; the caller re-routes).
    /// </summary>
    public async Task<LiveStream> ResolveAsync(LiveLease lease, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate;
        lock (_gate)
        {
            if (lease.Index >= _resolving.Length)
            {
                throw new LiveIdentityLostException($"portal identity {lease.Index + 1} is no longer in the pool");
            }

            gate = _resolving[lease.Index];
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfLost(lease);
            var session = await lease.Resolver.ResolveLiveAsync(lease.Channel, cancellationToken).ConfigureAwait(false);
            ThrowIfLost(lease);
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether some identity is free and not left out after a failure (a channel could move to it).</summary>
    public bool HasHealthyFree(DateTimeOffset now)
    {
        lock (_gate)
        {
            ReleaseIdle(now);
            var busy = _byChannel.Values.Select(h => h.Index).ToHashSet();
            return Enumerable.Range(0, _identities.Count).Any(i => !busy.Contains(i) && _failedUntil[i] <= now);
        }
    }

    /// <summary>Whether <paramref name="channel"/> holds identity <paramref name="index"/>.</summary>
    public bool Holds(string channel, int index)
    {
        lock (_gate)
        {
            return _byChannel.TryGetValue(channel, out var held) && held.Index == index;
        }
    }

    /// <summary>The channels holding an identity right now, and which one, for status pages and tests.</summary>
    public IReadOnlyDictionary<string, int> Holders(DateTimeOffset now)
    {
        lock (_gate)
        {
            ReleaseIdle(now);
            return _byChannel.ToDictionary(p => p.Key, p => p.Value.Index, StringComparer.Ordinal);
        }
    }

    // Before the resolve this keeps a channel that moved off from taking the license of the one now there. After it, the
    // play request has already gone out: the check then only keeps that session from being cached and used.
    private void ThrowIfLost(LiveLease lease)
    {
        bool holds;
        lock (_gate)
        {
            holds = _byChannel.TryGetValue(lease.Channel, out var held) && ReferenceEquals(held, lease.Tenure);
        }

        if (!holds)
        {
            throw new LiveIdentityLostException($"live channel {lease.Channel} no longer holds portal identity {lease.Index + 1}");
        }
    }

    private LiveLease Assign(string channel, int index, DateTimeOffset now, string how)
    {
        var holder = new Holder(index, now) { InFlight = 1 };
        _byChannel[channel] = holder;
        _logger.LogInformation("Live: {Channel} {How:l} on portal identity {Number} of {Count}", channel, how, index + 1, _identities.Count);
        Live.LiveActivity.Add(Live.LiveActivityKind.Identity, channel, $"toma la identidad {index + 1} de {_identities.Count} ({how})");
        return new LiveLease(channel, index, _identities[index], now, holder);
    }

    private void LogRefusal(string channel, DateTimeOffset now)
    {
        // A refused player retries its playlist every few seconds: once a minute per channel is enough.
        if (_refusalLogged.TryGetValue(channel, out var logged) && now - logged < IdleRelease)
        {
            return;
        }

        _refusalLogged[channel] = now;
        foreach (var old in _refusalLogged.Where(p => now - p.Value >= IdleRelease).Select(p => p.Key).ToList())
        {
            _refusalLogged.Remove(old);
        }

        Live.LiveActivity.Add(Live.LiveActivityKind.Problem, channel, $"sin identidad libre: las {_identities.Count} están en uso ({string.Join(", ", _byChannel.Keys)})");
        _logger.LogWarning(
            "Live: no free portal identity for {Channel}; all {Count} are playing ({Channels})",
            channel,
            _identities.Count,
            string.Join(", ", _byChannel.Keys));
    }

    private void ReleaseIdle(DateTimeOffset now)
    {
        foreach (var (channel, held) in _byChannel.Where(p => p.Value.InFlight == 0 && now - p.Value.LastSeen >= IdleRelease).ToList())
        {
            _byChannel.Remove(channel);
            _logger.LogInformation("Live: {Channel} released portal identity {Number} (idle)", channel, held.Index + 1);
            Live.LiveActivity.Add(Live.LiveActivityKind.Identity, channel, $"devolvió la identidad {held.Index + 1} (nadie lo ve)");
        }
    }

    private sealed class Holder(int index, DateTimeOffset since)
    {
        public int Index { get; } = index;

        public DateTimeOffset Since { get; } = since;

        public DateTimeOffset LastSeen { get; set; } = since;

        /// <summary>Gets or sets how many requests for the channel are running on this identity right now.</summary>
        public int InFlight { get; set; }
    }
}
