using System.Collections.Concurrent;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Removes the plugin's home-screen libraries nobody wants any more (<see cref="RecentLibraries.Stale"/>: switched off,
/// dropped from the custom list, or left on a moved folder): the library, its folder of .strm/.nfo files and its store.
/// Runs on save (<see cref="RecentTrigger"/>) and at the start of every sync, so a library switched off disappears right
/// away. Only folders holding one of the plugin's markers are ever touched, and a library of the user's that merely
/// includes such a folder loses just that folder, never itself. Nothing is removed while the plugin isn't configured
/// (settings that failed to load come back as defaults). Watch data of a removed movie that no other library has is
/// lost; series keep theirs (it's keyed by show, shared with "Siguiendo").
/// </summary>
public sealed class LibraryCleaner
{
    // Cleanups run one at a time; and a library is never removed while the sync is writing it (Lock).
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<LibraryCleaner> _logger;

    public LibraryCleaner(ILibraryManager library, IUserManager users, IApplicationPaths paths, ILogger<LibraryCleaner> logger)
    {
        _library = library;
        _users = users;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// The lock for the library with this marker file: the sync holds it while it writes the library, the cleaner while
    /// it removes it, so a library switched off mid-sync is removed once the sync is done with it, not under its feet.
    /// </summary>
    public static SemaphoreSlim Lock(string markerFile) => Locks.GetOrAdd(markerFile, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Whether removing libraries is safe with these settings: the plugin is configured. Settings Jellyfin couldn't load
    /// come back as defaults -- no hosts, no custom libraries -- and must never read as "the user removed them all".
    /// </summary>
    public static bool CanClean(PluginConfiguration config) => !string.IsNullOrWhiteSpace(config.Hosts);

    /// <summary>The users who get a "Para ti" library now (<see cref="ForYouAudience"/>): every plan that can remove libraries must know them.</summary>
    public IReadOnlyList<ForYouUser> ForYouUsers() => ForYouAudience.Users(_users, _library);

    /// <summary>The plugin's library folders on the server: every library location holding a Novedades or category marker.</summary>
    public IReadOnlyList<ExistingLibrary> Existing()
    {
        var found = new List<ExistingLibrary>();
        foreach (var folder in _library.GetVirtualFolders())
        {
            foreach (var location in folder.Locations)
            {
                try
                {
                    if (!Directory.Exists(location))
                    {
                        continue;
                    }

                    found.AddRange(Directory.EnumerateFiles(location, "portalito-*.txt")
                        .Select(Path.GetFileName)
                        .OfType<string>()
                        .Where(RecentLibraries.IsMarker)
                        .Select(marker => new ExistingLibrary(folder.Name, location, marker)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug("Couldn't look into {Location} ({Reason})", location, ex.Message);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Removes every library of ours nobody wants with <paramref name="config"/> (the latest saved settings); returns the
    /// names removed. A failure removing one is logged and the rest go on.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveTurnedOffAsync(PluginConfiguration config)
    {
        if (!CanClean(config))
        {
            _logger.LogDebug("Home-screen libraries: the plugin isn't configured, so nothing is removed");
            return Array.Empty<string>();
        }

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var stale = RecentLibraries.Stale(Existing(), RecentLibraries.Plan(config, _paths.DataPath, ForYouUsers()));
            if (stale.Count == 0)
            {
                return Array.Empty<string>();
            }

            var folders = _library.GetVirtualFolders();
            var forgotten = new HashSet<Guid>();
            var removed = new List<string>();
            foreach (var library in stale.GroupBy(s => s.Name))
            {
                try
                {
                    if (await RemoveAsync(library.Key, library.ToList(), folders.FirstOrDefault(f => f.Name == library.Key)).ConfigureAwait(false) is { } id)
                    {
                        forgotten.Add(id);
                    }

                    removed.Add(library.Key);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Couldn't remove the library {Library}; trying again on the next sync", library.Key);
                }
            }

            try
            {
                // Users' views come from the libraries' parent folder, which caches its children in memory: until it's
                // revalidated a deleted library still shows (until a restart; measured 2026-12-02).
                await _library.ValidateTopLibraryFolders(CancellationToken.None).ConfigureAwait(false);
                await ForgetOrderAsync(forgotten).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Removed libraries may show until the next library scan");
            }

            return removed;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Removes our <paramref name="stale"/> folders of the library <paramref name="name"/>: the whole library when they're
    /// all it has, else only those folders from it (a library of the user's that also lists one of ours stays). Returns
    /// the library's id when the library itself went.
    /// </summary>
    private async Task<Guid?> RemoveAsync(string name, IReadOnlyList<ExistingLibrary> stale, MediaBrowser.Model.Entities.VirtualFolderInfo? folder)
    {
        var locks = stale.Select(s => Lock(s.MarkerFile)).Distinct().ToList();
        foreach (var l in locks)
        {
            await l.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            if (folder is null)
            {
                // Gone from the server meanwhile: only its files are left.
                foreach (var entry in stale)
                {
                    DeleteFiles(entry);
                }

                return null;
            }

            var all = folder.Locations ?? Array.Empty<string>();
            var whole = all.All(location => stale.Any(s => RecentLibraries.SamePath(s.Location, location)));
            if (whole)
            {
                _logger.LogInformation("Removing the library {Library} (turned off in the Portalito settings)", name);
                await _library.RemoveVirtualFolder(name, refreshLibrary: false).ConfigureAwait(false);

                // Without refreshLibrary (a full scan of every library) the library's top folder and its titles stay in
                // the database -- and in users' views -- until the next full scan, even across restarts (measured
                // 2026-12-02). Deleting the item drops it and its titles now; its files are deleted just below.
                if (Guid.TryParse(folder.ItemId, out var id) && _library.GetItemById(id) is { } item)
                {
                    _library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, notifyParentItem: true);
                }
            }
            else
            {
                foreach (var entry in stale)
                {
                    _logger.LogInformation("Removing the Portalito folder {Location} from the library {Library} (turned off in the Portalito settings)", entry.Location, name);
                    _library.RemoveMediaPath(name, entry.Location);
                }
            }

            foreach (var entry in stale)
            {
                DeleteFiles(entry);
            }

            return whole && Guid.TryParse(folder.ItemId, out var gone) ? gone : null;
        }
        finally
        {
            foreach (var l in locks)
            {
                l.Release();
            }
        }
    }

    private void DeleteFiles(ExistingLibrary entry)
    {
        try
        {
            // Only a real folder (not a link to somewhere else) that still holds our marker: it's the plugin's.
            var info = new DirectoryInfo(entry.Location);
            if (info.Exists && info.LinkTarget is null && File.Exists(Path.Combine(entry.Location, entry.MarkerFile)))
            {
                info.Delete(recursive: true);
            }

            var store = Path.Combine(_paths.DataPath, "portalito", RecentLibraries.StoreOf(entry.MarkerFile));
            if (File.Exists(store))
            {
                File.Delete(store);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Couldn't delete the files of {Library} at {Location} ({Reason})", entry.Name, entry.Location, ex.Message);
        }
    }

    /// <summary>Drops removed libraries from users' saved library order, so one switched back on is placed afresh.</summary>
    private async Task ForgetOrderAsync(HashSet<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        foreach (var user in FollowLibrary.AllUsers(_users))
        {
            var ordered = user.GetPreferenceValues<Guid>(PreferenceKind.OrderedViews);
            if (ordered.Any(ids.Contains))
            {
                user.SetPreference(PreferenceKind.OrderedViews, ordered.Where(id => !ids.Contains(id)).ToArray());
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
            }
        }
    }
}
