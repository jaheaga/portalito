namespace Jellyfin.Plugin.Portalito.Cache;

/// <summary>A title worth keeping on disk, and why (<c>progress</c>, <c>after</c>, <c>next</c>).</summary>
public sealed record WantedVod(string ContentId, string SeriesId, string Reason);

/// <summary>What the video cache should hold, worked out from what people are watching. No I/O.</summary>
public static class VodCachePlan
{
    /// <summary>Somebody is part-way through it.</summary>
    public const string InProgress = "progress";

    /// <summary>The episode after one somebody is part-way through.</summary>
    public const string After = "after";

    /// <summary>Somebody's next episode.</summary>
    public const string Next = "next";

    /// <summary>It is playing right now: kept if it is on disk, not fetched for it.</summary>
    public const string Playing = "playing";

    /// <summary>An administrator asked for it.</summary>
    public const string Asked = "asked";

    /// <summary>How long a kept title nobody has a use for any more stays before it is deleted.</summary>
    public static readonly TimeSpan KeepUnwanted = TimeSpan.FromHours(48);

    /// <summary>
    /// One list from <paramref name="groups"/>, most pressing group first: the episode after what is playing now, what
    /// is in progress, the episode after each of those, what is up next. A title appears once, under its most pressing
    /// reason.
    /// </summary>
    public static IReadOnlyList<WantedVod> Order(params IEnumerable<WantedVod>[] groups)
        => groups.SelectMany(group => group).DistinctBy(w => w.ContentId, StringComparer.Ordinal).ToList();

    /// <summary>The kept titles nobody has had a use for in <see cref="KeepUnwanted"/>.</summary>
    public static IReadOnlyList<CachedVod> Expired(IEnumerable<CachedVod> kept, IReadOnlyCollection<string> wanted, DateTimeOffset now)
        => kept.Where(entry => !wanted.Contains(entry.ContentId) && now - entry.WantedAt >= KeepUnwanted).ToList();

    /// <summary>
    /// The kept title to delete to make room for a more pressing one: the one unwanted longest; none when every kept
    /// title is wanted (a wanted title is never deleted for another).
    /// </summary>
    public static CachedVod? Victim(IEnumerable<CachedVod> kept, IReadOnlyCollection<string> wanted)
        => kept.Where(entry => !wanted.Contains(entry.ContentId)).MinBy(entry => entry.WantedAt);
}
