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
    private readonly ILogger<UserSetup> _logger;
    private readonly string _storePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _stopping;

    public UserSetup(IUserManager users, IDisplayPreferencesManager displayPreferences, ITaskManager tasks, IApplicationPaths paths, ILogger<UserSetup> logger)
    {
        _users = users;
        _displayPreferences = displayPreferences;
        _tasks = tasks;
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
        return Task.CompletedTask;
    }

    /// <summary>Called when a user is created: their setup, once the dashboard is done with them (<see cref="AfterCreation"/>).</summary>
    public void Created(Guid userId)
    {
        var token = _stopping?.Token ?? CancellationToken.None;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await Task.Delay(AfterCreation, token).ConfigureAwait(false);
                    await ApplyAsync(userId, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Couldn't set up the new user {User}", userId);
                }
            },
            token);
    }

    /// <summary>
    /// The once-per-user steps the settings ask for, for every user (and the new-user setup for <paramref name="created"/>,
    /// when given). Returns how many users changed.
    /// </summary>
    public async Task<int> ApplyAsync(Guid? created, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { } config)
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var store = Load();
            var changed = 0;
            var setUp = false;
            foreach (var user in FollowLibrary.AllUsers(_users))
            {
                var id = user.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture);
                var dirty = false;
                if (created == user.Id && config.NewUserSetup && store.SetUp.Add(id))
                {
                    dirty |= GiveAccess(user);
                    setUp = true;
                    _logger.LogInformation("New user {User}: every library and channel, no live TV", user.Username);
                }

                if (config.HideUsersFromLogin && store.Hidden.Add(id) && !user.HasPermission(PermissionKind.IsHidden))
                {
                    user.SetPermission(PermissionKind.IsHidden, true);
                    dirty = true;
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

            Save(store);
            if (setUp && config.LibrariesEnabled)
            {
                // Their "Para ti" now, and the other users' libraries kept out of their rows.
                Recent.ForYouSyncTask.RequestEveryone();
                _tasks.QueueScheduledTask<ForYouSyncTask>();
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
        Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
        File.WriteAllText(_storePath, JsonSerializer.Serialize(store));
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
