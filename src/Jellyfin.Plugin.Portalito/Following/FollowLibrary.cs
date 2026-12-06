using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// One library the plugin writes itself: its name and kind, the marker file that tells its folder is the plugin's,
/// whether it's hidden from users' menus, and the item types whose internet metadata/image fetchers are turned off.
/// </summary>
/// <remarks>
/// A null <see cref="Type"/> is a mixed library (movies and series together). <see cref="OnlyFor"/> makes it one user's
/// own: kept out of everyone else's library list and home rows (<c>MyMediaExcludes</c>; never <c>LatestItemExcludes</c>,
/// which would drop channel titles from their Continue Watching).
/// </remarks>
public sealed record MirrorLibrarySpec(string Name, CollectionTypeOptions? Type, string MarkerFile, bool Hidden, IReadOnlyList<string> ItemTypes, Guid? OnlyFor = null);

/// <summary>
/// A library the plugin writes itself -- by default the "Portalito · Siguiendo" library: where its folder is, creating
/// it, and keeping it out of every user's menus while still feeding their Next Up. Verified in Jellyfin 10.11's source:
/// the per-user "My Media" exclusion (<c>MyMediaExcludes</c>) is read only when listing a user's libraries
/// (<c>UserViewManager.GetUserViews</c>); Next Up (<c>TVSeriesManager</c>) and Continue Watching skip only
/// <c>LatestItemExcludes</c>, which is never touched here. The "Novedades" libraries (<see cref="Recent.RecentLibraries"/>)
/// use the same code with a visible spec.
/// </summary>
public sealed class FollowLibrary
{
    public const string Name = "Portalito · Siguiendo";

    /// <summary>The "Siguiendo" library: hidden, TV, recognized by <see cref="FollowFiles.MarkerFile"/>.</summary>
    public static readonly MirrorLibrarySpec Siguiendo = new(Name, CollectionTypeOptions.tvshows, FollowFiles.MarkerFile, Hidden: true, new[] { "Series", "Season", "Episode" });

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ILogger _logger;
    private readonly MirrorLibrarySpec _spec;

    public FollowLibrary(ILibraryManager library, IUserManager users, ILogger logger, MirrorLibrarySpec? spec = null)
    {
        _library = library;
        _users = users;
        _logger = logger;
        _spec = spec ?? Siguiendo;
    }

    /// <summary>The library's folder: the configured one, else <c>portalito/siguiendo</c> under Jellyfin's data folder.</summary>
    public static string Root(PluginConfiguration config, string dataPath)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(config.FollowLibraryPath)
            ? Path.Combine(dataPath, "portalito", "siguiendo")
            : config.FollowLibraryPath.Trim());

    /// <summary>Whether <paramref name="path"/> is a file inside the library folder <paramref name="root"/>.</summary>
    public static bool Contains(string root, string? path)
        => path is not null
           && path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>
    /// The library's top folder, creating the library first if no library points at <paramref name="root"/>. It's a
    /// TV library that reads only the files the plugin writes: no internet metadata or image fetchers (titles,
    /// numbering and posters come from the .nfo and image files), no trickplay or chapter images (they'd pull whole
    /// remote streams through ffmpeg), no file watcher.
    /// </summary>
    /// <remarks>
    /// Call it once the folder has files: Jellyfin gives an empty library folder no item ("is inaccessible or empty,
    /// skipping", measured 2026-10-01), so a library created empty is re-indexed here once there's something in it.
    /// </remarks>
    public async Task<Folder?> EnsureAsync(string root)
    {
        if (FindByPath(root) is not { } existing)
        {
            _logger.LogInformation("Creating the {Library} library at {Root}", _spec.Name, root);
            await _library.AddVirtualFolder(_spec.Name, _spec.Type, Options(root, _spec.ItemTypes), refreshLibrary: false).ConfigureAwait(false);
        }
        else if (!string.Equals(existing.Name, _spec.Name, StringComparison.Ordinal) && Rename(existing.Name, _spec.Name))
        {
            await AfterRenameAsync().ConfigureAwait(false);
        }

        if (Find(root) is { } library)
        {
            return library;
        }

        await _library.ValidateTopLibraryFolders(CancellationToken.None).ConfigureAwait(false);
        return Find(root);
    }

    /// <summary>
    /// Scans just this library. A library's top folder (<see cref="CollectionFolder"/>) holds no items itself -- its
    /// <c>ValidateChildrenInternal</c> does nothing -- so this walks its physical folders, as Jellyfin's own "scan this
    /// library" does (<c>ProviderManager.RefreshCollectionFolderChildren</c>). A library just created has none yet; the
    /// top-level validation that creates them runs first in that case.
    /// </summary>
    public async Task ScanAsync(Folder library, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        if (library is not CollectionFolder collection)
        {
            await library.ValidateChildren(new Progress<double>(), new MetadataRefreshOptions(directoryService), cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var physical = collection.GetPhysicalFolders().ToList();
        if (physical.Count == 0)
        {
            await _library.ValidateTopLibraryFolders(cancellationToken).ConfigureAwait(false);
            physical = (_library.GetItemById(collection.Id) as CollectionFolder ?? collection).GetPhysicalFolders().ToList();
        }

        if (physical.Count == 0)
        {
            _logger.LogWarning("Jellyfin has no folder item for the {Library} library yet; its files are picked up by the next library scan", _spec.Name);
        }

        var options = new MetadataRefreshOptions(directoryService);
        foreach (var folder in physical)
        {
            await folder.RefreshMetadata(options, cancellationToken).ConfigureAwait(false);
            await folder.ValidateChildren(new Progress<double>(), options, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Why <paramref name="root"/> can't be the library's folder, or null when it can. It must be the plugin's own: not a
    /// file-system root, not inside, around or equal to another library's folder (the sync would adopt and hide that
    /// library, and force-transcode it), and either new, empty, or already holding the spec's marker file.
    /// </summary>
    public string? RootProblem(string root)
    {
        var full = root.TrimEnd(Path.DirectorySeparatorChar);
        if (full.Length == 0 || string.Equals(Path.GetPathRoot(root)?.TrimEnd(Path.DirectorySeparatorChar), full, StringComparison.Ordinal))
        {
            return "it is the root of the file system";
        }

        var ours = File.Exists(Path.Combine(root, _spec.MarkerFile));
        foreach (var folder in _library.GetVirtualFolders())
        {
            foreach (var location in folder.Locations.Select(l => Path.GetFullPath(l).TrimEnd(Path.DirectorySeparatorChar)))
            {
                var same = string.Equals(location, full, StringComparison.Ordinal);
                if ((same && !ours) || (!same && (Contains(location, full) || Contains(full, location))))
                {
                    return $"it overlaps the library \"{folder.Name}\" ({location})";
                }
            }
        }

        return Directory.Exists(root) && !ours && Directory.EnumerateFileSystemEntries(root).Any()
            ? "it already holds files that aren't the plugin's"
            : null;
    }

    /// <summary>
    /// Removes a library of this spec left on another folder after its path setting changed (recognized by the spec's
    /// marker file): left alone it would stay, stale -- a hidden "Siguiendo" one would feed Next Up twice. Its files stay
    /// on disk. Returns the names removed.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveStaleAsync(string root)
    {
        var full = root.TrimEnd(Path.DirectorySeparatorChar);
        var stale = _library.GetVirtualFolders()
            .Where(f => f.Locations.Any(l => File.Exists(Path.Combine(l, _spec.MarkerFile)))
                        && !f.Locations.Any(l => string.Equals(Path.GetFullPath(l).TrimEnd(Path.DirectorySeparatorChar), full, StringComparison.Ordinal)))
            .Select(f => f.Name)
            .ToList();
        foreach (var name in stale)
        {
            _logger.LogInformation("Removing the library {Library}, left on the previous folder", name);
            await _library.RemoveVirtualFolder(name, refreshLibrary: false).ConfigureAwait(false);
        }

        return stale;
    }

    /// <summary>
    /// Points every season and episode at its series' current key. Jellyfin lists a series' seasons and episodes by the
    /// series key each of them stored (<c>SeriesPresentationUniqueKey</c>), and only updates it when that season or
    /// episode is itself refreshed. With automatic series grouping on (Jellyfin's default) a series' key follows its
    /// first watch-data id, so giving the shows a Custom id (0.1.1.6) changed every key while their episodes kept the
    /// old one: the series listed no episodes, and jellyfin-web -- which plays an episode from its series' list -- failed
    /// with "Unable to find a valid media source to play" (production, 2026-10-02). Returns how many were fixed.
    /// </summary>
    public async Task<int> RepairSeriesKeysAsync(Folder library, CancellationToken cancellationToken)
    {
        var fixedCount = 0;
        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Season, Jellyfin.Data.Enums.BaseItemKind.Episode },
            AncestorIds = new[] { library.Id },
        });
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (item)
            {
                case MediaBrowser.Controller.Entities.TV.Episode episode when episode.FindSeriesPresentationUniqueKey() is { Length: > 0 } key && key != episode.SeriesPresentationUniqueKey:
                    episode.SeriesPresentationUniqueKey = key;
                    break;
                case MediaBrowser.Controller.Entities.TV.Season season when season.FindSeriesPresentationUniqueKey() is { Length: > 0 } key && key != season.SeriesPresentationUniqueKey:
                    season.SeriesPresentationUniqueKey = key;
                    break;
                default:
                    continue;
            }

            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            fixedCount++;
        }

        return fixedCount;
    }

    /// <summary>
    /// <see cref="Find"/>, after giving the library the spec's name if it has another one (a library renamed in a later
    /// version, or a user's "Para ti" after the user was renamed).
    /// </summary>
    public async Task<Folder?> FindNamedAsync(string root)
    {
        if (FindByPath(root) is { } existing && !string.Equals(existing.Name, _spec.Name, StringComparison.Ordinal) && Rename(existing.Name, _spec.Name))
        {
            await AfterRenameAsync().ConfigureAwait(false);
        }

        return Find(root);
    }

    /// <summary>The library's top folder, if a library points at <paramref name="root"/> and Jellyfin has indexed it.</summary>
    public Folder? Find(string root)
        => FindByPath(root)?.ItemId is { Length: > 0 } id && Guid.TryParse(id, out var guid) ? _library.GetItemById(guid) as Folder : null;

    /// <summary>
    /// Keeps a hidden spec's library out of every user's menus (My Media) and lets everyone who can open the Portalito
    /// channel read it -- a user limited to some libraries otherwise wouldn't get its episodes in Next Up. A visible
    /// spec's library is only shared. Returns how many users changed. Users added later are covered on the next run.
    /// </summary>
    public async Task<int> HideAndShareAsync(Guid libraryId, Guid channelId)
    {
        var changed = 0;
        foreach (var user in AllUsers(_users))
        {
            var dirty = false;
            var hidden = user.GetPreferenceValues<Guid>(PreferenceKind.MyMediaExcludes);
            if (_spec.OnlyFor is { } owner)
            {
                // Someone else's "Para ti": out of this user's library list and home rows. The owner's own: in both.
                var others = user.Id != owner;
                dirty |= Exclude(user, PreferenceKind.MyMediaExcludes, libraryId, others);

                // Never in LatestItemExcludes (taken out where an earlier version put it): a non-empty list makes
                // Jellyfin's Continue Watching keep only items under the user's libraries, which drops every channel
                // title (verified 2026-12-06: an in-progress channel movie came back once the list was empty). The
                // library is already out of their home rows -- those come from the user's views, which leave out
                // MyMediaExcludes -- and its titles are blocked by tag below.
                dirty |= Exclude(user, PreferenceKind.LatestItemExcludes, libraryId, false);

                // Its titles too (search, genres, people): each carries its owner's tag, blocked for everyone else.
                var tags = user.GetPreference(PreferenceKind.BlockedTags);
                var tag = OwnerTag(owner);
                if (tags.Contains(tag, StringComparer.OrdinalIgnoreCase) != others)
                {
                    user.SetPreference(PreferenceKind.BlockedTags, others ? tags.Append(tag).ToArray() : tags.Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)).ToArray());
                    dirty = true;
                }

                hidden = user.GetPreferenceValues<Guid>(PreferenceKind.MyMediaExcludes);
            }
            else if (_spec.Hidden && !hidden.Contains(libraryId))
            {
                user.SetPreference(PreferenceKind.MyMediaExcludes, hidden.Append(libraryId).ToArray());
                dirty = true;
            }

            var seesChannel = user.HasPermission(PermissionKind.EnableAllChannels)
                              || user.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Contains(channelId);
            var folders = user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders);
            if (seesChannel && (_spec.OnlyFor is null || _spec.OnlyFor == user.Id) && !user.HasPermission(PermissionKind.EnableAllFolders) && !folders.Contains(libraryId))
            {
                user.SetPreference(PreferenceKind.EnabledFolders, folders.Append(libraryId).ToArray());
                dirty = true;
            }

            // Someone who can't open the channel mustn't reach its series through this library either: one who sees
            // every library would otherwise find them in search and play them. Every mirrored show carries
            // FollowFiles.HiddenTag, and Jellyfin hides an item whose own or inherited tags are blocked
            // (BaseItem.IsVisibleViaTags, InternalItemsQuery.ExcludeInheritedTags).
            var blocked = user.GetPreference(PreferenceKind.BlockedTags);
            var shouldBlock = BlockTag(seesChannel, blocked);
            if (shouldBlock is { } updated)
            {
                user.SetPreference(PreferenceKind.BlockedTags, updated);
                dirty = true;
            }

            if (dirty)
            {
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
                changed++;
            }
        }

        return changed;
    }

    /// <summary>The tag a user's "Para ti" titles carry: <c>portalito-parati-&lt;user id&gt;</c>.</summary>
    public static string OwnerTag(Guid owner) => "portalito-parati-" + owner.ToString("N", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Puts <paramref name="libraryId"/> in (or takes it out of) one of a user's exclusion lists; whether it changed.</summary>
    private static bool Exclude(User user, PreferenceKind kind, Guid libraryId, bool excluded)
    {
        var list = user.GetPreferenceValues<Guid>(kind);
        if (list.Contains(libraryId) == excluded)
        {
            return false;
        }

        user.SetPreference(kind, excluded ? list.Append(libraryId).ToArray() : list.Where(id => id != libraryId).ToArray());
        return true;
    }

    /// <summary>
    /// A user's blocked tags with <see cref="FollowFiles.HiddenTag"/> added (they can't open the channel) or removed (they
    /// can now); null when nothing changes.
    /// </summary>
    public static string[]? BlockTag(bool seesChannel, string[] blocked)
    {
        var has = blocked.Contains(FollowFiles.HiddenTag, StringComparer.OrdinalIgnoreCase);
        return (seesChannel, has) switch
        {
            (false, false) => blocked.Append(FollowFiles.HiddenTag).ToArray(),
            (true, true) => blocked.Where(t => !string.Equals(t, FollowFiles.HiddenTag, StringComparison.OrdinalIgnoreCase)).ToArray(),
            _ => null,
        };
    }

    /// <summary>
    /// Every user. Jellyfin renamed this within 10.11 (the <c>Users</c> property of 10.11.0, which this plugin builds
    /// against, is <c>GetUsers()</c> by 10.11.11), so calling either directly breaks on the other: resolve it at run time.
    /// </summary>
    public static IReadOnlyList<User> AllUsers(IUserManager users)
    {
        var type = typeof(IUserManager);
        var value = type.GetMethod("GetUsers", Type.EmptyTypes) is { } method
            ? method.Invoke(users, null)
            : type.GetProperty("Users")?.GetValue(users);
        return value is IEnumerable<User> list ? list.ToList() : Array.Empty<User>();
    }

    private static LibraryOptions Options(string root, IReadOnlyList<string> itemTypes)
    {
        var noFetchers = itemTypes
            .Select(type => new TypeOptions { Type = type, MetadataFetchers = Array.Empty<string>(), ImageFetchers = Array.Empty<string>() })
            .ToArray();
        return new LibraryOptions
        {
            PathInfos = new[] { new MediaPathInfo(root) },
            TypeOptions = noFetchers,
            EnableRealtimeMonitor = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableEmbeddedTitles = false,
            SaveLocalMetadata = false,
            AutomaticRefreshIntervalDays = 0,
        };
    }

    /// <summary>
    /// Renames a library the way Jellyfin's own "rename library" does: its folder under the server's library root moves
    /// to the new name (the library's titles, watch state and settings stay). Not when another library already has the
    /// name, or the move fails; false then, and the library keeps its old name until the next run.
    /// </summary>
    private bool Rename(string from, string to)
    {
        try
        {
            var views = _library.GetUserRootFolder().Path;
            string source = Path.Combine(views, from), target = Path.Combine(views, to);
            if (!Directory.Exists(source) || Directory.Exists(target) || _library.GetVirtualFolders().Any(f => string.Equals(f.Name, to, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            Directory.Move(source, target);
            _logger.LogInformation("Renamed the library {From} to {To}", from, to);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't rename the library {From} to {To}; trying again on the next run", from, to);
            return false;
        }
    }

    /// <summary>
    /// What Jellyfin's own rename does after moving the folder: drops its cached library folders, then reindexes the top
    /// folders so the library is known under its new name. The server's list of libraries keeps the old one in memory
    /// otherwise (both names listed until the next library change, measured on the test server).
    /// </summary>
    private async Task AfterRenameAsync()
    {
        Interlocked.Exchange(ref _renamed, 1);
        CollectionFolder.OnCollectionFolderChange();
        await _library.ValidateTopLibraryFolders(CancellationToken.None).ConfigureAwait(false);
    }

    private static int _renamed;

    /// <summary>Whether a library was renamed since this was last asked (and forgets it): a library scan should follow.</summary>
    public static bool TakeRenamed() => Interlocked.Exchange(ref _renamed, 0) == 1;

    private VirtualFolderInfo? FindByPath(string root)
        => _library.GetVirtualFolders().FirstOrDefault(f => f.Locations.Any(l => string.Equals(
            Path.GetFullPath(l).TrimEnd(Path.DirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.Ordinal)));
}
