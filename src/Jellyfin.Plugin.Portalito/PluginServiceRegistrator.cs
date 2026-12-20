using System.Net;
using Jellyfin.Plugin.Portalito.Channels;
using Jellyfin.Plugin.Portalito.Live;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Portalito;

/// <summary>Registers the plugin's services with Jellyfin's container.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IPortalitoServicesProvider>(sp =>
        {
            PortalitoRuntime.TmdbCachePath = Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "tmdb-cache.json");
            return new PortalitoRuntime(
            () => Plugin.Instance!.Configuration,
            () => Plugin.Instance!.SaveConfiguration(),
            TimeProvider.System,
            // Loopback, not the server's LAN address: ffmpeg runs on this same host, and in Docker the LAN address
            // changes whenever the container restarts, which left every .strm pointing at a dead IP.
            () => applicationHost.GetApiUrlForLocalAccess(IPAddress.Loopback, true),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Jellyfin.Plugin.Portalito.Live"));
        });

        // Jellyfin resolves ILiveTvService/IChannel from its own DI container, built from every plugin's
        // RegisterServices contribution -- it does NOT discover them by reflection-scanning plugin
        // assemblies. Confirmed against the working Jellyfin.Xtream reference plugin's own registrator
        // (github.com/Kevinjil/Jellyfin.Xtream/blob/master/Jellyfin.Xtream/PluginServiceRegistrator.cs)
        // after Portalito loaded (assembly + BasePlugin) but neither type appeared in /LiveTv/Info or
        // /Channels on a real Jellyfin 10.11.11 -- the assumption in JellyfinDiscoveryTests.cs (assembly
        // scan + ActivatorUtilities, no explicit registration needed) was wrong.
        serviceCollection.AddSingleton(sp => new Api.ConnectionTester(
            sp.GetRequiredService<IPortalitoServicesProvider>(),
            Api.ConnectionTester.CreateSelfClient()));
        // Jellyfin's own readings of portal titles get the short analysis window (see ShortProbe).
        ShortProbe.Wrap(serviceCollection);
        serviceCollection.AddSingleton<IVodTrackProbe, JellyfinVodTrackProbe>();
        // Each title's probed tracks, kept across restarts. Data path: Jellyfin's cache cleanup empties CachePath.
        serviceCollection.AddSingleton(sp => new TrackStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "tracks")));
        // The libraries' images, kept once by address. Built with the first service that needs the paths, and shared
        // through a static: the writers that use it are made by hand, per run.
        serviceCollection.AddSingleton(sp => Following.ImageStore.Shared = new Following.ImageStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "images"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<Following.ImageStore>()));
        serviceCollection.AddSingleton(sp => new SubtitleFileCache(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().CachePath, "portalito-subtitles"),
            new HttpClient { Timeout = SubtitleFileCache.DownloadTimeout }));
        // Data path, not cache path: folders point at these files, and Jellyfin's cache cleanup empties CachePath.
        serviceCollection.AddSingleton(sp => new Collage.CollageService(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito-collages")));
        // Known title runtimes (what lets Jellyfin keep playback positions); data path so it survives cache cleanup.
        serviceCollection.AddSingleton(sp => new Catalog.RuntimeStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "runtimes.json")));
        // The hidden "Portalito · Siguiendo" library (Next Up): which shows it mirrors, the sync on playback stop, and
        // making Jellyfin stream its .strm episodes itself (see Following/FollowPlaybackFilter).
        serviceCollection.AddSingleton(sp => new Following.FollowStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "following.json")));
        serviceCollection.AddSingleton<Following.FollowSubtitles>();
        serviceCollection.AddSingleton<Following.EpisodePreparer>();
        serviceCollection.AddSingleton<Following.PlaybackWarmUp>();
        serviceCollection.AddHostedService<Following.FollowTrigger>();
        // The local fill: episodes a local library has and the portal doesn't yet, inside Portalito's shows.
        serviceCollection.AddHostedService<Following.LocalFillTrigger>();
        // The home-screen libraries: removing switched-off ones and filling new ones as soon as the settings are saved.
        serviceCollection.AddSingleton<Recent.LibraryCleaner>();
        serviceCollection.AddHostedService<Recent.RecentTrigger>();
        // Users: new ones get the access the home screen needs, everyone is hidden from the sign-in screen, and the web
        // home lists library tiles last (each once per user).
        serviceCollection.AddSingleton<Recent.BecauseYouWatched>();
        serviceCollection.AddSingleton<Events.FeaturedEvents>();
        serviceCollection.AddSingleton(_ => new Events.EventPictures());
        serviceCollection.AddSingleton<Events.TodayRow>();
        // The live channels' check results ("Revisar canales en vivo"), shared by the task, the events' clock and the API.
        serviceCollection.AddSingleton(sp => new Live.LiveCheckStore(sp.GetRequiredService<IApplicationPaths>().DataPath));
        serviceCollection.AddSingleton<Events.EventClock>();
        // The "Sports" page: the events script's report and skips (data folder), and the public results source.
        serviceCollection.AddSingleton(sp => new Sports.SportsStore(sp.GetRequiredService<IApplicationPaths>().DataPath));
        serviceCollection.AddSingleton(_ => new Sports.ResultsSource());
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Events.EventClock>());
        serviceCollection.AddSingleton<Following.LocalTitles>();
        serviceCollection.AddSingleton<Following.TitleKeys>();
        serviceCollection.AddSingleton<Following.CopyIndex>();
        serviceCollection.AddSingleton<Following.WatchShare>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Following.WatchShare>());
        serviceCollection.AddSingleton<Users.UserSetup>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Users.UserSetup>());
        serviceCollection.AddScoped<MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserCreatedEventArgs>, Users.NewUserConsumer>();
        serviceCollection.AddScoped<MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserUpdatedEventArgs>, Users.UpdatedUserConsumer>();

        // Home rows titled by library name (CleanHomeRowTitles): rewrites one string of the web client's language files.
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Web.HomeTitlesStartupFilter>();
        // Before every other filter: it marks the request before the others look at it (the subtitles filter leaves a marked
        // one alone), and its answer is rewritten after theirs (FollowPlaybackFilter turns direct play off on the answer).
        // It also reads the app's own enableDirectPlay (a fallback from a failed direct play) before the others rewrite it.
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.DirectHlsFilter>());
        // First: it only queues background work, so it isn't held up by FollowPlaybackFilter's page preparation (up to 10 s).
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.WarmUpFilter>());
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.FollowPlaybackFilter>());
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.TvPlaybackFilter>());
        // After the ones above, it only lowers the bitrate in the encoding address of a live channel's answer.
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.LiveBitrateFilter>());
        // Wholphin playing a title as the plugin's own playlist cut on its keyframes (its filter is added first, above).
        serviceCollection.AddSingleton(sp => new Following.KeyframeIndexes(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "keyframes"),
            sp.GetRequiredService<IPortalitoServicesProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<Following.KeyframeIndexes>()));
        // Whole titles kept on disk (setting VodCache). Data path: Jellyfin's cache cleanup empties CachePath.
        serviceCollection.AddSingleton(sp => new Cache.VodCacheStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "video-cache"),
            () => Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<Cache.VodCacheStore>()));
        serviceCollection.AddHostedService<Cache.VodCacheTrigger>();
        // What is asked of the portal and its CDN, by who asks, written to the log every hour.
        serviceCollection.AddHostedService<Portal.PortalMeterLog>();
        // Subtitles inside the stream for the people chosen, so they keep step with the picture after a jump.
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.StreamSubtitlesFilter>());
        // Each Portalito title once in search (the channel's item and its copies in the home-screen libraries are one title).
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.SearchDedupFilter>());
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Following.LocalDuplicateFilter>());
        // Destacado rows listed best-rated first: Jellyfin sorts channel folders with the client's (A-Z) sort.
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Channels.FeaturedSortFilter>());
        // A portal series played from its poster: its seasons and episodes saved before NextUp/Episodes read them.
        serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Channels.SeriesEpisodesFilter>());
        // Name-keyed show ids for the channel's show folders (see Catalog/ShowIndex).
        serviceCollection.AddSingleton(sp => new Catalog.ShowIndex(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "shows.json")));
        // Backfilled logos for TV IPTV channels the panel ships without one: a durable name -> logo map (data path, so
        // it survives cache cleanup) filled from a community IPTV logo set. Found once, then kept for good.
        serviceCollection.AddSingleton(sp => new Catalog.ChannelLogoStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "channel-logos.json")));
        serviceCollection.AddSingleton(_ => new Metadata.CommunityLogoResolver(
            new Metadata.HttpCommunityLogoTransport(CreateLogoSetClient()),
            TimeProvider.System));
        // Latin American names for the channel's titles the portal files under a Portuguese name, looked up once and kept.
        serviceCollection.AddSingleton(sp => new Catalog.LatinNames(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "portalito", "latin-names.json")));
        serviceCollection.AddHostedService<Channels.RemovalMonitor>();
        serviceCollection.AddSingleton<ILiveTvService, PortalitoLiveTvService>();
        serviceCollection.AddSingleton<IChannel, PortalitoVodChannel>();
    }

    // The outbound client for the public community logo set. A generic User-Agent, never any portal/service identity:
    // this request goes to a third party, so nothing service-specific may leave in it.
    private static HttpClient CreateLogoSetClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Portalito");
        return client;
    }
}
