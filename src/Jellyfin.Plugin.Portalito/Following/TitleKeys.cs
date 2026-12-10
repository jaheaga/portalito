using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Tells which copies are the same title: a movie or series gets the keys that name it, and two copies that share a key
/// are one title. A portal title is told by its portal id and by its name and year (a channel show and a library copy
/// don't share an id; a library copy is also known by the portal's name its folder keeps). With
/// <c>LocalDuplicateLibraries</c> set, a copy in one of the plugin's libraries also carries its TMDB key and a local
/// copy carries the keys <see cref="LocalTitles"/> holds for it, so a local copy is told from the portal's. Anything
/// else -- another library's titles, episodes, people -- has no keys and is never joined to anything.
/// </summary>
public sealed class TitleKeys
{
    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly LocalTitles _local;

    public TitleKeys(ILibraryManager library, IApplicationPaths paths, LocalTitles local)
    {
        _library = library;
        _paths = paths;
        _local = local;
    }

    /// <summary>One title's keys and where its copy is: a library of the plugin, a local library, or (neither) the channel.</summary>
    public sealed record Title(IReadOnlyList<string> Keys, bool InLibrary = false, bool Local = false)
    {
        /// <summary>A title that is nobody's copy.</summary>
        public static readonly Title None = new(Array.Empty<string>());
    }

    /// <summary>
    /// Whether a local copy and a portal copy are the same title: they share a key, and they aren't known to TMDB as two
    /// titles (a local copy goes by many names, and another film of the same year can go by one of them).
    /// </summary>
    internal static bool Same(Title local, Title portal)
    {
        static IEnumerable<string> Tmdb(Title title) => title.Keys.Where(k => k.StartsWith("tmdb:", StringComparison.Ordinal));
        var mine = Tmdb(local).ToList();
        var theirs = Tmdb(portal).ToList();
        return mine.Count > 0 && theirs.Count > 0
            ? mine.Any(theirs.Contains)
            : local.Keys.Any(portal.Keys.Contains);
    }

    /// <summary>The keys of the items of one answer (the channel and the local titles are looked up once for all of them).</summary>
    public TitleScope Scope(Configuration.PluginConfiguration config)
        => new(this, config, Channels.FeaturedSortFilter.ChannelId(_library), _local.Current(config));

    /// <summary>What one answer's items are told by.</summary>
    public sealed class TitleScope
    {
        private readonly TitleKeys _owner;
        private readonly Configuration.PluginConfiguration _config;
        private readonly Guid _channel;

        internal TitleScope(TitleKeys owner, Configuration.PluginConfiguration config, Guid channel, LocalTitles.Snapshot? local)
        {
            _owner = owner;
            _config = config;
            _channel = channel;
            Local = local;
        }

        /// <summary>The local titles, or null while <c>LocalDuplicateLibraries</c> is empty.</summary>
        public LocalTitles.Snapshot? Local { get; }

        /// <summary>The keys of the movie or series with this id (none for anything else).</summary>
        public Title Of(Guid id) => _owner.Of(id, _config, _channel, Local);
    }

    private Title Of(Guid id, Configuration.PluginConfiguration config, Guid channel, LocalTitles.Snapshot? local)
    {
        if (local is not null && local.Keys.TryGetValue(id, out var own))
        {
            return new Title(own, Local: true);
        }

        // Movies and series only: episodes and seasons share names ("Piloto", "Temporada 1") across shows.
        if (_library.GetItemById(id) is not { } item || item.GetBaseItemKind() is not (BaseItemKind.Movie or BaseItemKind.Series))
        {
            return Title.None;
        }

        string? portalId = null;
        string? portalName = null;
        string? tmdb = null;
        bool inLibrary;
        if (item.ChannelId.Equals(channel) && !channel.Equals(Guid.Empty))
        {
            inLibrary = false;
            if (VodItemId.TryParse(item.ExternalId, out var parsed) && parsed.Kind is VodItemKind.Movie or VodItemKind.Show)
            {
                portalId = parsed.Primary;
            }
        }
        else if (FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, item.Path))
        {
            inLibrary = true;
            var folder = item is Folder ? Path.GetFileName(item.Path) : Path.GetFileName(Path.GetDirectoryName(item.Path));
            portalId = item.GetProviderId("portalito") ?? FollowFiles.ShowIdOfFolder(folder);

            // The folder keeps the portal's own name ("Jack Ryan de Tom Clancy [portalito-…]"), which is what the channel
            // shows, while the library shows TMDB's ("Jack Ryan").
            var tag = folder?.LastIndexOf(" [portalito-", StringComparison.Ordinal) ?? -1;
            portalName = tag > 0 ? folder![..tag] : null;
            tmdb = local is null ? null : _local.MirrorKey(item);
        }
        else
        {
            return Title.None;
        }

        var keys = new List<string>();
        if (portalId is { Length: > 0 })
        {
            keys.Add("id:" + portalId);
        }

        if (tmdb is not null)
        {
            keys.Add(tmdb);
        }

        foreach (var named in new[] { item.Name, portalName })
        {
            if (SearchDedupFilter.NameKey(item.GetBaseItemKind().ToString(), named, item.ProductionYear) is { } name && !keys.Contains(name))
            {
                keys.Add(name);
            }
        }

        return new Title(keys, inLibrary);
    }
}
