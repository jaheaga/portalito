using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Portalito.Recent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Library;

namespace Jellyfin.Plugin.Portalito.Web;

/// <summary>What a library is to the Wholphin home: the user's "Para ti", a live TV one, any other library, or none of its business.</summary>
public enum HomeRowKind
{
    /// <summary>Not a row: a channel, live TV, playlists, collections, music.</summary>
    Skip,

    /// <summary>The user's own "Para ti" (a row of its own, from <c>Portalito/ForYou</c>).</summary>
    ForYou,

    /// <summary>One of the plugin's "En vivo" libraries: small square channel logos with names.</summary>
    Live,

    /// <summary>Any other library: posters, newest first.</summary>
    Library,
}

/// <summary>One of the user's libraries, in their order, as the Wholphin home sees it.</summary>
public sealed record HomeLibrary(Guid Id, HomeRowKind Kind, string? Title = null);

/// <summary>
/// The Wholphin app's home screen, built per person (<c>WholphinHome</c>; owner decision 2026-12-06): the Wholphin
/// Companion plugin serves one home for everyone, kept by hand, so a library added later or "Navidad" moving up in
/// December never reached it, and its rows only showed the plugin's libraries. This answers Companion's
/// <c>/wholphin/homesettings</c> with the person's own libraries in their own order -- the order the plugin arranges and
/// the web client's home follows -- sized for a TV: "Continue watching" wide, "Para ti" wider, posters, live channels small.
/// </summary>
public static class WholphinHome
{
    /// <summary>The app's settings version this answer is written for (Wholphin 1.1: <c>SUPPORTED_HOME_PAGE_SETTINGS_VERSION</c>).</summary>
    public const int Version = 1;

    /// <summary>The home for a user whose libraries, in their order, are <paramref name="libraries"/>.</summary>
    public static string Build(IReadOnlyList<HomeLibrary> libraries)
    {
        var rows = new JsonArray { Row("ContinueWatchingCombined", Options(160, "WIDE", "THUMB", titles: true)) };
        foreach (var library in libraries)
        {
            switch (library.Kind)
            {
                case HomeRowKind.ForYou:
                    var forYou = Row("CustomEndpoint", Options(200, "WIDE", "THUMB"));
                    forYou["title"] = library.Title ?? ForYou.Title;
                    forYou["endpoint"] = "Portalito/ForYou";
                    rows.Add(forYou);
                    break;
                case HomeRowKind.Live:
                    rows.Add(ByParent(library.Id, Options(110, "SQUARE", "PRIMARY", titles: true, scale: "FIT")));
                    break;
                case HomeRowKind.Library:
                    rows.Add(ByParent(library.Id, Options(172, "TALL", "PRIMARY")));
                    break;
            }
        }

        return new JsonObject { ["rows"] = rows, ["version"] = Version }.ToJsonString();
    }

    /// <summary>
    /// The user's libraries in their order (Jellyfin's own list, which follows it), each with its kind; their
    /// "Para ti" titled for where it stands (<see cref="ForYou.TitleFor"/>).
    /// </summary>
    public static IReadOnlyList<HomeLibrary> Libraries(Jellyfin.Database.Implementations.Entities.User user, IUserViewManager views)
        => views.GetUserViews(new UserViewQuery { User = user })
            .Select(view => view is CollectionFolder library ? Classify(library) : new HomeLibrary(view.Id, HomeRowKind.Skip))
            .Where(l => l.Kind != HomeRowKind.Skip)
            .ToList();

    private static HomeLibrary Classify(CollectionFolder library)
    {
        var locations = library.PhysicalLocations;
        bool Has(string pattern) => locations.Any(l => Directory.Exists(l) && Directory.EnumerateFiles(l, pattern).Any());
        if (Has("portalito-parati-*.txt"))
        {
            return new HomeLibrary(library.Id, HomeRowKind.ForYou, locations.Select(ForYou.TitleFor).FirstOrDefault());
        }

        // The hidden "Siguiendo" library (Next Up's source): a user just created lists it until the next Siguiendo sync hides it.
        if (Has(Following.FollowFiles.MarkerFile))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Skip);
        }

        if (Has("portalito-envivo-*.txt"))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Live);
        }

        return library.CollectionType switch
        {
            CollectionType.movies or CollectionType.tvshows or CollectionType.homevideos or null => new HomeLibrary(library.Id, HomeRowKind.Library),
            _ => new HomeLibrary(library.Id, HomeRowKind.Skip),
        };
    }

    private static JsonObject Row(string type, JsonObject options) => new() { ["type"] = type, ["viewOptions"] = options };

    private static JsonObject ByParent(Guid id, JsonObject options)
    {
        var row = Row("ByParent", options);
        row["parentId"] = id.ToString("D", CultureInfo.InvariantCulture);
        row["recursive"] = false;
        row["sort"] = new JsonObject { ["sort"] = "DateCreated", ["direction"] = "Descending" };
        return row;
    }

    private static JsonObject Options(int height, string aspect, string image, bool titles = false, string scale = "FILL") => new()
    {
        ["heightDp"] = height,
        ["spacing"] = 16,
        ["contentScale"] = scale,
        ["aspectRatio"] = aspect,
        ["imageType"] = image,
        ["showTitles"] = titles,
        ["useSeries"] = true,
        ["episodeContentScale"] = scale,
        ["episodeAspectRatio"] = aspect,
        ["episodeImageType"] = image,
    };
}
