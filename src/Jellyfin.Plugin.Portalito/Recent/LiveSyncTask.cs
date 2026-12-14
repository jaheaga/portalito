using Jellyfin.Plugin.Portalito.Catalog;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>
/// Refreshes only the "En vivo" libraries, every hour: the IPTV account and the portal add and drop channels during the
/// day (a channel opened for one event, a feed renamed), and the nightly sync would show them only the next morning.
/// A folder is one listing call, so a run takes seconds; a channel whose file is already there is left as it is.
/// </summary>
public sealed class LiveSyncTask : IScheduledTask
{
    private readonly RecentSyncTask _sync;
    private readonly ITaskManager _tasks;

    public LiveSyncTask(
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
        ITaskManager tasks,
        ChannelLogoStore? channelLogos = null,
        Metadata.CommunityLogoResolver? logoResolver = null)
    {
        // With the logo sources the nightly sync has: a channel that first shows up during the day gets the same card.
        _sync = new RecentSyncTask(channels, library, users, views, userData, paths, fileSystem, services, runtimes, cleaner, logger, tasks, channelLogos, logoResolver);
        _tasks = tasks;
    }

    public string Name => "Actualizar Portalito · En vivo";

    public string Key => "PortalitoLiveSync";

    public string Description => "Vuelve a leer los canales de las bibliotecas \"En vivo\" (portal y cuenta IPTV): agrega los canales nuevos y quita los que ya no están, sin esperar la sincronización de la noche.";

    public string Category => "Portalito";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(1).Ticks },
    };

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // The full sync does the "En vivo" rows first, and two writers of the same folder would only race.
        if (_tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "PortalitoRecentSync") is { State: not TaskState.Idle })
        {
            progress.Report(100);
            return Task.CompletedTask;
        }

        return _sync.RunAsync(progress, forYouOnly: false, null, cancellationToken, liveOnly: true);
    }
}
