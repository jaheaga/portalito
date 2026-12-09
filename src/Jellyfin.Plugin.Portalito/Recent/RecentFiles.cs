using System.Globalization;
using System.Xml.Linq;
using Jellyfin.Plugin.Portalito.Following;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>One movie of a "Novedades" library, as its files describe it.</summary>
public sealed record RecentMovie(
    string ContentId,
    string Title,
    DateTime Released,
    int? Year = null,
    string? OriginalTitle = null,
    string? Plot = null,
    float? Rating = null,
    IReadOnlyList<string>? Genres = null,
    long? RunTimeTicks = null,
    string? PosterUrl = null,
    string? BackdropUrl = null,
    string? ThumbUrl = null,
    string? LogoUrl = null,
    string? ImdbId = null,
    int? TmdbId = null,
    string? PosterFallbackUrl = null,
    int? Votes = null,
    DateTime? Added = null,
    string? OwnerTag = null,
    string? ShownTitle = null);

/// <summary>
/// The "Novedades · Películas" library's on-disk layout, as Jellyfin's movie resolver reads it: one folder per movie,
/// <c>Title (Year) [portalito-id]</c>, holding <c>movie.strm</c> (the never-expiring play URL), <c>movie.nfo</c> and the
/// images under Jellyfin's local names. The NFO's <c>dateadded</c> is the release date, so the library's "Recently
/// added" row lists the newest releases first -- or <see cref="RecentMovie.Added"/>, the place a ranked library gives it.
/// Pure: no file system, no Jellyfin.
/// </summary>
public static class RecentFiles
{
    /// <summary>
    /// The TMDB id a movie folder's <c>movie.nfo</c> carries (<c>&lt;uniqueid type="tmdb"&gt;</c>); null when it has none or
    /// can't be read.
    /// </summary>
    public static int? TmdbOfMovieFolder(string folder)
    {
        try
        {
            var nfo = Path.Combine(folder, MovieStem + ".nfo");
            if (!File.Exists(nfo))
            {
                return null;
            }

            var id = System.Xml.Linq.XDocument.Load(nfo).Root?.Elements("uniqueid")
                .FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase))?.Value;
            return int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var tmdb) ? tmdb : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="newest"/> with each movie that is the same TMDB title as one someone is watching here
    /// (<paramref name="watched"/>: content id -> TMDB id) taken as that copy instead. The portal often has two copies of a
    /// movie, and the match can land on the other one from one day to the next: the library then held the copy in
    /// progress (kept for its viewer) and the new one, the same movie twice. Only when the copy keeps its folder (same
    /// title and year: Jellyfin then keeps the item, its art and its subtitles) and the new copy isn't itself watched.
    /// <paramref name="watched"/> maps a content id to its TMDB id and folder name.
    /// </summary>
    public static IReadOnlyList<RecentMovie> PreferWatchedCopies(IReadOnlyList<RecentMovie> newest, IReadOnlyDictionary<string, (int Tmdb, string Folder)> watched)
    {
        var listed = newest.Select(m => m.ContentId).ToHashSet(StringComparer.Ordinal);
        var result = new List<RecentMovie>(newest.Count);
        foreach (var movie in newest)
        {
            var copy = movie.TmdbId is { } tmdb && !watched.ContainsKey(movie.ContentId)
                ? watched.Where(w => w.Value.Tmdb == tmdb && w.Key != movie.ContentId && !listed.Contains(w.Key)
                                     && MovieFolder(movie with { ContentId = w.Key }) == w.Value.Folder)
                    .Select(w => w.Key).OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault()
                : null;
            if (copy is not null)
            {
                listed.Add(copy);
                result.Add(movie with { ContentId = copy });
            }
            else
            {
                result.Add(movie);
            }
        }

        return result;
    }

    /// <summary>The movie file's name without extension; its subtitles become <c>movie.&lt;lang&gt;.srt</c>.</summary>
    public const string MovieStem = "movie";

    /// <summary>A movie's folder: its title and year, tagged with its contentId (<see cref="FollowFiles.ShowIdOfFolder"/> reads it back).</summary>
    public static string MovieFolder(RecentMovie movie)
        => FollowFiles.ShowFolder(movie.Year is { } year ? $"{movie.Title} ({year.ToString(CultureInfo.InvariantCulture)})" : movie.Title, movie.ContentId);

    /// <summary>A movie's text files, by path relative to its folder. <paramref name="playUrl"/> gives the stream URL from (contentId, seriesId).</summary>
    public static IReadOnlyDictionary<string, string> TextFiles(RecentMovie movie, Func<string, string, string> playUrl)
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MovieStem + ".strm"] = playUrl(movie.ContentId, string.Empty) + "\n",
            [MovieStem + ".nfo"] = MovieNfo(movie),
        };

    /// <summary>
    /// The movie's images by the name Jellyfin's local image provider reads (poster, backdrop, landscape, logo); absent
    /// ones skipped. The poster is offered twice, the portal's then TMDB's: the writer keeps the first that downloads,
    /// and many portal poster links are dead (the CDN answers an error -- measured 2026-12-01, over half the newest movies).
    /// </summary>
    public static IEnumerable<(string Name, string Url)> Images(RecentMovie movie)
    {
        var fallback = movie.PosterFallbackUrl != movie.PosterUrl ? movie.PosterFallbackUrl : null;
        foreach (var (name, url) in new[] { ("poster", movie.PosterUrl), ("poster", fallback), ("backdrop", movie.BackdropUrl), ("landscape", movie.ThumbUrl ?? movie.BackdropUrl), ("logo", movie.LogoUrl) })
        {
            if (url is not null)
            {
                yield return (name, url);
            }
        }
    }

    public static string MovieNfo(RecentMovie movie)
    {
        var released = movie.Released.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var root = new XElement(
            "movie",
            // The name shown (TMDB's Latin American title when it's better, TmdbClient.LatinTitle); the folder keeps the
            // portal's, so the title's item and watch history stay the same when it changes.
            new XElement("title", movie.ShownTitle ?? movie.Title),
            FollowFiles.Optional("originaltitle", movie.OriginalTitle),
            FollowFiles.Optional("plot", movie.Plot),
            FollowFiles.Optional("year", movie.Year?.ToString(CultureInfo.InvariantCulture)),
            new XElement("premiered", released),

            // What orders the "Recently added" row: Jellyfin reads it as the item's DateCreated. The release day, or
            // the time a ranked library gives the movie's place (RecentPlanner.RankAdded).
            new XElement("dateadded", (movie.Added ?? movie.Released.Date).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
            FollowFiles.Optional("rating", movie.Rating is > 0 and var rating ? rating.ToString("0.0", CultureInfo.InvariantCulture) : null),
            FollowFiles.Optional("runtime", movie.RunTimeTicks is > 0 and var ticks ? Math.Max(1, (int)Math.Round(TimeSpan.FromTicks(ticks).TotalMinutes)).ToString(CultureInfo.InvariantCulture) : null),
            (movie.Genres ?? Array.Empty<string>()).Select(g => new XElement("genre", g)),
            new XElement("uniqueid", new XAttribute("type", FollowFiles.ProviderKey), new XAttribute("default", "true"), movie.ContentId),

            // Jellyfin keys a movie's watch data by its IMDb/TMDB id when it has one, so progress survives the folder
            // moving (a retitled movie) -- as the Custom id does for a "Siguiendo" show.
            FollowFiles.Optional("uniqueid", movie.ImdbId) is { } imdb ? WithType(imdb, "imdb") : null,
            FollowFiles.Optional("uniqueid", movie.TmdbId?.ToString(CultureInfo.InvariantCulture)) is { } tmdb ? WithType(tmdb, "tmdb") : null,

            // Users who can't open the Portalito channel have it blocked (FollowLibrary.HideAndShareAsync).
            new XElement("tag", FollowFiles.HiddenTag),

            // A "Para ti" title: blocked for everyone but its owner (FollowLibrary.HideAndShareAsync), search included.
            FollowFiles.Optional("tag", movie.OwnerTag));
        return FollowFiles.Serialize(root);
    }

    /// <summary>Sets a movie folder's <c>dateadded</c> (its place in the row) without rewriting it; whether it changed.</summary>
    public static bool RedateMovie(string movieDir, DateTime added)
        => File.Exists(Path.Combine(movieDir, MovieStem + ".nfo"))
           && SetDateAdded(Path.Combine(movieDir, MovieStem + ".nfo"), added.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

    /// <summary>
    /// Sets a mirrored show's date in its files without rewriting them: <c>tvshow.nfo</c> and every episode's NFO (the
    /// <c>SxxEyy</c> files) -- what orders a TV library's "Recently added" row (see <see cref="FollowFiles.EpisodeAdded"/>).
    /// Returns whether a file changed.
    /// </summary>
    public static bool Redate(string showDir, DateTime added)
    {
        if (!Directory.Exists(showDir))
        {
            return false;
        }

        var episodes = Directory.EnumerateFiles(showDir, "S*E*.nfo", SearchOption.AllDirectories)
            .Where(path => EpisodeNumber(Path.GetFileNameWithoutExtension(path)) is not null);
        var text = added.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var changed = SetDateAdded(Path.Combine(showDir, "tvshow.nfo"), text);
        foreach (var nfo in episodes)
        {
            changed |= SetDateAdded(nfo, text);
        }

        return changed;
    }

    /// <summary>(season, episode) from an episode file name written by <see cref="FollowFiles.EpisodeBase"/> ("S01E05").</summary>
    internal static (int Season, int Episode)? EpisodeNumber(string name)
    {
        var e = name.IndexOf('E', StringComparison.Ordinal);
        return name.Length > 3 && name[0] == 'S' && e > 1
               && int.TryParse(name.AsSpan(1, e - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var season)
               && int.TryParse(name.AsSpan(e + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var episode)
            ? (season, episode)
            : null;
    }

    private static bool SetDateAdded(string nfo, string text)
    {
        if (!File.Exists(nfo))
        {
            return false;
        }

        var doc = XDocument.Load(nfo);
        if (doc.Root is not { } root || root.Element("dateadded")?.Value == text)
        {
            return false;
        }

        root.SetElementValue("dateadded", text);
        File.WriteAllText(nfo, FollowFiles.Serialize(root));
        return true;
    }

    private static XElement WithType(XElement element, string type)
    {
        element.SetAttributeValue("type", type);
        return element;
    }
}
