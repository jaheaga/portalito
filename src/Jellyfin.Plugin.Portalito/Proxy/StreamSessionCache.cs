using System.Collections.Concurrent;

namespace Jellyfin.Plugin.Portalito.Proxy;

/// <summary>
/// Caches resolved CDN sessions (host + auth + license) per key so segment requests, which arrive many per second,
/// do not each hit the portal. Entries are refreshed shortly before the CDN auth expires, or after a maximum age.
/// </summary>
/// <remarks>
/// Resolving is serialized per key only: a resolve is two portal calls that can take seconds, and with one lock for
/// every key, a channel starting (or re-authing) stalled the segments of every other channel already playing.
/// </remarks>
public sealed class StreamSessionCache<T>
    where T : class
{
    // Past this many entries, stale ones are swept on the next store (VOD keys accumulate one per title played).
    private const int SweepThreshold = 256;

    private readonly TimeProvider _clock;
    private readonly Func<T, DateTimeOffset?> _expiresAt;
    private readonly TimeSpan _refreshMargin;
    private readonly TimeSpan _maxAge;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public StreamSessionCache(TimeProvider clock, Func<T, DateTimeOffset?> expiresAt, TimeSpan refreshMargin, TimeSpan maxAge)
    {
        _clock = clock;
        _expiresAt = expiresAt;
        _refreshMargin = refreshMargin;
        _maxAge = maxAge;
    }

    /// <summary>Returns the cached session for <paramref name="key"/>, resolving a new one when missing or stale.</summary>
    public async Task<T> GetAsync(string key, Func<CancellationToken, Task<T>> resolve, CancellationToken cancellationToken)
    {
        if (TryGetFresh(key, out var fresh))
        {
            return fresh;
        }

        SemaphoreSlim gate;
        while (true)
        {
            gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            // A sweep may have dropped this gate between GetOrAdd and the wait; resolving under a gate nobody else will
            // find would let a second request resolve the same key at once (two licenses: a live 409 against itself).
            if (_gates.TryGetValue(key, out var current) && ReferenceEquals(current, gate))
            {
                break;
            }

            gate.Release();
        }

        try
        {
            // Whoever held the gate before us may have just resolved it.
            if (TryGetFresh(key, out fresh))
            {
                return fresh;
            }

            var value = await resolve(cancellationToken).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            StoreNewest(key, new Entry(value, now, _expiresAt(value)));
            if (_entries.Count > SweepThreshold)
            {
                Sweep(now);
            }

            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Stores a session someone else just resolved (the channel resolves a title for PlaybackInfo just before ffmpeg
    /// opens it through the proxy). It replaces whatever is cached: it is the newest license the portal handed out, and
    /// one issued earlier may already have been replaced by it. Never waits on a resolve in progress.
    /// </summary>
    public void Seed(string key, T value)
    {
        var entry = new Entry(value, _clock.GetUtcNow(), _expiresAt(value));
        if (!IsStale(entry, entry.ResolvedAt))
        {
            StoreNewest(key, entry);
        }
    }

    // Stores the entry unless a fresher one is already cached: "newest wins" strictly, so a slow store (a Seed of an
    // older license, or a resolve that started before a newer license was handed out) cannot clobber a newer session a
    // concurrent path stored first. "Newer" is the later CDN-auth expiry (a later-issued license expires later); when
    // the cached entry is already stale, or neither carries an expiry, the incoming entry wins.
    private void StoreNewest(string key, Entry entry)
        => _entries.AddOrUpdate(
            key,
            entry,
            (_, existing) => IsStale(existing, _clock.GetUtcNow())
                             || entry.ExpiresAt is not { } incoming
                             || existing.ExpiresAt is not { } current
                             || incoming >= current
                ? entry
                : existing);

    /// <summary>
    /// Drops <paramref name="stale"/> after the CDN rejected it. Only removes the entry if it is still that same session,
    /// so a burst of concurrent 401s triggers one re-resolve rather than one each. Never waits on a resolve in progress.
    /// </summary>
    public void Invalidate(string key, T stale)
    {
        if (_entries.TryGetValue(key, out var entry) && ReferenceEquals(entry.Value, stale))
        {
            // Entry is a plain class, so this removes exactly that entry and not a fresher one stored meanwhile.
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }
    }

    /// <summary>
    /// Drops the session cached for <paramref name="key"/> if it was resolved before <paramref name="since"/> (it became
    /// invalid then, for reasons the cache can't see); one resolved since is kept.
    /// </summary>
    public void ForgetResolvedBefore(string key, DateTimeOffset since)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.ResolvedAt < since)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }
    }

    /// <summary>The cached session for <paramref name="key"/> if it is still fresh; never resolves.</summary>
    public bool TryGetFresh(string key, out T value)
    {
        if (_entries.TryGetValue(key, out var entry) && !IsStale(entry, _clock.GetUtcNow()))
        {
            value = entry.Value;
            return true;
        }

        value = null!;
        return false;
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (IsStale(pair.Value, now))
            {
                _entries.TryRemove(pair);
            }
        }

        // And their gates: one per title ever played otherwise. A gate in use (count 0) stays; a request that took a gate
        // just before it was dropped notices after its wait and takes the current one (GetAsync).
        foreach (var pair in _gates)
        {
            if (!_entries.ContainsKey(pair.Key) && pair.Value.CurrentCount == 1)
            {
                _gates.TryRemove(pair);
            }
        }
    }

    /// <summary>Gets the number of per-key gates held (tests).</summary>
    internal int GateCount => _gates.Count;

    private bool IsStale(Entry entry, DateTimeOffset now)
        => now >= entry.ResolvedAt + _maxAge
           || (entry.ExpiresAt is { } expires && now >= expires - _refreshMargin);

    private sealed class Entry
    {
        public Entry(T value, DateTimeOffset resolvedAt, DateTimeOffset? expiresAt)
        {
            Value = value;
            ResolvedAt = resolvedAt;
            ExpiresAt = expiresAt;
        }

        public T Value { get; }

        public DateTimeOffset ResolvedAt { get; }

        public DateTimeOffset? ExpiresAt { get; }
    }
}
