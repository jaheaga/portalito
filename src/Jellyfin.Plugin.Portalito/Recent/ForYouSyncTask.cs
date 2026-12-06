using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Refreshes only the "Para ti" libraries -- what <see cref="RecentTrigger"/> queues when someone finishes a title, so
/// their row moves on without waiting for the nightly sync (which refreshes them too). Recommendations and portal matches
/// are cached, so a run mostly rewrites what changed.
/// </summary>
public sealed class ForYouSyncTask : IScheduledTask
{
    private readonly RecentSyncTask _sync;

    public ForYouSyncTask(
        IChannelManager channels,
        ILibraryManager library,
        IUserManager users,
        IUserViewManager views,
        IUserDataManager userData,
        IApplicationPaths paths,
        IFileSystem fileSystem,
        IPortalitoServicesProvider services,
        RuntimeStore runtimes,
        LibraryCleaner cleaner,
        ILogger<RecentSyncTask> logger,
        ITaskManager tasks)
    {
        _sync = new RecentSyncTask(channels, library, users, views, userData, paths, fileSystem, services, runtimes, cleaner, logger, tasks);
    }

    public string Name => "Actualizar Portalito · Para ti";

    public string Key => "PortalitoForYouSync";

    public string Description => "Recalcula las bibliotecas \"Para ti\" de cada usuario según lo que ha visto. Se lanza sola cuando alguien termina una película o un episodio.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> Pending = new();
    private static int _everyone;
    private static int _queued;

    /// <summary>
    /// Asks for the next run to refresh these people's "Para ti" (who finished, or marked, a title). Requests add up
    /// until a run takes them; a run started any other way (by hand, a new user, settings) refreshes everyone's.
    /// </summary>
    public static void Request(IEnumerable<Guid> users)
    {
        foreach (var user in users)
        {
            Pending[user] = 0;
        }
    }

    /// <summary>Asks for the next run to refresh everyone's "Para ti".</summary>
    public static void RequestEveryone() => Interlocked.Exchange(ref _everyone, 1);

    /// <summary>
    /// Queues a run for the requests made so far. The plugin queues through here, so a run that finds no mark was
    /// started some other way -- by hand from the Dashboard -- and refreshes everyone's, whatever is waiting.
    /// </summary>
    public static void Queue(MediaBrowser.Model.Tasks.ITaskManager tasks)
    {
        Interlocked.Exchange(ref _queued, 1);
        tasks.QueueScheduledTask<ForYouSyncTask>();
    }

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Who asked since the last run; nobody in particular (a run by hand, or for everyone) refreshes them all.
        var byPlugin = Interlocked.Exchange(ref _queued, 0) == 1;
        var everyone = Interlocked.Exchange(ref _everyone, 0) == 1 || !byPlugin;
        var users = Pending.Keys.ToHashSet();
        foreach (var user in users)
        {
            Pending.TryRemove(user, out _);
        }

        return _sync.RunAsync(progress, forYouOnly: true, everyone || users.Count == 0 ? null : users, cancellationToken);
    }
}
