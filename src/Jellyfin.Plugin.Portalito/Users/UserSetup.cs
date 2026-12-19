using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Users;

/// <summary>
/// What the plugin does to the server's users so the home screen works for everyone (owner decisions 2026-12-06):
/// <list type="bullet">
/// <item>A user just created gets, once, the access the home screen needs (<c>NewUserSetup</c>): every library and
/// channel and no live TV -- a user created without the Portalito channel saw empty libraries -- and their "Para ti"
/// built right away instead of at the next nightly sync.</item>
/// <item>Every user is hidden from the sign-in screen once (<c>HideUsersFromLogin</c>), so nobody sees who else uses the
/// server.</item>
/// <item>The web client's home lists the library tiles last instead of first, once per user who never chose their own
/// home sections: with a library per row, the tiles otherwise push every row below the fold.</item>
/// <item>The libraries only administrators see (<c>AdminOnlyLibraries</c>) are kept out of everyone else's reach,
/// every time (not once): at start-up, as soon as a user is created or edited, and every hour (<see cref="KeepOut"/>).</item>
/// </list>
/// Each step is done once per user and remembered (<c>portalito/users.json</c>), so anything an admin changes afterwards
/// stays as they set it.
/// </summary>
public sealed class UserSetup : IHostedService
{
    /// <summary>How long after a user is created their setup waits: the dashboard saves its own access choices right after creating them.</summary>
    internal static readonly TimeSpan AfterCreation = TimeSpan.FromSeconds(20);

    /// <summary>The web home with the library tiles moved to the end (jellyfin-web's default puts them first).</summary>
    internal static readonly HomeSectionType[] WebHome =
    {
        HomeSectionType.Resume,
        HomeSectionType.NextUp,
        HomeSectionType.LatestMedia,
        HomeSectionType.ResumeAudio,
        HomeSectionType.ResumeBook,
        HomeSectionType.LiveTv,
        HomeSectionType.SmallLibraryTiles,
    };

    /// <summary>The web client's own name for the display preferences holding its home sections.</summary>
    private const string WebClient = "emby";

    private readonly IUserManager _users;
    private readonly IDisplayPreferencesManager _displayPreferences;
    private readonly ITaskManager _tasks;
    private readonly ILibraryManager _library;
    private readonly ILogger<UserSetup> _logger;
    private readonly string _storePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _stopping;
    private Timer? _hourly;
    private string _missingLogged = string.Empty;
    private int _updatePending;
    private string? _adminOnlySeen = Plugin.Instance?.Configuration.AdminOnlyLibraries ?? string.Empty;

    /// <summary>How often the admin-only libraries are applied again (a library added since, a user changed by other means).</summary>
    internal static readonly TimeSpan KeepOutEvery = TimeSpan.FromHours(1);

    public UserSetup(IUserManager users, IDisplayPreferencesManager displayPreferences, ITaskManager tasks, ILibraryManager library, IApplicationPaths paths, ILogger<UserSetup> logger)
    {
        _users = users;
        _displayPreferences = displayPreferences;
        _tasks = tasks;
        _library = library;
        _logger = logger;
        _storePath = Path.Combine(paths.DataPath, "portalito", "users.json");
    }

    /// <summary>
    /// The id the web client's "usersettings" display preferences are saved under: Jellyfin turns a display-preferences
    /// name that isn't a GUID into one, the MD5 of its UTF-16 text (measured in a 12.4 server's database).
    /// </summary>
    internal static readonly Guid WebSettingsId = new(MD5.HashData(Encoding.Unicode.GetBytes("usersettings")));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();
        var token = _stopping.Token;

        // Hourly, whatever happens to the first pass below (a failed one mustn't leave the admin-only libraries unenforced).
        _hourly = new Timer(_ => Later(null, TimeSpan.Zero), null, TimeSpan.FromMinutes(1) + KeepOutEvery, KeepOutEvery);
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        // The rest of the server starts first; nothing here is urgent.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
                    await ApplyAsync(null, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Couldn't set up the server's users; trying again at the next restart or new user");
                }
            },
            token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping?.Cancel();
        _hourly?.Dispose();
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    // Saving the settings applies a changed AdminOnlyLibraries at once, not at the next hourly pass.
    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
    {
        var now = (e as PluginConfiguration)?.AdminOnlyLibraries ?? string.Empty;
        if (!string.Equals(Interlocked.Exchange(ref _adminOnlySeen, now), now, StringComparison.Ordinal))
        {
            Later(null, TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>
    /// Called when a user is created: the admin-only libraries taken away at once (a new user is born with "all
    /// libraries", so even the 20 s wait would show them), then their setup, once the dashboard is done with them
    /// (<see cref="AfterCreation"/>).
    /// </summary>
    public void Created(Guid userId)
    {
        Later(null, TimeSpan.Zero);
        Later(userId, AfterCreation);
    }

    /// <summary>
    /// Called when a user is edited: an administrator ticking "all libraries" for someone gets the admin-only libraries
    /// taken out again right away. Jellyfin raises it only for a policy change or a rename (12.4's UpdatePolicyAsync,
    /// RenameUser), not for the plugin's own saves (UpdateUserAsync), so there's no loop.
    /// </summary>
    public void Updated()
    {
        // Edits come in bursts (the dashboard saves a user's policy and settings one after the other): one pass for all.
        if (!string.IsNullOrWhiteSpace(Plugin.Instance?.Configuration.AdminOnlyLibraries) && Interlocked.Exchange(ref _updatePending, 1) == 0)
        {
            Later(null, TimeSpan.FromSeconds(2), () => Interlocked.Exchange(ref _updatePending, 0));
        }
    }

    private void Later(Guid? created, TimeSpan wait, Action? beforeApply = null, bool followUp = false)
    {
        var token = _stopping?.Token ?? CancellationToken.None;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(wait, token).ConfigureAwait(false);
                    beforeApply?.Invoke();
                    await ApplyAsync(created, token, followUp).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Couldn't set up the server's users ({User})", created?.ToString() ?? "all");
                }
            },
            token);
    }

    /// <summary>
    /// The once-per-user steps the settings ask for, for every user (and the new-user setup for <paramref name="created"/>,
    /// when given). Returns how many users changed.
    /// </summary>
    public async Task<int> ApplyAsync(Guid? created, CancellationToken cancellationToken, bool followUp = false)
    {
        if (Plugin.Instance?.Configuration is not { } config)
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = Load();
            var before = JsonSerializer.Serialize(store); // before AdminOnly: the libraries it records must be saved too
            var knownBefore = store.Libraries.ToHashSet(StringComparer.Ordinal);
            var changed = 0;
            var setUp = false;
            var failed = 0;
            var access = AdminOnly(config, store);
            var keptOut = 0;
            foreach (var user in FollowLibrary.AllUsers(_users))
            {
                var id = user.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
                var dirty = false;
                var newSetUp = false;
                var newHidden = false;
                try
                {
                    if (created == user.Id && config.NewUserSetup && store.SetUp.Add(id))
                    {
                        newSetUp = true;
                        dirty |= GiveAccess(user);
                        setUp = true;
                        _logger.LogInformation("New user {User}: every library and channel, no live TV", user.Username);
                    }

                    newHidden = config.HideUsersFromLogin && store.Hidden.Add(id);
                    if (newHidden && !user.HasPermission(PermissionKind.IsHidden))
                    {
                        user.SetPermission(PermissionKind.IsHidden, true);
                        dirty = true;
                    }

                    if (access is not null && KeepOut(user, access.Value.Private, access.Value.Libraries, access.Value.Added))
                    {
                        dirty = true;
                        keptOut++;
                        _logger.LogInformation("User {User}: libraries only administrators see kept out", user.Username);
                    }

                    if (dirty)
                    {
                        await _users.UpdateUserAsync(user).ConfigureAwait(false);
                        changed++;
                    }

                    if (store.WebHome.Add(id))
                    {
                        MoveLibraryTilesLast(user.Id);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One user (deleted mid-pass, say) mustn't stop the others. Their once-only steps weren't saved, so they
                    // aren't marked done; and the libraries new in this pass stay "new" for the next one, which retries them.
                    if (newSetUp)
                    {
                        store.SetUp.Remove(id);
                    }

                    if (newHidden)
                    {
                        store.Hidden.Remove(id);
                    }

                    failed++;
                    _logger.LogWarning(ex, "Couldn't set up user {User}", user.Username);
                }
            }

            if (failed > 0)
            {
                store.Libraries = knownBefore;
            }

            if (JsonSerializer.Serialize(store) != before)
            {
                Save(store);
            }

            // Other tasks save users from copies read minutes earlier (the nightly row arrangement scores each user before
            // saving), and a save writes every permission back: such a save can bring "all libraries" back. Two more passes
            // after any pass that changed someone catch it well before the hourly one.
            if (keptOut > 0 && !followUp)
            {
                Later(null, TimeSpan.FromMinutes(2), followUp: true);
                Later(null, TimeSpan.FromMinutes(10), followUp: true);
            }
            if (setUp && config.LibrariesEnabled)
            {
                // Their "Para ti" now, and the other users' libraries kept out of their rows.
                Recent.ForYouSyncTask.RequestEveryone();
                Recent.ForYouSyncTask.Queue(_tasks);
            }

            if (setUp && config.FollowLibraryEnabled)
            {
                // The hidden "Siguiendo" library out of their library list, instead of within the next half hour.
                _tasks.QueueScheduledTask<FollowSyncTask>();
            }

            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Gives a user every library and channel and takes live TV away (the "En vivo" libraries are how people watch
    /// Portalito's channels); whether anything changed. An admin is left alone.
    /// </summary>
    public static bool GiveAccess(User user)
    {
        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            return false;
        }

        var dirty = false;
        foreach (var (kind, value) in new[]
                 {
                     (PermissionKind.EnableAllFolders, true),
                     (PermissionKind.EnableAllChannels, true),
                     (PermissionKind.EnableLiveTvAccess, false),
                     (PermissionKind.EnableLiveTvManagement, false),
                 })
        {
            if (user.HasPermission(kind) != value)
            {
                user.SetPermission(kind, value);
                dirty = true;
            }
        }

        foreach (var kind in new[] { PreferenceKind.EnabledFolders, PreferenceKind.EnabledChannels })
        {
            if (user.GetPreferenceValues<Guid>(kind).Length > 0)
            {
                user.SetPreference(kind, Array.Empty<Guid>());
                dirty = true;
            }
        }

        return dirty;
    }

    /// <summary>
    /// The admin-only libraries' ids, every library's, and the libraries added to the server since the last look (not
    /// the plugin's own: they carry a <c>portalito-*.txt</c> marker and decide by themselves who gets them); null when
    /// <c>AdminOnlyLibraries</c> is empty. The first look only remembers what's there: nothing is added to anyone's list.
    /// </summary>
    /// <summary>
    /// The names in <c>AdminOnlyLibraries</c>: separated by <c>;</c>, <c>,</c> or new lines, as the settings page's library
    /// picker and the other library settings write them.
    /// </summary>
    public static string[] AdminOnlyNames(string? configured)
        => (configured ?? string.Empty).Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private (HashSet<Guid> Private, IReadOnlyList<Guid> Libraries, IReadOnlyList<Guid> Added)? AdminOnly(PluginConfiguration config, Store store)
    {
        var names = AdminOnlyNames(config.AdminOnlyLibraries);
        if (names.Length == 0 && !store.KeptOut)
        {
            return null;
        }

        // Once users were moved to explicit lists, new libraries keep reaching them even if the setting is emptied later:
        // otherwise a library added afterwards would be invisible to every non-administrator.
        store.KeptOut = true;

        var folders = _library.GetVirtualFolders()
            .Select(f => (f.Name, Id: Guid.TryParse(f.ItemId, out var g) ? g : Guid.Empty, f.Locations))
            .Where(f => f.Id != Guid.Empty)
            .ToList();
        var adminOnly = folders.Where(f => names.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).Select(f => f.Id).ToHashSet();
        var missing = string.Join(", ", names.Where(n => !folders.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))));
        if (missing.Length > 0 && missing != _missingLogged)
        {
            _logger.LogWarning("Libraries only administrators see: the server has no library called {Names}; until it does (or the setting is fixed), libraries new to the server aren't added to anyone's list", missing);
        }

        _missingLogged = missing;

        var known = store.Libraries;
        var first = known.Count == 0;
        var added = new List<Guid>();
        foreach (var folder in folders)
        {
            var key = folder.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
            if (known.Contains(key))
            {
                continue;
            }

            known.Add(key);

            // While a configured name matches no library (renamed? a rename gives the library a new id), nothing new is
            // handed out: the "new" library may be the renamed admin-only one.
            if (!first && missing.Length == 0 && !PluginOwned(folder.Locations))
            {
                added.Add(folder.Id);
            }
        }

        return (adminOnly, folders.Select(f => f.Id).ToList(), added);
    }

    private static bool PluginOwned(IEnumerable<string> locations)
        => locations.Any(l =>
        {
            try
            {
                return Directory.Exists(l) && Directory.EnumerateFiles(l, "portalito-*.txt").Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        });

    /// <summary>
    /// Keeps <paramref name="adminOnly"/> out of a user's reach; whether anything changed. A user with "all libraries" gets
    /// the list of every library but those; a user with a list loses those from it and gets <paramref name="added"/> (new
    /// libraries of the server). An administrator is left alone, and so is everyone when <paramref name="adminOnly"/> is
    /// empty and nothing was added.
    /// </summary>
    public static bool KeepOut(User user, IReadOnlySet<Guid> adminOnly, IReadOnlyList<Guid> libraries, IReadOnlyList<Guid> added)
    {
        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            return false;
        }

        if (user.HasPermission(PermissionKind.EnableAllFolders))
        {
            if (adminOnly.Count == 0)
            {
                return false;
            }

            user.SetPermission(PermissionKind.EnableAllFolders, false);
            user.SetPreference(PreferenceKind.EnabledFolders, libraries.Where(l => !adminOnly.Contains(l)).Distinct().ToArray());
            return true;
        }

        var folders = user.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders);
        var next = folders.Where(f => !adminOnly.Contains(f))
            .Concat(added.Where(a => !adminOnly.Contains(a) && !folders.Contains(a)))
            .ToArray();
        if (next.SequenceEqual(folders))
        {
            return false;
        }

        user.SetPreference(PreferenceKind.EnabledFolders, next);
        return true;
    }

    /// <summary>The web home's sections with the library tiles last, unless the user already chose their own sections.</summary>
    private void MoveLibraryTilesLast(Guid userId)
    {
        try
        {
            var preferences = _displayPreferences.GetDisplayPreferences(userId, WebSettingsId, WebClient);
            if (preferences.HomeSections.Count > 0)
            {
                return;
            }

            for (var order = 0; order < WebHome.Length; order++)
            {
                preferences.HomeSections.Add(new HomeSection { Order = order, Type = WebHome[order] });
            }

            _displayPreferences.UpdateDisplayPreferences(preferences);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't set the web home sections of user {User}", userId);
        }
    }

    private sealed class Store
    {
        public HashSet<string> SetUp { get; set; } = new(StringComparer.Ordinal);

        public HashSet<string> Hidden { get; set; } = new(StringComparer.Ordinal);

        public HashSet<string> WebHome { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The server's libraries already seen by the admin-only rule, so a new one can be told.</summary>
        public HashSet<string> Libraries { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Whether the admin-only rule ever ran: from then on, new libraries keep reaching the explicit lists.</summary>
        public bool KeptOut { get; set; }
    }

    private Store Load()
    {
        try
        {
            return File.Exists(_storePath) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(_storePath)) ?? new Store() : new Store();
        }
        catch (JsonException)
        {
            return new Store();
        }
    }

    private void Save(Store store)
    {
        // Written aside then moved: a cut write must not lose who was set up or hidden (they'd be done again).
        Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
        var temp = _storePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(store));
        File.Move(temp, _storePath, overwrite: true);
    }
}

/// <summary>Hands an edited user to <see cref="UserSetup"/> (the admin-only libraries).</summary>
public sealed class UpdatedUserConsumer : IEventConsumer<UserUpdatedEventArgs>
{
    private readonly UserSetup _setup;

    public UpdatedUserConsumer(UserSetup setup) => _setup = setup;

    public Task OnEvent(UserUpdatedEventArgs eventArgs)
    {
        _setup.Updated();
        return Task.CompletedTask;
    }
}

/// <summary>Hands a newly created user to <see cref="UserSetup"/>.</summary>
public sealed class NewUserConsumer : IEventConsumer<UserCreatedEventArgs>
{
    private readonly UserSetup _setup;

    public NewUserConsumer(UserSetup setup) => _setup = setup;

    public Task OnEvent(UserCreatedEventArgs eventArgs)
    {
        _setup.Created(eventArgs.Argument.Id);
        return Task.CompletedTask;
    }
}
