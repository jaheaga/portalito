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

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _sync.RunAsync(progress, forYouOnly: true, cancellationToken);
}
