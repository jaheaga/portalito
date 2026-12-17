using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Catalog;
using Jellyfin.Plugin.Portalito.Configuration;
using Jellyfin.Plugin.Portalito.Following;

namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>A series season a library may pick, with what TMDB needs to rate its show.</summary>
public sealed record SeasonCandidate(string SeasonId, DateTime Released, string Name, string? Alias, string? ImdbId);

/// <summary>A candidate title with its release day and TMDB's rating of it (null when TMDB doesn't know it).</summary>
public sealed record Rated<T>(T Item, DateTime Released, double? Rating, int? Votes, int? TmdbId = null);

/// <summary>
/// A row kept as its own library, under <see cref="Name"/>: a Destacado row found by <see cref="RowLabel"/>, or the
/// library's own <see cref="Row"/> when it defines one.
/// </summary>
public sealed record CategoryLibrary(string RowLabel, string Name, Metadata.FeaturedRow? Row = null);

/// <summary>
/// One home-screen library the settings describe (<see cref="RecentLibraries.Plan"/>): its key and name, whether the
/// user has it switched on, and why it can't be built right now (<see cref="Problem"/>, null when it can).
/// <see cref="Marker"/> and <see cref="Root"/> say which library on the server is this one (null only for an entry that
/// can never be one of ours, e.g. a custom row named like a built-in library); <see cref="Spec"/> is null while its kind
/// isn't known (an unknown or mixed row). A Novedades library reads <see cref="Catalog"/>, a live one the channel's
/// "TV en vivo" folder <see cref="LiveFolder"/> (with <see cref="Iptv"/>, the IPTV account's live category of that name), a "Para ti" one the watch history of <see cref="ForUser"/>, any other
/// one <see cref="Row"/>. A personal one (<c>PersonalLibraries</c>) belongs to <see cref="Owner"/> and mixes the movies and
/// series of its <see cref="Rows"/>.
/// </summary>
public sealed record PlannedLibrary(
    string Key,
    string Name,
    LibraryGroup Group,
    bool Enabled,
    string? Problem,
    MirrorLibrarySpec? Spec,
    string? Root,
    bool Shows,
    string? Catalog,
    Metadata.FeaturedRow? Row,
    string? Marker,
    string? LiveFolder = null,
    Guid? ForUser = null,
    bool Iptv = false,
    Guid? Owner = null,
    IReadOnlyList<Metadata.FeaturedRow>? Rows = null)
{
    /// <summary>Whether the library is synced: switched on and buildable.</summary>
    public bool Active => Enabled && Problem is null && Spec is not null && Root is not null;

    /// <summary>
    /// Whether the user wants the library kept: switched on, even if it can't be built right now (no TMDB key for a
    /// while, a catalog cleared by mistake). Only a library nobody wants is removed (<see cref="RecentLibraries.Stale"/>).
    /// </summary>
    public bool Wanted => Enabled && Marker is not null && Root is not null;
}

/// <summary>
/// A row made for one person (<c>PersonalLibraries</c>): the user name it's for, the library's name, and its TMDB rows --
/// movies and series together in one library.
/// </summary>
public sealed record PersonalLibrary(string User, string Name, IReadOnlyList<Metadata.FeaturedRow> Rows);

/// <summary>A user a "Para ti" library is made for: their id (what names the library's key, folder and marker) and name.</summary>
public sealed record ForYouUser(Guid Id, string Name);

/// <summary>A library on the server that carries one of the plugin's markers: its name, folder and marker file.</summary>
public sealed record ExistingLibrary(string Name, string Location, string MarkerFile);

/// <summary>Where the "Novedades" and category libraries live and what each one is.</summary>
public static partial class RecentLibraries
{
    /// <summary>The movies library: visible, a movie library, recognized by its own marker file.</summary>
    public static readonly MirrorLibrarySpec Movies = new(
        "Películas nuevas",
        MediaBrowser.Model.Entities.CollectionTypeOptions.movies,
        "portalito-novedades-peliculas.txt",
        Hidden: false,
        new[] { "Movie" });

    /// <summary>The series library: visible, a TV library, recognized by its own marker file.</summary>
    public static readonly MirrorLibrarySpec Series = new(
        "Series nuevas",
        MediaBrowser.Model.Entities.CollectionTypeOptions.tvshows,
        "portalito-novedades-series.txt",
        Hidden: false,
        new[] { "Series", "Season", "Episode" });

    /// <summary>The anime library: like <see cref="Series"/>, from its own catalog.</summary>
    public static readonly MirrorLibrarySpec Anime = new(
        "Anime nuevo",
        MediaBrowser.Model.Entities.CollectionTypeOptions.tvshows,
        "portalito-novedades-anime.txt",
        Hidden: false,
        new[] { "Series", "Season", "Episode" });

    public const string MarkerText =
        "Biblioteca \"Novedades\": la escribe el plugin Portalito con los estrenos más recientes de su catálogo, para la\n"
        + "fila \"Agregado recientemente\" de Jellyfin. No la edites a mano: cada sincronización la reescribe.\n";

    /// <summary>The folder holding every "Novedades" library: the configured one, else <c>portalito/novedades</c> under Jellyfin's data folder.</summary>
    public static string Root(PluginConfiguration config, string dataPath)
        => Path.GetFullPath(string.IsNullOrWhiteSpace(config.RecentLibraryPath)
            ? Path.Combine(dataPath, "portalito", "novedades")
            : config.RecentLibraryPath.Trim());

    /// <summary>The movies library's own folder.</summary>
    public static string MoviesRoot(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "peliculas");

    /// <summary>The series library's own folder.</summary>
    public static string SeriesRoot(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "series");

    /// <summary>The anime library's own folder.</summary>
    public static string AnimeRoot(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "anime");

    /// <summary>
    /// The library a Destacado row becomes (<c>CategoryLibraries</c>): a TV library for a row of series, a movie library
    /// for one of movies; visible, with its own marker file.
    /// </summary>
    public static MirrorLibrarySpec Category(string name, bool series, string? folder = null) => new(
        name,
        series ? MediaBrowser.Model.Entities.CollectionTypeOptions.tvshows : MediaBrowser.Model.Entities.CollectionTypeOptions.movies,
        CategoryMarker(folder ?? name),
        Hidden: false,
        series ? new[] { "Series", "Season", "Episode" } : new[] { "Movie" });

    /// <summary>The marker file of the category library called <paramref name="name"/>.</summary>
    public static string CategoryMarker(string name) => "portalito-categoria-" + Slug(name) + ".txt";

    /// <summary>A category library's own folder, under <c>categorias</c>.</summary>
    public static string CategoryRoot(PluginConfiguration config, string dataPath, string name) => Path.Combine(Root(config, dataPath), "categorias", Slug(name));

    /// <summary>The folder holding the "En vivo" libraries, one sub-folder each.</summary>
    public static string LiveRoot(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "envivo");

    /// <summary>The library of the live folder called <paramref name="folder"/>: "En vivo · Deportes".</summary>
    public static string LiveName(string folder) => "En vivo · " + folder;

    /// <summary>The key of the "Hoy en vivo" library in the plan and in <c>DisabledLibraries</c>.</summary>
    public const string TodayKey = "live__today"; // the double underscore: no folder's "live-" + slug key reads the same

    /// <summary>
    /// The folder of the "Hoy en vivo" library under <see cref="LiveRoot"/>. It starts like an IPTV folder
    /// (<see cref="Live.IptvLive.FolderPrefix"/>) so no lookup for a portal channel's copy (<see cref="Events.LiveCopies"/>)
    /// takes an event's file for the channel's, while an IPTV channel's event still plays like its channel; the double
    /// underscore keeps it apart from every category's (<see cref="Slug"/> never starts with one).
    /// </summary>
    public const string TodayFolder = "iptv__hoy";

    /// <summary>The stand-in "TV en vivo" folder of the "Hoy en vivo" plan entry: no folder of the portal's, no slug of its own.</summary>
    public const string TodayLiveFolder = "∙";

    /// <summary>
    /// "Hoy en vivo": today's featured events (<see cref="Events.FeaturedEvents"/>) as a row of cards, right after "Para ti",
    /// for the apps without the "Destacados" banner (Roku, the TV apps on the web client, Android TV's own app). The sync
    /// creates and shares it; <see cref="Events.TodayRow"/> writes its files as events come and go.
    /// </summary>
    public static readonly MirrorLibrarySpec Today = new(
        "Hoy en vivo",
        MediaBrowser.Model.Entities.CollectionTypeOptions.homevideos,
        "portalito-envivo-" + TodayFolder + ".txt",
        Hidden: false,
        new[] { "Video" });

    /// <summary>The "Hoy en vivo" library's folder.</summary>
    public static string TodayRoot(PluginConfiguration config, string dataPath) => Path.Combine(LiveRoot(config, dataPath), TodayFolder);

    /// <summary>
    /// The library a "TV en vivo" folder becomes: a home-videos library (Jellyfin shows its home row as wide cards, which
    /// suit channel logos), visible, with its own marker file.
    /// </summary>
    public static MirrorLibrarySpec Live(string folder) => new(
        LiveName(folder),
        MediaBrowser.Model.Entities.CollectionTypeOptions.homevideos,
        "portalito-envivo-" + Slug(folder) + ".txt",
        Hidden: false,
        new[] { "Video" });

    /// <summary>The key that switches every "Para ti" library off at once in <c>DisabledLibraries</c> (new users too).</summary>
    public const string ForYouGroupKey = "for-you";

    /// <summary>A user's "Para ti" key in <c>DisabledLibraries</c>: <c>for-you-&lt;user id&gt;</c> (stable across renames).</summary>
    public static string ForYouKey(Guid user) => ForYouGroupKey + "-" + user.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The folder holding the "Para ti" libraries, one sub-folder per user.</summary>
    public static string ForYouRoot(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "parati");

    /// <summary>
    /// A user's "Para ti" library: a mixed library (no collection type) -- movies and series side by side, and the only kind
    /// jellyfin-web draws as wide 16:9 cards in the home row (portrait for movies/TV, square for home videos; measured in the
    /// 12.4 web bundle) -- visible only to <paramref name="user"/>, with its own marker file.
    /// </summary>
    public static MirrorLibrarySpec ForYou(ForYouUser user) => new(
        "Para ti · " + user.Name,
        null,
        "portalito-parati-" + user.Id.ToString("N", CultureInfo.InvariantCulture) + ".txt",
        Hidden: false,
        new[] { "Movie", "Series", "Season", "Episode" },
        OnlyFor: user.Id);

    /// <summary>The "Top 10 de hoy" library's key in <c>DisabledLibraries</c>.</summary>
    public const string TopKey = "top-10";

    /// <summary>How many titles "Top 10 de hoy" holds.</summary>
    public const int TopCount = 10;

    /// <summary>
    /// "Top 10 de hoy": today's ten most popular movies and series on TMDB that the portal has, ranked -- a mixed library
    /// like "Para ti" (wide cards on the web), shared with everyone, with its own folder under <c>categorias</c>.
    /// </summary>
    public static readonly MirrorLibrarySpec Top = new(
        "Top 10 de hoy",
        null,
        CategoryMarker("Top 10 de hoy"),
        Hidden: false,
        new[] { "Movie", "Series", "Season", "Episode" });

    /// <summary>The folder holding the personal libraries (<c>PersonalLibraries</c>), one sub-folder per user and library.</summary>
    public static string PersonalRoot(PluginConfiguration config, string dataPath, Guid user, string name)
        => Path.Combine(PersonalBase(config, dataPath), user.ToString("N", CultureInfo.InvariantCulture), Slug(name));

    /// <summary>The folder every personal library lives under.</summary>
    public static string PersonalBase(PluginConfiguration config, string dataPath) => Path.Combine(Root(config, dataPath), "personal");

    /// <summary>A personal library's key in <c>DisabledLibraries</c>: <c>personal-&lt;user id&gt;-&lt;name&gt;</c>.</summary>
    public static string PersonalKey(Guid user, string name) => "personal-" + user.ToString("N", CultureInfo.InvariantCulture) + "-" + Slug(name);

    /// <summary>
    /// A personal library: mixed like "Para ti" (movies and series side by side, wide cards on the web), visible only to
    /// <paramref name="owner"/>, with its own marker file.
    /// </summary>
    public static MirrorLibrarySpec Personal(Guid owner, string name) => new(
        name,
        null,
        "portalito-personal-" + owner.ToString("N", CultureInfo.InvariantCulture) + "-" + Slug(name) + ".txt",
        Hidden: false,
        new[] { "Movie", "Series", "Season", "Episode" },
        OnlyFor: owner);

    /// <summary>
    /// How many movies and series a personal library keeps of <paramref name="movies"/> and <paramref name="shows"/> found,
    /// <paramref name="cap"/> in all: half each, and what one kind can't fill goes to the other.
    /// </summary>
    public static (int Movies, int Shows) Share(int movies, int shows, int cap)
    {
        var keptMovies = Math.Min(movies, Math.Max(cap / 2, cap - shows));
        return (keptMovies, Math.Min(shows, cap - keptMovies));
    }

    /// <summary>
    /// Parses <c>PersonalLibraries</c>: one library per line, <c>user: Name | source | key=value ...; source | key=value ...</c>
    /// -- the user it's for, then its name and one or more TMDB rows in Destacado's syntax (the first carries the name,
    /// the others only their source and parameters). Lines without a user, a name or a valid row are skipped, and so is a
    /// second line naming the same library for the same user.
    /// </summary>
    public static IReadOnlyList<PersonalLibrary> ParsePersonal(string? configured)
    {
        var list = new List<PersonalLibrary>();
        foreach (var line in (configured ?? string.Empty).Split(new[] { '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            var bar = line.IndexOf('|');
            if (colon <= 0 || bar < 0 || bar < colon)
            {
                continue;
            }

            var user = line[..colon].Trim();
            var parts = line[(colon + 1)..].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var first = parts.Length > 0 ? DiscoveryBrowser.ParseRows(parts[0]) : Array.Empty<Metadata.FeaturedRow>();
            if (user.Length == 0 || first is not [var head] || Slug(head.Label).Length == 0)
            {
                continue;
            }

            var rows = new List<Metadata.FeaturedRow> { head };
            foreach (var more in parts.Skip(1))
            {
                if (DiscoveryBrowser.ParseRows(head.Label + " | " + more) is [var row])
                {
                    rows.Add(row);
                }
            }

            if (!list.Any(p => string.Equals(p.User, user, StringComparison.OrdinalIgnoreCase) && Slug(p.Name) == Slug(head.Label)))
            {
                list.Add(new PersonalLibrary(user, head.Label.Trim(), rows));
            }
        }

        return list;
    }

    /// <summary>
    /// Parses <c>LiveLibraryFolders</c>: "TV en vivo" folder names separated by <c>;</c> or new lines, in order; blanks
    /// and repeats (by folder slug) skipped.
    /// </summary>
    public static IReadOnlyList<string> ParseLiveFolders(string? configured)
        => (configured ?? string.Empty)
            .Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .DistinctBy(Slug)
            .ToList();

    /// <summary>An IPTV live category kept as a library: the account's category name and the name its library shows.</summary>
    public sealed record IptvLiveFolder(string Category, string Name);

    /// <summary>
    /// Parses <c>IptvLiveLibraryFolders</c>: IPTV live category names separated by <c>;</c> or new lines, in order, each
    /// optionally <c>Category = Name to show</c> (split at the last <c>=</c>; without one, the category's own name, trimmed
    /// of the symbols panels decorate names with). Blanks, entries whose category has no ASCII letter or digit, and repeats (by
    /// category slug) are skipped.
    /// </summary>
    public static IReadOnlyList<IptvLiveFolder> ParseIptvLiveFolders(string? configured)
        => (configured ?? string.Empty)
            .Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(entry =>
            {
                var at = entry.LastIndexOf('=');
                var category = (at < 0 ? entry : entry[..at]).Trim();
                var shown = at < 0 ? string.Empty : entry[(at + 1)..].Trim();
                // A name given goes through the same cleaning: a library can't be named with a path separator.
                return new IptvLiveFolder(category, PlainName(shown.Length > 0 ? shown : category));
            })
            .Where(f => HasSlug(f.Category) && f.Name.Length > 0)
            .DistinctBy(f => Slug(f.Category))
            .ToList();

    /// <summary>Whether a name has a slug of its own (an ASCII letter or digit); one that doesn't would read as <see cref="Slug"/>'s fallback.</summary>
    internal static bool HasSlug(string name) => name.Normalize(System.Text.NormalizationForm.FormD).Any(char.IsAsciiLetterOrDigit);

    /// <summary>A category name without the symbols and emoji around it: its letters, digits and inner punctuation, single-spaced.</summary>
    internal static string PlainName(string name)
    {
        var kept = new System.Text.StringBuilder();
        foreach (var ch in name)
        {
            kept.Append(char.IsLetterOrDigit(ch) || ch is '+' or '&' or '-' or '.' or '\'' ? ch : ' ');
        }

        return string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('-', '.', '\'', '&', ' ');
    }

    /// <summary>The key of the IPTV live category's library in the plan.</summary>
    public static string IptvLiveKey(string category) => category == IptvEventsCategory ? "iptv-live__events" : "iptv-live-" + Slug(category);

    /// <summary>
    /// The stand-in category of the "En vivo · Eventos" library (<c>IptvEventChannels</c>): it has no slug, so
    /// <see cref="ParseIptvLiveFolders"/> never yields it and no account category can be taken for it.
    /// </summary>
    public const string IptvEventsCategory = "\u2217";

    /// <summary>The name the IPTV event channels' library shows after "En vivo · ".</summary>
    public const string IptvEventsName = "Eventos";

    /// <summary>Parses <c>IptvEventChannels</c>: parts of channel names, separated by <c>;</c> or new lines, as <see cref="MatchKey"/>s; blanks and repeats skipped.</summary>
    public static IReadOnlyList<string> ParseIptvEventChannels(string? configured)
        => (configured ?? string.Empty)
            .Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(MatchKey)
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// A name as the event-channel match reads it: uppercase, without accents, each run of anything but letters, digits
    /// and <c>+</c> one space, padded with a space at each end (so "DAZN" matches "DAZN 1" but not "DAZNX").
    /// </summary>
    public static string MatchKey(string name)
    {
        var builder = new System.Text.StringBuilder(" ");
        foreach (var ch in name.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch) || ch == '+')
            {
                builder.Append(char.ToUpperInvariant(ch));
            }
            else if (builder[^1] != ' ')
            {
                builder.Append(' ');
            }
        }

        var key = builder.ToString().TrimEnd();
        return key.Length == 0 ? string.Empty : key + " ";
    }

    /// <summary>Whether a channel's cleaned name holds one of the parts <see cref="ParseIptvEventChannels"/> read.</summary>
    public static bool IsEventChannel(string cleanName, IReadOnlyList<string> parts)
    {
        var key = MatchKey(cleanName);
        return key.Length > 0 && parts.Any(p => key.Contains(p, StringComparison.Ordinal));
    }

    /// <summary>Whether an account category is one the event channels are never looked for in (adult channels).</summary>
    public static bool IsAdultCategory(string category)
    {
        var key = MatchKey(category);
        return key.Contains(" ADULT", StringComparison.Ordinal) || key.Contains(" XXX ", StringComparison.Ordinal) || key.Contains(" PORN", StringComparison.Ordinal)
            || key.Contains(" +18 ", StringComparison.Ordinal) || key.Contains(" 18+ ", StringComparison.Ordinal);
    }

    /// <summary>
    /// The folder name and marker part of an IPTV live library. The underscore keeps it apart from every portal folder's
    /// (<see cref="Slug"/> never yields one), so a portal folder and an IPTV category of the same name don't share files.
    /// </summary>
    internal static string IptvLiveFolderName(string category) => category == IptvEventsCategory ? "iptv__eventos" : "iptv_" + Slug(category);

    /// <summary>The library an IPTV live category becomes: like <see cref="Live"/>, under the name to show, with its own marker file.</summary>
    public static MirrorLibrarySpec IptvLive(IptvLiveFolder folder) => new(
        LiveName(folder.Name),
        MediaBrowser.Model.Entities.CollectionTypeOptions.homevideos,
        "portalito-envivo-" + IptvLiveFolderName(folder.Category) + ".txt",
        Hidden: false,
        new[] { "Video" });

    /// <summary>A name as a folder/file name part: lowercase ASCII letters and digits joined by dashes ("Disney+" -> "disney").</summary>
    public static string Slug(string name)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var ch in name.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark && builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "categoria" : slug;
    }

    /// <summary>
    /// Parses <c>CategoryLibraries</c>: entries separated by <c>;</c> or new lines (not commas: a row's parameters use
    /// them), each either a Destacado row's label, optionally renamed (<c>Originales Netflix = Netflix</c>), or a row of
    /// its own in Destacado's syntax, named by its label (<c>Acción | discover-movies | genre=28</c>). Blank or unknown
    /// entries are skipped, and so is a second entry whose library would share a folder with an earlier one.
    /// </summary>
    public static IReadOnlyList<CategoryLibrary> ParseCategories(string? configured)
    {
        var list = new List<CategoryLibrary>();
        foreach (var raw in (configured ?? string.Empty).Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            CategoryLibrary? entry;
            if (raw.Contains('|', StringComparison.Ordinal))
            {
                entry = DiscoveryBrowser.ParseRows(raw) is [var row] ? new CategoryLibrary(row.Label, row.Label, row) : null;
            }
            else
            {
                var eq = raw.IndexOf('=');
                var label = (eq >= 0 ? raw[..eq] : raw).Trim();
                var name = (eq >= 0 ? raw[(eq + 1)..] : raw).Trim();
                entry = label.Length == 0 ? null : new CategoryLibrary(label, name.Length == 0 ? label : name);
            }

            if (entry is not null && !list.Any(c => Slug(c.Name) == Slug(entry.Name)))
            {
                list.Add(entry);
            }
        }

        return list;
    }

    /// <summary>
    /// A user's library order (Jellyfin's <c>OrderedViews</c>, which also orders the home screen's "Recently added" rows)
    /// with the plugin's libraries they haven't placed yet put in: right after the closest earlier library of
    /// <paramref name="ours"/> already placed (so one turned back on returns to its spot), else before the closest later
    /// one, else last -- after the server's own libraries. <paramref name="displayed"/> is the user's libraries as Jellyfin
    /// lists them now, which already follows <paramref name="ordered"/>. A library of ours the user placed stays where it
    /// is -- except the ones in <paramref name="first"/> (a user's "Para ti"), always put at the very front. Null when
    /// nothing needs placing.
    /// </summary>
    public static Guid[]? Order(IReadOnlyList<Guid> displayed, IReadOnlyCollection<Guid> ordered, IReadOnlyList<Guid> ours, IReadOnlyCollection<Guid>? first = null)
    {
        var missing = ours.Where(id => displayed.Contains(id) && !ordered.Contains(id)).ToList();

        // A "Para ti" library leads the list -- every run, even if the user moved it (owner decision 2026-12-03).
        var lead = displayed.Where(id => first?.Contains(id) == true).ToList();
        var misplaced = lead.Count > 0 && !ordered.Take(lead.Count).SequenceEqual(lead);
        if (missing.Count == 0 && !misplaced)
        {
            return null;
        }

        if (missing.Count == 0)
        {
            return lead.Concat(displayed.Where(id => !lead.Contains(id))).Concat(ordered.Where(id => !displayed.Contains(id))).ToArray();
        }

        var result = displayed.Where(id => !missing.Contains(id)).ToList();
        foreach (var id in missing)
        {
            var index = IndexOf(ours, id);
            var before = ours.Take(index).Reverse().Select(o => result.IndexOf(o)).FirstOrDefault(p => p >= 0, -1);
            var after = ours.Skip(index + 1).Select(o => result.IndexOf(o)).FirstOrDefault(p => p >= 0, -1);
            result.Insert(before >= 0 ? before + 1 : after >= 0 ? after : result.Count, id);
        }

        // Libraries the user ordered but can't see now (hidden from their menus, or not shared with them) keep a place.
        result.AddRange(ordered.Where(id => !result.Contains(id)));
        return lead.Concat(result.Where(id => !lead.Contains(id))).ToArray();
    }

    /// <summary>
    /// A user's library order when the plugin arranges it (<c>ArrangeLibraries</c>): their "Para ti"
    /// (<paramref name="lead"/>) first, then the libraries in season (<paramref name="seasonal"/>, e.g. "Navidad" in
    /// December), then the server's own libraries as the user ordered them, then the plugin's in <paramref name="ours"/>'s
    /// order (the plan's), then the live TV ones (<paramref name="last"/>) at the end -- or, with
    /// <paramref name="liveFirst"/> (<c>LiveFirstUsers</c>), at the very front. <paramref name="displayed"/> is what the
    /// user sees now in their current order; libraries they ordered but can't see keep a place after. Null when the order
    /// is already that.
    /// </summary>
    public static Guid[]? Arrange(IReadOnlyList<Guid> displayed, IReadOnlyList<Guid> ordered, IReadOnlyList<Guid> ours, IReadOnlyCollection<Guid> lead, IReadOnlyCollection<Guid> seasonal, IReadOnlyCollection<Guid> last, IReadOnlyDictionary<Guid, double>? affinity = null, bool liveFirst = false)
    {
        var mine = Personal(ours, affinity, ordered).Where(displayed.Contains).ToList();
        var live = mine.Where(id => last.Contains(id) && !lead.Contains(id) && !seasonal.Contains(id)).ToList();
        var result = (liveFirst ? live : new List<Guid>())
            .Concat(mine.Where(lead.Contains))
            .Concat(mine.Where(id => seasonal.Contains(id) && !lead.Contains(id)))
            .Concat(displayed.Where(id => !ours.Contains(id)))
            .Concat(mine.Where(id => !lead.Contains(id) && !seasonal.Contains(id) && !last.Contains(id)))
            .Concat(liveFirst ? new List<Guid>() : live)
            .ToList();
        result.AddRange(ordered.Where(id => !result.Contains(id)));
        return result.SequenceEqual(ordered) ? null : result.ToArray();
    }

    /// <summary>
    /// <paramref name="ours"/> with the libraries <paramref name="affinity"/> scores (a person's rows below the fixed ones,
    /// <see cref="RowOrder"/>) reordered among their own places, best score first -- starting from the order they had
    /// (<paramref name="previous"/>, the person's current one; the plan's for rows not in it), and a row passing another
    /// only by a clear margin (<see cref="RowOrder.Steady"/>). Every other library keeps the plan's order.
    /// </summary>
    public static IReadOnlyList<Guid> Personal(IReadOnlyList<Guid> ours, IReadOnlyDictionary<Guid, double>? affinity, IReadOnlyList<Guid>? previous = null)
    {
        if (affinity is null || affinity.Count < 2)
        {
            return ours;
        }

        var band = ours.Where(affinity.ContainsKey).ToList();
        var start = (previous ?? Array.Empty<Guid>()).Where(band.Contains).Distinct().ToList();
        start.AddRange(band.Where(id => !start.Contains(id)));
        var sorted = RowOrder.Steady(start, affinity);
        var next = 0;
        return ours.Select(id => affinity.ContainsKey(id) ? sorted[next++] : id).ToList();
    }

    /// <summary>
    /// How much a person's taste matches a library: for each of the library's main genres (<paramref name="libraryGenres"/>),
    /// how many of the titles they watched lately carry it (<paramref name="watched"/>, genre -> titles).
    /// </summary>
    public static double Affinity(IReadOnlyCollection<string> libraryGenres, IReadOnlyDictionary<string, int> watched)
        => libraryGenres.Sum(g => watched.TryGetValue(g, out var n) ? n : 0);

    /// <summary>
    /// Parses <c>SeasonalLibraries</c>: entries separated by <c>;</c> or new lines, each a library name and the days it's
    /// in season, month-day to month-day (<c>Navidad: 12-01 - 01-06</c>; the range may cross the new year). Entries
    /// that don't read are skipped.
    /// </summary>
    public static IReadOnlyList<(string Name, int From, int To)> ParseSeasons(string? configured)
    {
        var list = new List<(string, int, int)>();
        foreach (var raw in (configured ?? string.Empty).Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = raw.LastIndexOf(':');
            var days = colon > 0 ? SeasonDays().Match(raw[(colon + 1)..]) : Match.Empty;
            if (!days.Success)
            {
                continue;
            }

            int Day(int group) => (int.Parse(days.Groups[group].Value, CultureInfo.InvariantCulture) * 100) + int.Parse(days.Groups[group + 1].Value, CultureInfo.InvariantCulture);
            var (from, to) = (Day(1), Day(3));
            if (from / 100 is >= 1 and <= 12 && to / 100 is >= 1 and <= 12 && from % 100 is >= 1 and <= 31 && to % 100 is >= 1 and <= 31 && raw[..colon].Trim() is { Length: > 0 } name)
            {
                list.Add((name, from, to));
            }
        }

        return list;
    }

    /// <summary>The names of the libraries of <c>SeasonalLibraries</c> in season on <paramref name="today"/>.</summary>
    public static IReadOnlySet<string> InSeason(string? configured, DateTime today)
    {
        var day = (today.Month * 100) + today.Day;
        return ParseSeasons(configured)
            .Where(s => s.From <= s.To ? day >= s.From && day <= s.To : day >= s.From || day <= s.To)
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^\s*(\d{1,2})-(\d{1,2})\s*-\s*(\d{1,2})-(\d{1,2})\s*$")]
    private static partial Regex SeasonDays();

    private static int IndexOf(IReadOnlyList<Guid> list, Guid id)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == id)
            {
                return i;
            }
        }

        return -1;
    }

    // ---- which libraries the settings ask for ----

    /// <summary>
    /// Every home-screen library the settings describe -- the built-in ones (<see cref="LibraryPresets.All"/>, in order),
    /// then the custom rows of <c>CategoryLibraries</c>, then the live TV folders of <c>LiveLibraryFolders</c> and the IPTV ones of <c>IptvLiveLibraryFolders</c> -- each with whether it's switched on and, when it can't be built,
    /// why. Only <see cref="PlannedLibrary.Active"/> ones are kept; a library of ours that isn't is removed
    /// (<see cref="Stale"/>). Pure: reads the settings, not the server.
    /// </summary>
    public static IReadOnlyList<PlannedLibrary> Plan(PluginConfiguration config, string dataPath, IReadOnlyList<ForYouUser>? users = null)
    {
        var on = config.LibrariesEnabled;
        var disabled = LibraryPresets.Disabled(config.DisabledLibraries);
        var hasTmdb = !string.IsNullOrWhiteSpace(config.TmdbApiKey);
        var list = new List<PlannedLibrary>();

        // "Para ti" first of all (owner decision 2026-12-03): one per user, each in its own folder, off one by one or as a group.
        foreach (var user in users ?? Array.Empty<ForYouUser>())
        {
            var spec = ForYou(user);
            var key = ForYouKey(user.Id);
            list.Add(new PlannedLibrary(
                key,
                spec.Name,
                LibraryGroup.ForYou,
                on && !disabled.Contains(ForYouGroupKey) && !disabled.Contains(key),
                hasTmdb ? null : "Needs a TMDB API key",
                spec,
                Path.Combine(ForYouRoot(config, dataPath), user.Id.ToString("N", CultureInfo.InvariantCulture)),
                false,
                null,
                null,
                spec.MarkerFile,
                ForUser: user.Id));
        }

        // "Hoy en vivo" right after "Para ti" (owner decision 2026-12-17), whenever there are live libraries at all.
        if (ParseLiveFolders(config.LiveLibraryFolders).Count > 0 || ParseIptvLiveFolders(config.IptvLiveLibraryFolders).Count > 0)
        {
            list.Add(new PlannedLibrary(
                TodayKey,
                Today.Name,
                LibraryGroup.Live,
                on && !disabled.Contains(TodayKey),
                null,
                Today,
                TodayRoot(config, dataPath),
                false,
                null,
                null,
                Today.MarkerFile,
                TodayLiveFolder));
        }

        // "Top 10 de hoy" right after (owner decision 2026-12-06).
        list.Add(new PlannedLibrary(
            TopKey,
            Top.Name,
            LibraryGroup.Top,
            on && !disabled.Contains(TopKey),
            hasTmdb ? null : "Needs a TMDB API key",
            Top,
            CategoryRoot(config, dataPath, Top.Name),
            false,
            null,
            null,
            Top.MarkerFile));

        // A person's own rows right after (owner decision 2026-12-13), only once the users are known: like "Para ti",
        // a library for a user who isn't among them is removed.
        if (users is not null)
        {
            // Jellyfin's library names are unique: one already taken -- by a built-in, a custom or "Para ti" library, or
            // another person's own one -- leaves this one out (the custom ones don't check against these).
            var taken = list.Select(l => Slug(l.Name))
                .Concat(LibraryPresets.All.Select(p => Slug(p.Name)))
                .Concat(new[] { Slug(Movies.Name), Slug(Series.Name), Slug(Anime.Name) })
                .Concat(ParseCategories(config.CategoryLibraries).Select(c => Slug(c.Name)))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var personal in ParsePersonal(config.PersonalLibraries))
            {
                if (!taken.Add(Slug(personal.Name)))
                {
                    list.Add(new PlannedLibrary("personal-" + Slug(personal.User) + "-" + Slug(personal.Name), personal.Name, LibraryGroup.Personal, on, "Same name as another library", null, null, false, null, null, null));
                    continue;
                }

                if (users.FirstOrDefault(u => string.Equals(u.Name, personal.User, StringComparison.OrdinalIgnoreCase)) is not { } owner)
                {
                    list.Add(new PlannedLibrary("personal-" + Slug(personal.User) + "-" + Slug(personal.Name), personal.Name, LibraryGroup.Personal, on, $"No user called \"{personal.User}\"", null, null, false, null, null, null));
                    continue;
                }

                var key = PersonalKey(owner.Id, personal.Name);
                var spec = Personal(owner.Id, personal.Name);
                var mixesKinds = personal.Rows.All(r => Metadata.TmdbLists.Sources.TryGetValue(r.Source, out var source) && source.IsSeries is not null);
                list.Add(new PlannedLibrary(
                    key,
                    spec.Name,
                    LibraryGroup.Personal,
                    on && !disabled.Contains(key),
                    !mixesKinds ? "A row mixes movies and series" : hasTmdb ? null : "Needs a TMDB API key",
                    spec,
                    PersonalRoot(config, dataPath, owner.Id, personal.Name),
                    false,
                    null,
                    personal.Rows[0],
                    spec.MarkerFile,
                    Owner: owner.Id,
                    Rows: personal.Rows));
            }
        }

        void AddLive()
        {
            foreach (var folder in ParseLiveFolders(config.LiveLibraryFolders))
            {
                var spec = Live(folder);
                list.Add(new PlannedLibrary("live-" + Slug(folder), spec.Name, LibraryGroup.Live, on, null, spec, Path.Combine(LiveRoot(config, dataPath), Slug(folder)), false, null, null, spec.MarkerFile, folder));
            }

            // The IPTV account's categories after the portal's, in the order chosen.
            var hasIptv = Xtream.XtreamOptions.FromConfiguration(config).IsConfigured;
            foreach (var folder in ParseIptvLiveFolders(config.IptvLiveLibraryFolders))
            {
                var spec = IptvLive(folder);
                var root = Path.Combine(LiveRoot(config, dataPath), IptvLiveFolderName(folder.Category));
                if (list.Any(l => l.Group != LibraryGroup.Personal && Slug(l.Name) == Slug(spec.Name)))
                {
                    // Not ours to keep under that name (no folder or marker): one built before the other library took
                    // the name is removed, so the name is free for it.
                    list.Add(new PlannedLibrary(IptvLiveKey(folder.Category), spec.Name, LibraryGroup.Live, on, "Same name as another library", null, null, false, null, null, null, folder.Category, Iptv: true));
                    continue;
                }

                list.Add(new PlannedLibrary(IptvLiveKey(folder.Category), spec.Name, LibraryGroup.Live, on, hasIptv ? null : "Needs the IPTV source", spec, root, false, null, null, spec.MarkerFile, folder.Category, Iptv: true));
            }

            // The event channels gathered from every category, last.
            if (ParseIptvEventChannels(config.IptvEventChannels).Count > 0)
            {
                var events = new IptvLiveFolder(IptvEventsCategory, IptvEventsName);
                var spec = IptvLive(events);
                if (list.Any(l => l.Group != LibraryGroup.Personal && Slug(l.Name) == Slug(spec.Name)))
                {
                    list.Add(new PlannedLibrary(IptvLiveKey(events.Category), spec.Name, LibraryGroup.Live, on, "Same name as another library", null, null, false, null, null, null, events.Category, Iptv: true));
                }
                else
                {
                    list.Add(new PlannedLibrary(IptvLiveKey(events.Category), spec.Name, LibraryGroup.Live, on, hasIptv ? null : "Needs the IPTV source", spec, Path.Combine(LiveRoot(config, dataPath), IptvLiveFolderName(events.Category)), false, null, null, spec.MarkerFile, events.Category, Iptv: true));
                }
            }
        }

        foreach (var preset in LibraryPresets.All)
        {
            var enabled = on && !disabled.Contains(preset.Key);
            if (preset.Group != LibraryGroup.Novedades)
            {
                var row = DiscoveryBrowser.ParseRows(preset.Row) is [var single] ? single : null;
                list.Add(RowLibrary(preset.Key, preset.Name, preset.Group, enabled, row, null, hasTmdb, config, dataPath, preset.Folder));
                continue;
            }

            var (spec, catalog, root) = preset.Key switch
            {
                LibraryPresets.NovedadesMovies => (Movies, config.RecentMoviesCatalog, MoviesRoot(config, dataPath)),
                LibraryPresets.NovedadesAnime => (Anime, config.RecentAnimeCatalog, AnimeRoot(config, dataPath)),
                _ => (Series, config.RecentSeriesCatalog, SeriesRoot(config, dataPath)),
            };
            list.Add(new PlannedLibrary(
                preset.Key,
                spec.Name,
                preset.Group,
                enabled,
                string.IsNullOrWhiteSpace(catalog) ? "Choose a catalog" : null,
                spec,
                root,
                spec.Type == MediaBrowser.Model.Entities.CollectionTypeOptions.tvshows,
                string.IsNullOrWhiteSpace(catalog) ? null : catalog.Trim(),
                null,
                spec.MarkerFile));
        }

        var featured = DiscoveryBrowser.ParseRows(config.FeaturedRows);
        foreach (var custom in ParseCategories(config.CategoryLibraries))
        {
            var key = "custom-" + Slug(custom.Name);
            if (list.Any(l => l.Group != LibraryGroup.Personal && Slug(l.Name) == Slug(custom.Name)))
            {
                list.Add(new PlannedLibrary(key, custom.Name, LibraryGroup.Custom, on, "Same name as a built-in library", null, null, false, null, null, null));
                continue;
            }

            var row = custom.Row ?? featured.FirstOrDefault(r => string.Equals(r.Label.Trim(), custom.RowLabel, StringComparison.OrdinalIgnoreCase));
            list.Add(RowLibrary(key, custom.Name, LibraryGroup.Custom, on, row, $"No Destacado row called \"{custom.RowLabel}\"", hasTmdb, config, dataPath));
        }

        // Live TV goes last, below every other library (owner decision 2026-12-02).
        AddLive();
        return list;
    }

    private static PlannedLibrary RowLibrary(string key, string name, LibraryGroup group, bool enabled, Metadata.FeaturedRow? row, string? missingRow, bool hasTmdb, PluginConfiguration config, string dataPath, string? folder = null)
    {
        // Folder and marker follow from the name alone (or the name it was first built under), so a library whose row
        // can't be read right now is still known.
        var root = CategoryRoot(config, dataPath, folder ?? name);
        var marker = CategoryMarker(folder ?? name);
        if (row is null)
        {
            return new PlannedLibrary(key, name, group, enabled, missingRow ?? "Invalid row", null, root, false, null, null, marker);
        }

        if (!Metadata.TmdbLists.Sources.TryGetValue(row.Source, out var source) || source.IsSeries is not { } series)
        {
            return new PlannedLibrary(key, name, group, enabled, "The row mixes movies and series", null, root, false, null, row, marker);
        }

        return new PlannedLibrary(key, name, group, enabled, hasTmdb ? null : "Needs a TMDB API key", Category(name, series, folder), root, series, null, row, marker);
    }

    /// <summary>Whether a file name is one of the marker files of a Novedades, live, category, "Para ti" or personal library (not Siguiendo's).</summary>
    public static bool IsMarker(string fileName)
        => (fileName.StartsWith("portalito-novedades-", StringComparison.Ordinal) || fileName.StartsWith("portalito-categoria-", StringComparison.Ordinal)
            || fileName.StartsWith("portalito-envivo-", StringComparison.Ordinal) || fileName.StartsWith("portalito-parati-", StringComparison.Ordinal)
            || fileName.StartsWith("portalito-personal-", StringComparison.Ordinal))
           && fileName.EndsWith(".txt", StringComparison.Ordinal);

    /// <summary>
    /// The store file (under <c>portalito</c> in Jellyfin's data folder) of the library with this marker:
    /// <c>portalito-categoria-netflix.txt</c> -> <c>categoria-netflix.json</c>.
    /// </summary>
    public static string StoreOf(string markerFile)
        => Path.ChangeExtension(markerFile.StartsWith("portalito-", StringComparison.Ordinal) ? markerFile["portalito-".Length..] : markerFile, ".json");

    /// <summary>
    /// The plugin's library folders on the server that nobody wants any more: switched off, removed from the custom list
    /// (or renamed), or left on a folder that moved. One that is switched on but can't be built right now -- no TMDB key
    /// for a while, a catalog cleared, a Destacado row renamed -- stays: it's only skipped by the sync, never deleted. A
    /// folder is the plugin's only by its marker file, so nobody else's is ever listed.
    /// </summary>
    public static IReadOnlyList<ExistingLibrary> Stale(IEnumerable<ExistingLibrary> existing, IEnumerable<PlannedLibrary> planned)
    {
        var wanted = planned.Where(p => p.Wanted).ToList();
        return existing
            .Where(e => !wanted.Any(p => p.Marker == e.MarkerFile && SamePath(p.Root!, e.Location)))
            .ToList();
    }

    /// <summary>Whether two paths name the same folder (full paths, trailing separators ignored).</summary>
    public static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);

    /// <summary>The catalog named by <paramref name="wanted"/> (its code or label, any case); null when none matches or it's blank.</summary>
    public static CatalogEntry? FindCatalog(IReadOnlyList<CatalogEntry> catalogs, string? wanted)
    {
        var name = wanted?.Trim();
        return string.IsNullOrEmpty(name)
            ? null
            : catalogs.FirstOrDefault(c => string.Equals(c.Code, name, StringComparison.OrdinalIgnoreCase))
              ?? catalogs.FirstOrDefault(c => string.Equals(c.Label, name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Which catalog titles a "Novedades" library holds. Pure: works on the portal's listing JSON.</summary>
public static class RecentPlanner
{
    /// <summary>How many movies "Películas nuevas" holds (besides ones people are watching).</summary>
    public const int TitlesPerLibrary = 60;

    /// <summary>The fewest titles a ranked library settles for before looking further back (<see cref="RankWindowsDays"/>).</summary>
    public const int MinFill = 15;

    /// <summary>
    /// TMDB votes a title needs to count. Movies and series rate with tens to thousands of votes; anime has fewer on TMDB,
    /// so it asks less. Below that a rating is a few people's opinion -- what let obscure titles in.
    /// </summary>
    public const int MinVotes = 25;

    /// <summary>The same for anime.</summary>
    public const int MinVotesAnime = 10;

    /// <summary>
    /// How many of the newest shows a series library holds (besides ones people are watching). Lower than for movies:
    /// each show costs a few portal calls (its seasons and every season's episodes) when it's first written and every
    /// <see cref="Following.ShowMirror.RefreshEvery"/> after.
    /// </summary>
    public const int ShowsPerLibrary = 40;

    private static readonly HashSet<string> SeriesTypes = new(StringComparer.OrdinalIgnoreCase) { "teleplay", "series", "variety" };

    /// <summary>Whether a listing entry is (a season of) a series rather than a movie.</summary>
    public static bool IsSeries(JsonObject content)
        => SeriesTypes.Contains(PortalJson.Str(content["programType"]) ?? string.Empty);

    /// <summary>An entry's release day from its <c>releaseTime</c> ("2026-11-27"); null when it has none or only a year.</summary>
    public static DateTime? Released(JsonObject content)
        => PortalJson.Str(content["releaseTime"]) is { Length: >= 10 } text
           && DateTime.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? DateTime.SpecifyKind(day, DateTimeKind.Unspecified)
            : null;

    /// <summary>
    /// The newest <paramref name="count"/> movies of a listing already released on <paramref name="today"/>: series
    /// skipped, and titles without a release day (they can't be placed) or dated later (the portal lists upcoming ones).
    /// Newest first; a title listed twice counts once. <paramref name="runtime"/> gives a known runtime by contentId.
    /// </summary>
    public static IReadOnlyList<RecentMovie> NewestMovies(IEnumerable<JsonObject> listing, DateTime today, int count, Func<string, long?>? runtime = null)
        => listing
            .Where(c => !IsSeries(c))
            .Select(c => Movie(c, runtime))
            .OfType<RecentMovie>()
            .Where(m => m.Released.Date <= today.Date)
            .DistinctBy(m => m.ContentId)
            .OrderByDescending(m => m.Released) // stable: same-day titles keep the portal's order
            .Take(count)
            .ToList();

    /// <summary>
    /// The listing's series seasons already released on <paramref name="today"/>, newest first, one per show name (the
    /// newest season of it): what a series library picks its shows from. A season names its show only through a portal
    /// call, so names collapse obvious repeats first; the caller still dedupes by show id.
    /// </summary>
    public static IReadOnlyList<SeasonCandidate> NewestSeasons(IEnumerable<JsonObject> listing, DateTime today)
        => listing
            .Where(IsSeries)
            .Select(c => (Id: PortalJson.Str(c["contentId"]), Name: SeasonGrouping.StripSeasonForDisplay(PortalJson.Str(c["name"])), Item: c, Released: Released(c)))
            .Where(s => VodItemId.IsSafePart(s.Id) && s.Released is { } day && day.Date <= today.Date)
            .OrderByDescending(s => s.Released) // stable: same-day seasons keep the portal's order
            .DistinctBy(s => s.Name.Length > 0 ? s.Name.ToLowerInvariant() : s.Id!)
            .Select(s => new SeasonCandidate(
                s.Id!,
                s.Released!.Value,
                s.Name.Length > 0 ? s.Name : s.Id!,
                PortalJson.NonBlank(s.Item["alias"]) is { } alias ? SeasonGrouping.StripSeasonForDisplay(alias) : null,
                PortalJson.ImdbId(s.Item["keyWords"])))
            .ToList();

    // ---- "del momento": the best-rated recent titles ----

    /// <summary>How far back a ranked library looks, widening while too few titles qualify (see <see cref="TopRated{T}"/>).</summary>
    public static readonly int[] RankWindowsDays = { 30, 60, 90 };

    /// <summary>
    /// The best-rated of the titles released in the last <see cref="RankWindowsDays"/> days -- the shortest window that
    /// gives at least <paramref name="minFill"/> -- among those TMDB rated with at least <paramref name="minVotes"/> votes
    /// (what keeps obscure titles out: a handful of votes says nothing), highest rating first (more votes breaking ties),
    /// at most <paramref name="cap"/>.
    /// </summary>
    public static IReadOnlyList<T> TopRated<T>(IReadOnlyList<Rated<T>> candidates, DateTime today, int minVotes, int minFill, int cap)
    {
        IReadOnlyList<T> picked = Array.Empty<T>();
        foreach (var days in RankWindowsDays)
        {
            var since = today.Date.AddDays(-days);
            picked = candidates
                .Where(c => c.Released.Date <= today.Date && c.Released.Date > since && c.Rating > 0 && c.Votes >= minVotes)
                .OrderByDescending(c => c.Rating)
                .ThenByDescending(c => c.Votes)
                .Take(cap)
                .Select(c => c.Item)
                .ToList();
            if (picked.Count >= minFill)
            {
                break;
            }
        }

        return picked;
    }

    /// <summary>
    /// The "date added" that puts a ranked title at <paramref name="rank"/> (0 = first) in Jellyfin's "Recently added"
    /// row, which orders by it: today at noon, a minute earlier per place.
    /// </summary>
    public static DateTime RankAdded(DateTime today, int rank) => today.Date.AddHours(12).AddMinutes(-rank);

    /// <summary>
    /// A show's latest release: its newest episode aired by <paramref name="today"/>. What a category library dates a
    /// show by -- the row's season is the one closest to the show's first air date (an old show's first season), not its
    /// newest. Null when no episode has an air date.
    /// </summary>
    public static DateTime? LatestAired(Following.MirrorShow show, DateTime today)
        => show.Episodes.Select(e => e.Aired).Where(a => a is { } d && d.Date <= today.Date).Max()?.Date;

    /// <summary>
    /// Whether a show belongs in "Anime nuevo" by its TMDB countries of origin: Japan among them. A show TMDB lists no
    /// country for (no match, or the lookup failed) stays: unknown isn't western.
    /// </summary>
    public static bool IsJapanese(IReadOnlyCollection<string> countries)
        => countries.Count == 0 || countries.Contains("JP", StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether TMDB's genres and countries of origin make a title Japanese animation (anime).</summary>
    public static bool IsAnime(IReadOnlyCollection<string> genres, IReadOnlyCollection<string> countries)
        => genres.Contains("Animation", StringComparer.OrdinalIgnoreCase) && countries.Contains("JP", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a fresh list of titles looks cut short next to what the library holds -- under half of it, for a library
    /// of 10 or more. The portal hiccuping mid-row leaves a partial row (a few of its searches failed); deleting
    /// everything it misses would empty the library until the next good run. Then the sync only adds and refreshes.
    /// </summary>
    public static bool LooksPartial(int fresh, int existing) => existing >= 10 && fresh * 2 < existing;

    /// <summary>A listing entry as a <see cref="RecentMovie"/>; null without a usable contentId or release day.</summary>
    public static RecentMovie? Movie(JsonObject content, Func<string, long?>? runtime = null)
    {
        var contentId = PortalJson.Str(content["contentId"]);
        if (!VodItemId.IsSafePart(contentId) || Released(content) is not { } released)
        {
            return null;
        }

        var score = PortalJson.Str(content["score"]) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? (float)v : (float?)null;
        return new RecentMovie(
            contentId!,
            PortalJson.NonBlank(content["name"]) ?? contentId!,
            released,
            Year: PortalJson.Year(content["releaseTime"]),
            OriginalTitle: PortalJson.NonBlank(content["alias"]),
            Plot: PortalJson.NonBlank(content["description"]),
            Rating: score,
            Genres: PortalJson.CommaList(content["tags"]).Select(GenreLabels.ToSpanish).ToList(),
            RunTimeTicks: runtime?.Invoke(contentId!) ?? RuntimeStore.ParseDuration(PortalJson.Str(content["duration"])),
            PosterUrl: PortalJson.PosterUrl(content),
            BackdropUrl: PortalJson.BackdropUrl(content),
            ImdbId: PortalJson.ImdbId(content["keyWords"]));
    }
}
