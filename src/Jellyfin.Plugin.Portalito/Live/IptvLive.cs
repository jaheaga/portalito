using System.Globalization;
using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Recent;
using Jellyfin.Plugin.Portalito.Xtream;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>
/// The IPTV (Xtream) account's live categories as "En vivo" home-screen libraries: finding a category by the name the
/// settings hold, and its channels as the entries the library's files are written from.
/// </summary>
public static class IptvLive
{
    // What an IPTV channel's code starts with, so it never reads as a portal channel's (the code tags the channel's files).
    private const string CodePrefix = "x";

    /// <summary>
    /// The category called <paramref name="name"/>, compared as a slug (any case, accents and symbols optional: "zona
    /// deportes" finds "⚽ ZONA DEPORTES ⚽"); the first one in the panel's order when several read the same. Null when
    /// there's none.
    /// </summary>
    public static XtreamCategory? Find(IReadOnlyList<XtreamCategory> categories, string name)
    {
        if (!RecentLibraries.HasSlug(name))
        {
            return null;
        }

        var wanted = RecentLibraries.Slug(name);
        return categories.FirstOrDefault(c => RecentLibraries.HasSlug(c.Name) && RecentLibraries.Slug(c.Name) == wanted);
    }

    /// <summary>A channel as a library entry: its code (<see cref="StreamId"/> reads the stream id back), its cleaned name and the panel's icon.</summary>
    public static LiveChannelEntry Entry(XtreamLiveItem channel)
    {
        var clean = ChannelDisplayName.Clean(channel.Name);
        return new LiveChannelEntry(
            CodePrefix + channel.StreamId.ToString(CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(clean) ? channel.Name : clean,
            null,
            channel.Icon);
    }

    private static readonly HashSet<string> QualityWords = new(StringComparer.OrdinalIgnoreCase) { "sd", "hd", "hd+", "fhd", "fhd+", "uhd", "4k" };

    /// <summary>
    /// A cleaned channel name as <see cref="LiveChannelOrder"/> reads names: what comes before the " · " suffix, plus
    /// the suffix's quality ("ESPN 2 · AR HD #2" -> "ESPN 2 HD"). The country and the "#n" of a backup feed would
    /// otherwise make each copy of a channel a channel of its own.
    /// </summary>
    public static string OrderName(string cleanName)
    {
        var at = cleanName.LastIndexOf(" · ", StringComparison.Ordinal);
        if (at <= 0)
        {
            return cleanName;
        }

        var quality = cleanName[(at + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(QualityWords.Contains);
        return string.Join(' ', new[] { cleanName[..at] }.Concat(quality));
    }

    /// <summary>
    /// The Xtream stream id of a channel file of an IPTV "En vivo" library
    /// (<c>iptv_&lt;category&gt;/&lt;name&gt; [portalito-x123].strm</c>, see <see cref="RecentLibraries.IptvLiveFolderName"/>
    /// and <see cref="LiveFiles.Stem"/>); null for any other file -- a portal channel's is in a folder without the
    /// underscore.
    /// </summary>
    public static string? StreamIdOfFile(string? path)
    {
        if (string.IsNullOrEmpty(path)
            || Path.GetFileName(Path.GetDirectoryName(path)) is not { } folder
            || !folder.StartsWith(FolderPrefix, StringComparison.Ordinal)
            || Following.FollowFiles.ShowIdOfFolder(Path.GetFileNameWithoutExtension(path)) is not { } code
            || !code.StartsWith(CodePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var id = code[CodePrefix.Length..];
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    /// <summary>What the folder of every IPTV "En vivo" library starts with (<see cref="RecentLibraries.IptvLiveFolderName"/>).</summary>
    internal const string FolderPrefix = "iptv_";

    /// <summary>The Xtream stream id in a code made by <see cref="Entry"/>.</summary>
    public static string StreamId(string code) => code.StartsWith(CodePrefix, StringComparison.Ordinal) ? code[CodePrefix.Length..] : code;
}
