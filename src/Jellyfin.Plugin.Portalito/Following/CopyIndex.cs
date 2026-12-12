using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// Finds the other copies of a movie or an episode on the server (<see cref="WatchShare"/>).
/// <list type="bullet">
/// <item>A movie's: the movies with its portal id (the same title in another of the plugin's libraries) or its TMDB id
/// (another copy the portal has, or one in a local library).</item>
/// <item>An episode's: the episodes with its portal id, and the episode with the same season and number in every copy
/// of its show -- the series with the show's portal id, and the ones with its TMDB id. Two copies told only by the
/// TMDB id may number the show differently (one long season on one side, two on the other): a season is matched by
/// number only when both copies hold the seasons before it with the same last episode, else its episodes have no
/// twin there.</item>
/// </list>
/// A show of the plugin keeps its TMDB id in its <c>tvshow.nfo</c>, not as a provider id (so no internet source acts on
/// it): those are read into a table, rebuilt when older than <see cref="KeptFor"/>.
/// </summary>
public sealed class CopyIndex
{
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _library;
    private readonly IApplicationPaths _paths;
    private readonly LocalTitles _titles;
    private readonly object _gate = new();
    private (DateTime At, Dictionary<string, List<Guid>> ByTmdb, Dictionary<Guid, string> Tmdb)? _shows;
    private readonly ConcurrentDictionary<Guid, (DateTime At, IReadOnlyList<(Guid Series, bool SameShow)> Copies)> _showCopies = new();
    private readonly ConcurrentDictionary<Guid, (DateTime At, IReadOnlyDictionary<(int Season, int Number), IReadOnlyList<BaseItem>> Episodes, IReadOnlyDictionary<int, int> Last)> _layouts = new();

    public CopyIndex(ILibraryManager library, IApplicationPaths paths, LocalTitles titles)
    {
        _library = library;
        _paths = paths;
        _titles = titles;
    }

    /// <summary>
    /// The library copies that carry the portal id of a channel's own item (found by one query; not their copies in
    /// turn, which <see cref="Of"/> adds by reading each show's layout). None for anything but a channel item.
    /// </summary>
    public IReadOnlyList<BaseItem> DirectOf(BaseItem item)
        => item.SourceType == SourceType.Channel && ChannelPortalId(item.GetBaseItemKind(), item.ExternalId) is { } portalId
            ? WithProviderId(item.GetBaseItemKind(), FollowFiles.ProviderKey, portalId).Where(copy => copy.SourceType != SourceType.Channel).ToList()
            : Array.Empty<BaseItem>();

    /// <summary>The other copies of <paramref name="item"/> (a movie or an episode); none for anything else.</summary>
    public IReadOnlyList<BaseItem> Of(BaseItem item)
    {
        var found = new Dictionary<Guid, BaseItem>();
        void Add(IEnumerable<BaseItem> items)
        {
            foreach (var other in items)
            {
                if (!other.Id.Equals(item.Id) && other.GetBaseItemKind() == item.GetBaseItemKind())
                {
                    // The library's own instance of it, not the one this query made: Jellyfin answers a title's
                    // watch data from the instance it holds, and a save only refreshes the instance it was given
                    // (saved on a query's copy, the mark was in the database and in lists but the title's own page
                    // kept showing it unwatched). One the library no longer has is gone (a cached list may hold it).
                    if (_library.GetItemById(other.Id) is { } held)
                    {
                        found[other.Id] = held;
                    }
                }
            }
        }

        var kind = item.GetBaseItemKind();
        if (item.SourceType == SourceType.Channel && ChannelPortalId(kind, item.ExternalId) is { } portalId)
        {
            // The channel's own item of a title (played from the channel's folders, a search result): it carries no
            // provider id, only the portal's id in its channel id. Its copies are the library copies with that id, and
            // theirs (the same episode in the show's other copies, a local file).
            var direct = WithProviderId(kind, FollowFiles.ProviderKey, portalId);
            Add(direct);
            foreach (var inLibrary in direct.Where(d => d.SourceType != SourceType.Channel))
            {
                Add(Of(inLibrary));
            }

            return found.Values.ToList();
        }

        if (kind is BaseItemKind.Movie)
        {
            Add(WithProviderId(kind, FollowFiles.ProviderKey, item.GetProviderId(FollowFiles.ProviderKey)));
            Add(WithProviderId(kind, MetadataProvider.Tmdb.ToString(), LocalTitles.Canonical(item.GetProviderId(MetadataProvider.Tmdb))));
        }
        else if (item is Episode episode)
        {
            // By number: not a file that holds two episodes (it is neither of them alone). The copies of a portal
            // episode in other libraries are in the copies of its show (same portal id), so no search by the
            // episode's own id is needed when it has a show.
            if (episode.Series is { } series && episode.ParentIndexNumber is { } season && episode.IndexNumber is { } number && episode.IndexNumberEnd is null)
            {
                foreach (var (show, sameShow) in ShowCopies(series))
                {
                    // Specials are numbered differently by nearly every source: only within the same portal show.
                    if (sameShow || (season != 0 && NumberedAlike(Layout(series.Id).Last, Layout(show).Last, season)))
                    {
                        Add(Twins(show, season, number));
                    }
                }
            }
            else
            {
                // No show or no number, or a file of two episodes: only the copies with its own portal id.
                Add(WithProviderId(kind, FollowFiles.ProviderKey, item.GetProviderId(FollowFiles.ProviderKey)));
            }
        }

        return found.Values.ToList();
    }

    /// <summary>The portal id a channel item's library copies carry: a movie's content id, an episode's own id; null for anything else.</summary>
    internal static string? ChannelPortalId(BaseItemKind kind, string? externalId)
        => !Catalog.VodItemId.TryParse(externalId, out var id) ? null
            : kind is BaseItemKind.Movie && id.Kind is Catalog.VodItemKind.Movie ? id.Primary
            : kind is BaseItemKind.Episode && id.Kind is Catalog.VodItemKind.Episode ? id.Secondary
            : null;

    private IReadOnlyList<BaseItem> WithProviderId(BaseItemKind kind, string provider, string? id)
        => id is { Length: > 0 }
            ? _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { kind },
                HasAnyProviderId = new Dictionary<string, string>(StringComparer.Ordinal) { [provider] = id },
                Recursive = true,
            })
            : Array.Empty<BaseItem>();

    /// <summary>
    /// Whether two copies of a show can be matched by number in <paramref name="season"/>: each earlier season that
    /// both hold ends at the same episode on both.
    /// </summary>
    internal static bool NumberedAlike(IReadOnlyDictionary<int, int> one, IReadOnlyDictionary<int, int> other, int season)
        => one.All(s => s.Key >= season || !other.TryGetValue(s.Key, out var last) || last == s.Value);

    /// <summary>
    /// The episodes of <paramref name="show"/> numbered <paramref name="season"/>x<paramref name="number"/>: from the
    /// kept layout, or asked now when it has none (an episode that arrived after the layout was kept).
    /// </summary>
    private IEnumerable<BaseItem> Twins(Guid show, int season, int number)
        => Layout(show).Episodes.TryGetValue((season, number), out var kept)
            ? kept
            : _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = new[] { show },
                ParentIndexNumber = season,
                IndexNumber = number,
                Recursive = true,
            }).Where(e => e is Episode { IndexNumberEnd: null });

    /// <summary>
    /// A series' episodes by season and number (not specials' order, not two-episode files) and the last episode number
    /// of each season (specials left out); kept for <see cref="KeptFor"/>: marking a show watched asks once per episode.
    /// </summary>
    private (IReadOnlyDictionary<(int Season, int Number), IReadOnlyList<BaseItem>> Episodes, IReadOnlyDictionary<int, int> Last) Layout(Guid series)
    {
        if (_layouts.TryGetValue(series, out var held) && DateTime.UtcNow - held.At < KeptFor)
        {
            return (held.Episodes, held.Last);
        }

        var all = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, AncestorIds = new[] { series }, Recursive = true })
            .Where(e => e.ParentIndexNumber is not null && e.IndexNumber is not null)
            .ToList();
        var episodes = all.Where(e => e is Episode { IndexNumberEnd: null })
            .GroupBy(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<BaseItem>)g.ToList());

        var last = all.Where(e => e.ParentIndexNumber > 0)
            .GroupBy(e => e.ParentIndexNumber!.Value)
            .ToDictionary(g => g.Key, g => g.Max(e => (e as Episode)?.IndexNumberEnd ?? e.IndexNumber!.Value));
        _layouts[series] = (DateTime.UtcNow, episodes, last);
        return (episodes, last);
    }

    /// <summary>
    /// The other series that are <paramref name="series"/>: the ones with its portal id (the same show: numbered the
    /// same) and the ones with its TMDB id. Kept for <see cref="KeptFor"/>: marking a show watched asks once per episode.
    /// </summary>
    private IReadOnlyList<(Guid Series, bool SameShow)> ShowCopies(Series series)
    {
        if (_showCopies.TryGetValue(series.Id, out var held) && DateTime.UtcNow - held.At < KeptFor)
        {
            return held.Copies;
        }

        var copies = new Dictionary<Guid, bool>();
        foreach (var same in WithProviderId(BaseItemKind.Series, FollowFiles.ProviderKey, series.GetProviderId(FollowFiles.ProviderKey)))
        {
            copies[same.Id] = true;
        }

        var shows = Shows();
        var tmdb = LocalTitles.Canonical(series.GetProviderId(MetadataProvider.Tmdb)) ?? shows.Tmdb.GetValueOrDefault(series.Id);
        if (tmdb is not null)
        {
            foreach (var id in WithProviderId(BaseItemKind.Series, MetadataProvider.Tmdb.ToString(), tmdb).Select(s => s.Id)
                         .Concat(shows.ByTmdb.GetValueOrDefault(tmdb) ?? new List<Guid>()))
            {
                copies.TryAdd(id, false);
            }
        }

        copies.Remove(series.Id);
        var list = copies.Select(c => (c.Key, c.Value)).ToList();
        _showCopies[series.Id] = (DateTime.UtcNow, list);
        return list;
    }

    /// <summary>The plugin's shows by the TMDB id their <c>tvshow.nfo</c> keeps.</summary>
    private (Dictionary<string, List<Guid>> ByTmdb, Dictionary<Guid, string> Tmdb) Shows()
    {
        lock (_gate)
        {
            if (_shows is { } held && DateTime.UtcNow - held.At < KeptFor)
            {
                return (held.ByTmdb, held.Tmdb);
            }

            var byTmdb = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
            var tmdb = new Dictionary<Guid, string>();
            // Only the plugin's libraries are read (not every series on the server, the channel's included).
            var libraries = Plugin.Instance?.Configuration is { } config
                ? _library.GetVirtualFolders()
                    .Where(f => (f.Locations ?? Array.Empty<string>()).Any(l => FollowPlaybackFilter.IsMirrored(config, _paths.DataPath, Path.Combine(l, "x"))))
                    .Select(f => Guid.TryParse(f.ItemId, out var id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty)
                    .ToArray()
                : Array.Empty<Guid>();
            if (libraries.Length > 0)
            {
                foreach (var series in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, AncestorIds = libraries, Recursive = true }))
                {
                    // "tmdb:s:1396" -> "1396"
                    if (_titles.MirrorKey(series) is { } key)
                    {
                        var id = key[(key.LastIndexOf(':') + 1)..];
                        tmdb[series.Id] = id;
                        if (!byTmdb.TryGetValue(id, out var list))
                        {
                            byTmdb[id] = list = new List<Guid>();
                        }

                        list.Add(series.Id);
                    }
                }
            }

            _shows = (DateTime.UtcNow, byTmdb, tmdb);
            return (byTmdb, tmdb);
        }
    }
}
