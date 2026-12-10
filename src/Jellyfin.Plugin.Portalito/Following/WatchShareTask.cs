using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>
/// The pass over everything for <see cref="WatchShare"/>: every movie and episode each person has watched is marked
/// watched, with the same date, on the copies that aren't. It catches what was watched before the setting existed and
/// what a copy that arrived later (a title added to another library, a local file) missed. A copy that is already
/// watched keeps its own date. Weekly, and once on the first start with the setting (a file in the data folder says it
/// ran).
/// </summary>
public sealed class WatchShareTask : IScheduledTask
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly WatchShare _share;
    private readonly IApplicationPaths _paths;
    private readonly ILogger<WatchShareTask> _logger;

    public WatchShareTask(ILibraryManager library, IUserManager users, WatchShare share, IApplicationPaths paths, ILogger<WatchShareTask> logger)
    {
        _library = library;
        _users = users;
        _share = share;
        _paths = paths;
        _logger = logger;
    }

    public string Name => "Unificar vistos Portalito";

    public string Key => "PortalitoWatchShare";

    public string Description => "Marca como visto, en todas las copias de un título, lo que cada persona ya vio en una.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Monday, TimeOfDayTicks = new TimeSpan(5, 0, 0).Ticks },
    };

    /// <summary>The file that says the first pass ran (<see cref="WatchShare.StartAsync"/>).</summary>
    internal static string DonePath(string dataPath) => Path.Combine(dataPath, "portalito", "watch-share.done");

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration is not { ShareWatchState: true } config)
        {
            return Task.CompletedTask;
        }

        var users = FollowLibrary.AllUsers(_users);
        var marked = 0;
        var failed = 0;
        for (var i = 0; i < users.Count; i++)
        {
            var user = users[i];
            var watched = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsPlayed = true,
                Recursive = true,
            });
            var mine = 0;
            for (var n = 0; n < watched.Count; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (FollowPlaybackFilter.IsLive(config, _paths.DataPath, watched[n].Path))
                    {
                        continue; // a live channel: not a title
                    }

                    mine += _share.Share(user, watched[n], unmark: false, cancellationToken, onlyUnwatched: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One title that can't be read or saved doesn't end the pass for everyone after it.
                    failed++;
                    _logger.LogDebug(ex, "Watched marks: couldn't mark the copies of {Item}", watched[n].Path ?? watched[n].Name);
                }

                progress.Report(100.0 * (i + ((n + 1.0) / watched.Count)) / users.Count);
            }

            if (mine > 0)
            {
                _logger.LogInformation("Watched marks: {User} had {Count} copies of watched titles not marked; marked now", user.Username, mine);
            }

            marked += mine;
        }

        _logger.LogInformation("Watched marks: {Count} copies marked for {Users} users ({Failed} titles skipped on an error)", marked, users.Count, failed);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DonePath(_paths.DataPath))!);
            File.WriteAllText(DonePath(_paths.DataPath), DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Watched marks: couldn't note the first pass ({Reason})", ex.Message);
        }

        return Task.CompletedTask;
    }
}
