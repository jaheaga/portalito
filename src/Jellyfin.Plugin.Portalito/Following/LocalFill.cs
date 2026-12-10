using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Portalito.Following;

/// <summary>An episode file of a local library (not the portal's), as the fill needs it.</summary>
/// <param name="EpisodeEnd">The last episode a file holding several covers (S01E09-E10), null for one.</param>
public sealed record LocalEpisode(int Season, int Episode, string Path, string? Title = null, string? Plot = null, DateTime? Aired = null, long? RunTimeTicks = null, int? EpisodeEnd = null);

/// <summary>
/// The local fill (<see cref="Configuration.PluginConfiguration.LocalFillLibraries"/>): an episode the portal doesn't have
/// yet but a local library does joins the portal show's mirrored folder, as a link to the local file plus its NFO, so it
/// plays inside the same show: same series item, so the same Next Up and the same watch data (Jellyfin keys an
/// episode's by its series' key plus season and episode number, so it carries over to the portal's copy when that arrives).
/// <para>
/// The files are named <c>fill-SxxEyy.*</c> -- not <c>SxxEyy.fill.*</c>: Jellyfin skips a file whose name starts like
/// the portal's <c>SxxEyy.strm</c> once that exists, which dropped the fill (and its watch data) before it could be
/// carried over. The mirror's cleanup (<see cref="FollowWriter"/>) leaves them alone, the
/// fill pass owns them, and <see cref="FollowPlaybackFilter.IsMirrored"/> treats them as the local files they are.
/// </para>
/// </summary>
public static partial class LocalFill
{
    /// <summary>What a fill file's name starts with, before its <c>SxxEyy</c>.</summary>
    public const string Prefix = "fill-";

    private static readonly string[] SidecarExtensions = { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup" };

    /// <summary>Whether a file name is one the fill wrote (<c>fill-S01E09.mkv</c>, <c>fill-S01E09.nfo</c>, <c>fill-S01E09.es.srt</c>).</summary>
    public static bool IsFillName(string? fileName) => fileName is not null && FillName().IsMatch(fileName);

    /// <summary>Whether a path is a file the fill wrote.</summary>
    public static bool IsFillPath(string? path) => path is not null && IsFillName(System.IO.Path.GetFileName(path));

    /// <summary>
    /// The local episodes that fill a portal show: in the portal's latest season, the local episodes right after its last
    /// one, in an unbroken run (S01E09, S01E10... up to the first one missing). Never a gap in the middle, never a season
    /// the portal doesn't have, never a new fill in an earlier season (a show the portal splits into seasons a local
    /// library numbers as one -- S01E27 there is S02E01 on the portal), and nothing when the local files don't also have
    /// the portal's last episode (the two number it differently). A fill already in place (<paramref name="existing"/>)
    /// stays while the portal still lacks that episode and the local file is there, even once the portal starts a new
    /// season: someone may be halfway through it.
    /// </summary>
    public static IReadOnlyList<LocalEpisode> Plan(IEnumerable<(int Season, int Episode)> portal, IEnumerable<LocalEpisode> local, IEnumerable<(int Season, int Episode)>? existing = null)
    {
        var portalSet = portal.Where(p => p.Season > 0 && p.Episode > 0).ToHashSet();
        var last = portalSet.GroupBy(p => p.Season).ToDictionary(g => g.Key, g => g.Max(p => p.Episode));

        // Every number a file covers points at it (a file holding E09-E10 answers for both); the first path wins a tie.
        var mine = new Dictionary<int, Dictionary<int, LocalEpisode>>();
        foreach (var l in local.Where(l => l.Season > 0 && l.Episode > 0).OrderBy(l => l.Path, StringComparer.Ordinal))
        {
            if (!mine.TryGetValue(l.Season, out var numbers))
            {
                mine[l.Season] = numbers = new Dictionary<int, LocalEpisode>();
            }

            for (var n = l.Episode; n <= Math.Max(l.Episode, l.EpisodeEnd ?? l.Episode); n++)
            {
                numbers.TryAdd(n, l);
            }
        }

        var fills = new List<LocalEpisode>();
        void Add(LocalEpisode episode)
        {
            if (!fills.Any(f => f.Season == episode.Season && f.Episode == episode.Episode))
            {
                fills.Add(episode);
            }
        }

        if (last.Count > 0)
        {
            var (season, lastEpisode) = last.MaxBy(p => p.Key);
            if (mine.TryGetValue(season, out var episodes) && episodes.ContainsKey(lastEpisode))
            {
                for (var next = lastEpisode + 1; episodes.TryGetValue(next, out var episode); next++)
                {
                    if (episode.Episode <= lastEpisode)
                    {
                        break; // a file holding the portal's last episode and the next: the portal has its start
                    }

                    Add(episode);
                }
            }
        }

        foreach (var (season, number) in existing ?? Array.Empty<(int, int)>())
        {
            if (!portalSet.Contains((season, number)) && mine.TryGetValue(season, out var episodes) && episodes.TryGetValue(number, out var episode) && episode.Episode == number)
            {
                Add(episode);
            }
        }

        return fills.OrderBy(f => f.Season).ThenBy(f => f.Episode).ToList();
    }

    /// <summary>The fills a show folder holds now, by their <c>fill-SxxEyy.nfo</c>.</summary>
    public static IReadOnlyList<(int Season, int Episode)> ExistingFills(string showDir)
        => !Directory.Exists(showDir)
            ? Array.Empty<(int, int)>()
            : Directory.EnumerateFiles(showDir, Prefix + "*.nfo", SearchOption.AllDirectories)
                .Select(f => FillNfoName().Match(System.IO.Path.GetFileName(f)))
                .Where(m => m.Success)
                .Select(m => (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture)))
                .ToList();

    /// <summary>A fill's file stem relative to its show folder (<c>Season 01/fill-S01E09</c>).</summary>
    public static string Stem(int season, int episode) => FollowFiles.SeasonFolder(season) + "/" + Prefix + FollowFiles.EpisodeBase(season, episode);

    /// <summary>The portal episodes a mirrored show folder holds: its <c>Season NN/SxxEyy.strm</c> files.</summary>
    public static IReadOnlyList<(int Season, int Episode)> PortalEpisodes(string showDir)
    {
        if (!Directory.Exists(showDir))
        {
            return Array.Empty<(int, int)>();
        }

        return Directory.EnumerateFiles(showDir, "*.strm", SearchOption.AllDirectories)
            .Select(f => StrmName().Match(System.IO.Path.GetFileName(f)))
            .Where(m => m.Success)
            .Select(m => (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture)))
            .ToList();
    }

    /// <summary>
    /// A mirrored show's TMDB id, title and date added (what its episodes carry, so a Novedades row keeps its order), from
    /// its <c>tvshow.nfo</c>; null id when it has none.
    /// </summary>
    public static (int? TmdbId, string? Title, string? DateAdded) ShowInfo(string showDir)
    {
        try
        {
            var root = XDocument.Load(System.IO.Path.Combine(showDir, "tvshow.nfo")).Root;
            var tmdb = int.TryParse(root?.Element(FollowFiles.TmdbElement)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : (int?)null;
            return (tmdb, root?.Element("title")?.Value, root?.Element("dateadded")?.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return (null, null, null);
        }
    }

    /// <summary>
    /// Makes a show folder's fill files exactly <paramref name="fills"/>: a link to each local file (and its subtitle
    /// files) plus an NFO, and nothing more -- a fill the portal now has, or one no longer local, is removed. A folder
    /// whose <c>tvshow.nfo</c> is gone only loses its fill files, and no folder is ever created.
    /// Returns whether anything changed. <paramref name="link"/> creates a symbolic link (a parameter for the tests).
    /// </summary>
    public static bool Apply(string showDir, string? showTitle, IReadOnlyList<LocalEpisode> fills, string? dateAdded = null, Action<string, string>? link = null)
    {
        if (!File.Exists(System.IO.Path.Combine(showDir, "tvshow.nfo")))
        {
            fills = Array.Empty<LocalEpisode>(); // no longer a show (or a leftover): only its fill files go
        }

        link ??= (path, target) => File.CreateSymbolicLink(path, target);
        var wanted = new Dictionary<string, string?>(StringComparer.Ordinal); // relative path -> link target (null: the NFO)
        var nfos = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var episode in fills)
        {
            var stem = Stem(episode.Season, episode.Episode);
            wanted[stem + System.IO.Path.GetExtension(episode.Path)] = episode.Path;
            wanted[stem + ".nfo"] = null;
            nfos[stem + ".nfo"] = Nfo(showTitle, episode, dateAdded);
            foreach (var (suffix, sidecar) in Sidecars(episode.Path))
            {
                wanted[stem + suffix] = sidecar;
            }
        }

        var changed = false;
        if (Directory.Exists(showDir))
        {
            foreach (var file in Directory.EnumerateFiles(showDir, "*", SearchOption.AllDirectories).ToList())
            {
                var relative = System.IO.Path.GetRelativePath(showDir, file).Replace('\\', '/');
                if (IsFillName(System.IO.Path.GetFileName(file)) && !wanted.ContainsKey(relative))
                {
                    File.Delete(file);
                    changed = true;
                }
            }
        }

        foreach (var (relative, target) in wanted)
        {
            // Folders are never created here: the portal's season folder is there, or the mirror removed or moved the show
            // meanwhile and its folder must not come back.
            var path = System.IO.Path.Combine(showDir, relative);
            if (!Directory.Exists(System.IO.Path.GetDirectoryName(path)))
            {
                continue;
            }

            if (target is null)
            {
                var content = nfos[relative];
                if (!File.Exists(path) || File.ReadAllText(path) != content)
                {
                    File.WriteAllText(path, content);
                    changed = true;
                }

                continue;
            }

            var info = new FileInfo(path);
            if (info.Exists || info.LinkTarget is not null)
            {
                if (info.LinkTarget == target)
                {
                    continue;
                }

                File.Delete(path);
            }

            link(path, target);
            changed = true;
        }

        return changed;
    }

    /// <summary>A local file's subtitle files beside it (<c>name.es.srt</c>), as the suffix to keep (<c>.es.srt</c>) and their path.</summary>
    internal static IEnumerable<(string Suffix, string Path)> Sidecars(string videoPath)
    {
        var dir = System.IO.Path.GetDirectoryName(videoPath);
        var stem = System.IO.Path.GetFileNameWithoutExtension(videoPath);
        if (dir is null || !Directory.Exists(dir))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(dir, stem + ".*"))
        {
            var name = System.IO.Path.GetFileName(file);
            var suffix = name[stem.Length..];
            if (SidecarExtensions.Contains(System.IO.Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && SidecarSuffix().IsMatch(suffix))
            {
                yield return (suffix, file);
            }
        }
    }

    /// <summary>
    /// The NFO of a fill episode: the local item's title, plot, air date and runtime, and the show's date added (a
    /// Novedades row is ordered by it); no portal id (it isn't the portal's).
    /// </summary>
    public static string Nfo(string? showTitle, LocalEpisode episode, string? dateAdded = null)
    {
        var root = new XElement(
            "episodedetails",
            new XElement("title", string.IsNullOrWhiteSpace(episode.Title) ? "Episodio " + episode.Episode.ToString(CultureInfo.InvariantCulture) : episode.Title),
            FollowFiles.Optional("showtitle", showTitle),
            new XElement("season", episode.Season.ToString(CultureInfo.InvariantCulture)),
            new XElement("episode", episode.Episode.ToString(CultureInfo.InvariantCulture)),
            FollowFiles.Optional("plot", episode.Plot),
            FollowFiles.Optional("runtime", episode.RunTimeTicks is > 0 and var ticks ? Math.Max(1, (int)Math.Round(TimeSpan.FromTicks(ticks).TotalMinutes)).ToString(CultureInfo.InvariantCulture) : null),
            FollowFiles.Optional("aired", episode.Aired?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            FollowFiles.Optional("dateadded", dateAdded));
        return FollowFiles.Serialize(root);
    }

    [GeneratedRegex(@"^fill-S\d{2,}E\d{2,}([.-].+)?$")]
    private static partial Regex FillName();

    [GeneratedRegex(@"^S(?<s>\d{2,})E(?<e>\d{2,})\.strm$")]
    private static partial Regex StrmName();

    [GeneratedRegex(@"^fill-S(?<s>\d{2,})E(?<e>\d{2,})\.nfo$")]
    private static partial Regex FillNfoName();

    // ".srt", ".es.srt", ".spa.forced.srt", ".pt-BR.sdh.ass": a language and flags, not another video's name ("Show - 09.5.es.srt").
    [GeneratedRegex(@"^(\.[A-Za-z]{2,3}([-_][A-Za-z]{2,4})?)?(\.(forced|default|sdh|cc|hi))*\.[A-Za-z]{3}$", RegexOptions.IgnoreCase)]
    private static partial Regex SidecarSuffix();
}
