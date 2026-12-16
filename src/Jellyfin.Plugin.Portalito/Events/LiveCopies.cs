using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;

namespace Jellyfin.Plugin.Portalito.Events;

/// <summary>
/// The "En vivo" library copy of a portal Live TV channel: the same channel as a video of a portal "En vivo" library
/// (<c>&lt;live root&gt;/&lt;folder&gt;/&lt;name&gt; [portalito-&lt;code&gt;].strm</c>, see <see cref="Recent.LiveFiles"/>), whose code is
/// the Live TV channel's external id. Events go on the copy: a Live TV channel is only seen by people with Live TV
/// access, and on a server that keeps it to its owner every other person missed the event (production, 2026-12-16).
/// </summary>
public static class LiveCopies
{
    /// <summary>
    /// The copy files of the channel with <paramref name="code"/> under <paramref name="liveRoot"/>, in folder order: only
    /// portal folders (an IPTV folder, <c>iptv_…</c>, holds other channels under <c>x</c> codes).
    /// </summary>
    public static IReadOnlyList<string> Paths(string liveRoot, string code)
    {
        if (string.IsNullOrEmpty(code) || !Directory.Exists(liveRoot) || code.IndexOfAny(new[] { '*', '?', '/', '\\', '[', ']' }) >= 0)
        {
            return Array.Empty<string>();
        }

        var tag = "[portalito-" + code + "]";
        return Directory.EnumerateDirectories(liveRoot)
            .Where(d => !Path.GetFileName(d).StartsWith(Live.IptvLive.FolderPrefix, StringComparison.Ordinal))
            .OrderBy(d => d, StringComparer.Ordinal)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.strm")
                .Where(f => Path.GetFileNameWithoutExtension(f).EndsWith(tag, StringComparison.Ordinal))
                .OrderBy(f => f, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>The library item of <paramref name="channel"/>'s copy, when it's a Live TV channel that has one; else null.</summary>
    public static BaseItem? Of(ILibraryManager library, string liveRoot, BaseItem? channel)
        => channel is LiveTvChannel { ExternalId: { Length: > 0 } code }
            ? Paths(liveRoot, code).Select(p => library.FindByPath(p, false)).FirstOrDefault(i => i is Video)
            : null;
}
