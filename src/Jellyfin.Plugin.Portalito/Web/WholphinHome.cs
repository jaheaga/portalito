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

    /// <summary>A ranked row of movies and series ("Top 10 de hoy"): wide cards.</summary>
    Wide,

    /// <summary>A person's own row of movies and series (<c>PersonalLibraries</c>): wide cards, newest first, like any library.</summary>
    Mixed,

    /// <summary>Any other library: posters, newest first.</summary>
    Library,
}

/// <summary>One of the user's libraries, in their order, as the Wholphin home sees it.</summary>
public sealed record HomeLibrary(Guid Id, HomeRowKind Kind, string? Title = null, bool IsNew = false);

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

    /// <summary>How many of a person's "Para ti" titles lead the home as "Destacados" (the "Para ti" row starts after them).</summary>
    public const int Featured = 6;

    /// <summary>
    /// The home for a user whose libraries, in their order, are <paramref name="libraries"/>; with
    /// <paramref name="featured"/>, it opens on "Destacados": their first "Para ti" titles as wide cards ("Para ti"'s size), so the
    /// app's header shows the first one's backdrop, logo and synopsis like a banner.
    /// <paramref name="hideWatched"/>: a library's row leaves out what the person has watched -- a movie watched, a
    /// series finished (one under way stays, as in "Continue watching"; a movie watched before and being watched again
    /// is out too, and is in "Continue watching"). Wholphin's own library row ("ByParent") can't
    /// filter, so such a row is read as a plain item list of the library, newest first, unwatched only: what the web
    /// client's "Recently added" rows already do (Jellyfin's "hide watched in latest", on for everyone). "Top 10 de hoy"
    /// is a ranking and keeps every title.
    /// </summary>
    public static string Build(IReadOnlyList<HomeLibrary> libraries, bool featured = false, IReadOnlyList<string>? because = null, bool hideWatched = false)
    {
        because ??= Array.Empty<string>();

        // "Porque viste X": the first after the new titles (else after "Para ti"), the next six rows later.
        var lastNew = -1;
        for (var i = 0; i < libraries.Count; i++)
        {
            if (libraries[i].IsNew || (lastNew < 0 && libraries[i].Kind is HomeRowKind.ForYou or HomeRowKind.Wide))
            {
                lastNew = i;
            }
        }

        // Several rows can land after the same library (near the end of the list): all are kept, in their order.
        var becauseAfter = new Dictionary<int, List<int>>();
        for (var slot = 0; slot < because.Count && libraries.Count > 0; slot++)
        {
            var at = Math.Min(Math.Max(lastNew, 0) + (slot * 6), libraries.Count - 1);
            if (!becauseAfter.TryGetValue(at, out var slots))
            {
                becauseAfter[at] = slots = new List<int>();
            }

            slots.Add(slot);
        }

        var rows = new JsonArray();
        var forYouRow = libraries.Any(l => l.Kind == HomeRowKind.ForYou);
        if (featured && forYouRow)
        {
            var top = Row("CustomEndpoint", Options(200, "WIDE", "THUMB"));
            top["title"] = "Destacados";
            top["endpoint"] = "Portalito/ForYou";
            // events=true: the featured events showing now come first (Events.FeaturedEvents), on top of the six.
            top["query"] = Query(("limit", Featured.ToString(CultureInfo.InvariantCulture)), ("events", "true"));
            rows.Add(top);
        }

        // What someone is in the middle of, then the next episode of each show: two rows (owner, 2026-12-11), not one
        // mixed row, so the next one to start isn't read as something already begun.
        rows.Add(Row("ContinueWatching", Options(160, "WIDE", "THUMB", titles: true)));
        rows.Add(Row("NextUp", Options(160, "WIDE", "THUMB", titles: true)));
        for (var at = 0; at < libraries.Count; at++)
        {
            var library = libraries[at];
            switch (library.Kind)
            {
                case HomeRowKind.ForYou:
                    var forYou = Row("CustomEndpoint", Options(200, "WIDE", "THUMB"));
                    forYou["title"] = library.Title ?? ForYou.Title;
                    forYou["endpoint"] = "Portalito/ForYou";
                    if (featured)
                    {
                        forYou["query"] = Query(("startIndex", Featured));
                    }

                    rows.Add(forYou);
                    break;
                case HomeRowKind.Wide:
                    // A mixed library (movies and series, no collection type): Wholphin's ByParent row shows nothing for
                    // one (measured on the owner's TV, 2026-12-06), so it's read as a plain item list, newest first --
                    // the order the plugin gives it.
                    var wide = Row("CustomEndpoint", Options(180, "WIDE", "THUMB"));
                    wide["title"] = library.Title ?? string.Empty;
                    wide["endpoint"] = "Items";
                    wide["query"] = Query(
                        ("parentId", library.Id.ToString("N", CultureInfo.InvariantCulture)),
                        ("sortBy", "DateCreated"),
                        ("sortOrder", "Descending"),
                        ("limit", "20"));
                    rows.Add(wide);
                    break;
                case HomeRowKind.Mixed:
                    // Mixed like "Top 10" (ByParent shows nothing), but not a ranking: without what was watched, like
                    // any library with hideWatched.
                    var mixed = Row("CustomEndpoint", Options(180, "WIDE", "THUMB"));
                    mixed["title"] = library.Title ?? string.Empty;
                    mixed["endpoint"] = "Items";
                    mixed["query"] = hideWatched
                        ? Query(("parentId", library.Id.ToString("N", CultureInfo.InvariantCulture)), ("sortBy", "DateCreated"), ("sortOrder", "Descending"), ("isPlayed", "false"), ("limit", "60"))
                        : Query(("parentId", library.Id.ToString("N", CultureInfo.InvariantCulture)), ("sortBy", "DateCreated"), ("sortOrder", "Descending"), ("limit", "60"));
                    rows.Add(mixed);
                    break;
                case HomeRowKind.Live:
                    rows.Add(ByParent(library.Id, Options(110, "SQUARE", "PRIMARY", titles: true, scale: "FIT")));
                    break;
                case HomeRowKind.Library when hideWatched:
                    var unwatched = Row("CustomEndpoint", Options(172, "TALL", "PRIMARY"));
                    unwatched["title"] = library.Title ?? string.Empty;
                    unwatched["endpoint"] = "Items";
                    unwatched["query"] = Query(
                        ("parentId", library.Id.ToString("N", CultureInfo.InvariantCulture)),
                        ("sortBy", "DateCreated"),
                        ("sortOrder", "Descending"),
                        ("isPlayed", "false"),
                        ("limit", "60"));
                    rows.Add(unwatched);
                    break;
                case HomeRowKind.Library:
                    rows.Add(ByParent(library.Id, Options(172, "TALL", "PRIMARY")));
                    break;
            }

            foreach (var slot in becauseAfter.GetValueOrDefault(at) ?? new List<int>())
            {
                var row = Row("CustomEndpoint", Options(172, "WIDE", "THUMB"));
                row["title"] = because[slot];
                row["endpoint"] = "Portalito/BecauseYouWatched";
                row["query"] = Query(("slot", slot.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("title", because[slot]));
                rows.Add(row);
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

    /// <summary>
    /// Each library's kind by id, worked out from its folder's marker files at most once a minute: the home is asked
    /// for on every app start, and each library otherwise cost several directory listings (thousands of entries for
    /// the larger ones) per request.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (DateTime At, HomeLibrary Kind)> Classified = new();

    private static HomeLibrary Classify(CollectionFolder library)
    {
        var now = DateTime.UtcNow;
        if (Classified.TryGetValue(library.Id, out var known) && now - known.At < TimeSpan.FromMinutes(1))
        {
            // The title as it is now (a library renamed within the minute), not as it was kept.
            return known.Kind with
            {
                Title = known.Kind.Kind switch
                {
                    HomeRowKind.ForYou => library.PhysicalLocations.Select(ForYou.TitleFor).FirstOrDefault(),
                    HomeRowKind.Library or HomeRowKind.Wide => library.Name,
                    _ => known.Kind.Title,
                },
            };
        }

        var kind = ClassifyNow(library);
        Classified[library.Id] = (now, kind);
        return kind;
    }

    private static HomeLibrary ClassifyNow(CollectionFolder library)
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

        if (Has(RecentLibraries.Top.MarkerFile))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Wide, library.Name);
        }

        if (Has("portalito-personal-*.txt"))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Mixed, library.Name);
        }

        // "Hoy en vivo" is for the apps without "Destacados"; Wholphin opens on the events already.
        if (Has(RecentLibraries.Today.MarkerFile))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Skip);
        }

        if (Has("portalito-envivo-*.txt"))
        {
            return new HomeLibrary(library.Id, HomeRowKind.Live);
        }

        return library.CollectionType switch
        {
            CollectionType.movies or CollectionType.tvshows or CollectionType.homevideos or null => new HomeLibrary(library.Id, HomeRowKind.Library, library.Name, IsNew: Has("portalito-novedades-*.txt")),
            _ => new HomeLibrary(library.Id, HomeRowKind.Skip),
        };
    }

    private static JsonArray Query(params (string Key, int Value)[] entries)
        => Query(entries.Select(e => (e.Key, e.Value.ToString(CultureInfo.InvariantCulture))).ToArray());

    private static JsonArray Query(params (string Key, string Value)[] entries)
        => new(entries.Select(e => (JsonNode)new JsonObject { ["key"] = e.Key, ["value"] = e.Value }).ToArray());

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
