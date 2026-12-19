namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>What kind of thing a live activity entry says, for the status page's colours and filter.</summary>
public enum LiveActivityKind
{
    /// <summary>A channel took or gave back a portal identity.</summary>
    Identity,

    /// <summary>Something went wrong with a stream: a refusal, no playlist, a failed segment.</summary>
    Problem,

    /// <summary>A source's own hiccup the plugin smoothed over: a panel restart, renumbered segments.</summary>
    Smoothed,

    /// <summary>A channel check ("Revisar canales en vivo", or an event's before its start).</summary>
    Check,
}

/// <summary>One line of the live activity: when, what kind, about which channel, and what happened.</summary>
public sealed record LiveActivityEntry(DateTimeOffset At, LiveActivityKind Kind, string Channel, string Text);

/// <summary>
/// The last <see cref="Capacity"/> things that happened to live channels, in memory only (from the BBC and Pluto TV
/// plugins' activity logs): the "En vivo ahora" page shows them, so a question like "why did that channel stop" doesn't
/// need the server's log. Starts empty after a restart.
/// </summary>
public static class LiveActivity
{
    /// <summary>How many entries are kept.</summary>
    public const int Capacity = 300;

    private static readonly LinkedList<LiveActivityEntry> Entries = new();
    private static readonly object Gate = new();

    /// <summary>Adds an entry now.</summary>
    public static void Add(LiveActivityKind kind, string channel, string text) => Add(new LiveActivityEntry(DateTimeOffset.UtcNow, kind, channel, text));

    /// <summary>Adds an entry.</summary>
    public static void Add(LiveActivityEntry entry)
    {
        Metrics.PortalitoMetrics.Count("portalito_live_activity_total", ("kind", entry.Kind.ToString().ToLowerInvariant()));
        lock (Gate)
        {
            Entries.AddFirst(entry);
            while (Entries.Count > Capacity)
            {
                Entries.RemoveLast();
            }
        }
    }

    /// <summary>The entries, newest first.</summary>
    public static IReadOnlyList<LiveActivityEntry> Recent()
    {
        lock (Gate)
        {
            return Entries.ToList();
        }
    }

    /// <summary>Forgets every entry (tests).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
        }
    }
}
