using Jellyfin.Plugin.Portalito.Events;
using Jellyfin.Plugin.Portalito.Live;

namespace Jellyfin.Plugin.Portalito.Tv;

/// <summary>An event as the TV app reads it: its channel's item to play, and which of that item's pictures to ask Jellyfin for.</summary>
public sealed record TvEvent(string Title, string? Subtitle, DateTimeOffset Start, DateTimeOffset End, Guid ItemId, string? ImageType, string? ImageTag);

/// <summary>A main channel as the TV app reads it: its item to play, the programme on now when the guide says, and its picture.</summary>
public sealed record TvLiveChannel(Guid ItemId, string Name, string? Program, string? ImageType, string? ImageTag);

/// <summary>What <c>GET /Portalito/Tv/Home</c> answers. <see cref="TvHome.Version"/> goes up only when a field changes meaning.</summary>
public sealed record TvHomeAnswer(int Version, DateTimeOffset Now, string? Notice, IReadOnlyList<TvEvent> Events, IReadOnlyList<TvLiveChannel> Live);

/// <summary>What goes in the TV app's home, from what the plugin already keeps: nothing here opens a stream or asks a source.</summary>
public static class TvHome
{
    /// <summary>The answer's version.</summary>
    public const int Version = 1;

    /// <summary>The most events in an answer.</summary>
    public const int MaxEvents = 20;

    /// <summary>The longest notice sent: a TV shows it in a line or two.</summary>
    public const int MaxNotice = 200;

    /// <summary>
    /// The events of <paramref name="all"/> for <paramref name="userName"/> that haven't ended at <paramref name="now"/>,
    /// soonest first, whatever their lead: the TV counts down to them.
    /// </summary>
    public static IReadOnlyList<FeaturedEvent> Upcoming(IEnumerable<FeaturedEvent> all, DateTimeOffset now, string userName)
        => all
            .Where(e => now < e.End && e.IsFor(userName))
            .OrderBy(e => e.Start)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>The channels of <paramref name="mains"/> the last checks don't say are failing or hidden.</summary>
    public static IReadOnlyList<LiveChannelFile> Working(IEnumerable<LiveChannelFile> mains, IReadOnlyDictionary<string, LiveCheckEntry> checks)
        => mains.Where(m => !checks.TryGetValue(m.Code, out var e) || (!e.Hidden && e.Failures == 0)).ToList();

    /// <summary>The administrator's notice on one line, at most <see cref="MaxNotice"/> characters; null when there's none.</summary>
    public static string? Notice(string? configured)
    {
        var text = string.Join(' ', (configured ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text.Length <= MaxNotice ? text : text[..(MaxNotice - 1)].TrimEnd() + "\u2026";
    }
}
