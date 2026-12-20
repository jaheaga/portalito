using System.Globalization;
using Jellyfin.Plugin.Portalito.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Portalito;

/// <summary>The Portalito IPTV plugin.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;

        // Upgrade the saved configuration once (e.g. give pre-0.1.0.5 configs the default Destacado rows).
        if (Configuration.ApplyMigrations())
        {
            SaveConfiguration();
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Portalito";

    public override Guid Id => Guid.Parse("0bae4700-9bef-4e03-ad7f-cc99bf8f51ab");

    public override string Description => "Live TV and VOD from a configurable IPTV portal.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace),
        };

        // "Live now": who watches which channel, the portal identities, the channels' checks and recent activity.
        yield return new PluginPageInfo
        {
            Name = "PortalitoEnVivo",
            DisplayName = "Live now",
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.livePage.html", GetType().Namespace),
            EnableInMainMenu = true,
            MenuIcon = "live_tv",
        };

        // "Sports": which leagues and teams the operator's events script publishes, the coming events, and its last run.
        yield return new PluginPageInfo
        {
            Name = "PortalitoDeportes",
            DisplayName = "Sports",
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.sportsPage.html", GetType().Namespace),
            EnableInMainMenu = true,
            MenuIcon = "sports_soccer",
        };
    }
}
