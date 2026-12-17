using System.Globalization;
using System.Xml.Linq;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Live;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// The files of an "En vivo" library: one set per channel, side by side in the library folder (a home-videos library
/// shows sub-folders as folders to browse, so there are none): <c>&lt;name&gt; [portalito-&lt;code&gt;].strm</c> with the
/// channel's never-expiring playlist URL, a <c>.nfo</c> with its name and date, its square card as the primary image
/// (<c>.jpg</c>, what Jellyfin's local image provider reads for a file in a shared folder; the home row's cards are
/// square) and its wide card as the thumb (<c>-thumb.jpg</c>).
/// </summary>
public static class LiveFiles
{
    /// <summary>The image suffix Jellyfin reads as a file's thumb.</summary>
    public const string ThumbSuffix = "-thumb";

    /// <summary>The extension of the empty file that marks a channel whose logo is still to be looked up (its card shows its name meanwhile).</summary>
    public const string RetryLogoExtension = ".logo-pending";

    /// <summary>A channel's file name without extension: its name, tagged with its code (<see cref="FollowFiles.ShowIdOfFolder"/> reads it back).</summary>
    public static string Stem(LiveChannelEntry channel) => FollowFiles.ShowFolder(channel.Name, channel.Code);

    /// <summary>The channel's .strm content: its playlist URL from <paramref name="playUrl"/> (the channel code -> URL).</summary>
    public static string Strm(LiveChannelEntry channel, Func<string, string> playUrl) => playUrl(channel.Code) + "\n";

    /// <summary>
    /// The channel's NFO. <paramref name="added"/> orders the library's "Recently added" row (Jellyfin reads it as the
    /// item's DateCreated): the caller gives each channel its place in the folder (<see cref="RecentPlanner.RankAdded"/>).
    /// </summary>
    public static string Nfo(LiveChannelEntry channel, string folder, DateTime added)
        => FollowFiles.Serialize(new XElement(
            "movie",
            new XElement("title", channel.Name),
            new XElement("plot", "Canal en vivo · " + folder),
            new XElement("genre", "En vivo"),
            new XElement("dateadded", added.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            new XElement("uniqueid", new XAttribute("type", FollowFiles.ProviderKey), new XAttribute("default", "true"), "live-" + channel.Code),

            // Users who can't open the Portalito channel have it blocked (FollowLibrary.HideAndShareAsync).
            new XElement("tag", FollowFiles.HiddenTag)));

    /// <summary>
    /// Takes out of <paramref name="library"/>'s index the photos Jellyfin made of a channel's own card images (seen on
    /// production 2026-12-17: a channel written back into its folder got its square and wide cards listed as photos too,
    /// newest of all, so they led the row). Only the index entries go; the files are the channel's images. Returns how
    /// many.
    /// </summary>
    public static int RemoveCardPhotos(MediaBrowser.Controller.Library.ILibraryManager libraryManager, MediaBrowser.Controller.Entities.BaseItem library)
    {
        var removed = 0;
        foreach (var photo in libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery { IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Photo }, AncestorIds = new[] { library.Id } }))
        {
            var stem = Path.GetFileNameWithoutExtension(photo.Path ?? string.Empty);
            if (stem.EndsWith(ThumbSuffix, StringComparison.Ordinal))
            {
                stem = stem[..^ThumbSuffix.Length];
            }

            if (FollowFiles.ShowIdOfFolder(stem) is not null)
            {
                libraryManager.DeleteItem(photo, new MediaBrowser.Controller.Library.DeleteOptions { DeleteFileLocation = false }, notifyParentItem: true);
                removed++;
            }
        }

        return removed;
    }

    /// <summary>
    /// The files in a library folder that belong to channels no longer listed: any file whose name (without extension
    /// and thumb suffix) carries a channel tag not in <paramref name="wanted"/>. Untagged files (the marker) stay.
    /// </summary>
    public static IEnumerable<string> Stale(IEnumerable<string> fileNames, IReadOnlySet<string> wanted)
        => fileNames.Where(name =>
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            if (stem.EndsWith(ThumbSuffix, StringComparison.Ordinal))
            {
                stem = stem[..^ThumbSuffix.Length];
            }

            return FollowFiles.ShowIdOfFolder(stem) is not null && !wanted.Contains(stem);
        });
}
