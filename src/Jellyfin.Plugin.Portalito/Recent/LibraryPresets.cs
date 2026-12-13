namespace Jellyfin.Plugin.Portalito.Recent;

/// <summary>The groups the config page shows the home-screen libraries in, in home-screen order.</summary>
public enum LibraryGroup
{
    /// <summary>"Para ti": one library per user, recommended from what they watched, first of all (key <c>for-you-&lt;user id&gt;</c>).</summary>
    ForYou,

    /// <summary>"Top 10 de hoy": today's most popular movies and series the portal has, ranked, right after "Para ti" (key <c>top-10</c>).</summary>
    Top,

    /// <summary>
    /// Rows made for one person (<c>PersonalLibraries</c>), right after "Top 10" in their home and seen by no one else
    /// (key <c>personal-&lt;user id&gt;-&lt;name&gt;</c>).
    /// </summary>
    Personal,

    /// <summary>The three ranked "Novedades" libraries, each fed by a portal catalog.</summary>
    Novedades,

    /// <summary>Streaming platforms' originals.</summary>
    Platforms,

    /// <summary>Movie genres (TMDB discover rows).</summary>
    Genres,

    /// <summary>Series categories (popular, best rated, Korean, airing today).</summary>
    Series,

    /// <summary>Rows the user added themselves (<c>CategoryLibraries</c>).</summary>
    Custom,

    /// <summary>Live TV: one library per chosen "TV en vivo" folder of the channel (<c>LiveLibraryFolders</c>), last of all.</summary>
    Live,
}

/// <summary>
/// A built-in home-screen library: a stable <see cref="Key"/> (what <c>DisabledLibraries</c> lists), its library name,
/// its group, and -- except for the Novedades ones, which read a catalog -- the TMDB row that fills it, in Destacado's
/// syntax. Each carries its own row, so it doesn't depend on what is left in <c>FeaturedRows</c>. <see cref="Folder"/>
/// keeps the folder and marker of a library renamed since it was first built ("En familia" was "Familiares"), so a
/// rename only renames it on the server instead of building it again.
/// </summary>
public sealed record LibraryPreset(string Key, string Name, LibraryGroup Group, string? Row = null, string? Folder = null);

/// <summary>
/// The built-in libraries, in the order they take in a user's library list and home screen after the server's own ones:
/// Novedades Series, Películas, Anime; then platforms, which people recognize first; then movie genres; then series
/// (owner decision 2026-12-06; then the custom libraries, and the live TV ones last of all). All
/// are on unless listed in <c>DisabledLibraries</c>, so one added in a later version arrives switched on. The rows are
/// generic public TMDB lists.
/// </summary>
public static class LibraryPresets
{
    public const string NovedadesSeries = "novedades-series";
    public const string NovedadesMovies = "novedades-movies";
    public const string NovedadesAnime = "novedades-anime";

    // Shows that aren't series people binge: kids, news, reality and talk shows.
    private const string NotSeries = "nogenre=10762,10763,10764,10767";

    // Western animation only: Japanese anime has its own rows, and Korean and Chinese animation belongs in neither.
    private const string NotAnime = "nolang=ja,ko,zh";

    public static readonly IReadOnlyList<LibraryPreset> All = new LibraryPreset[]
    {
        new(NovedadesSeries, "Series nuevas", LibraryGroup.Novedades),
        new(NovedadesMovies, "Películas nuevas", LibraryGroup.Novedades),
        new(NovedadesAnime, "Anime nuevo", LibraryGroup.Novedades),

        new("platform-netflix", "Netflix", LibraryGroup.Platforms, "Originales Netflix | discover-tv | network=netflix " + NotSeries + " minvotes=100"),
        new("platform-apple", "Apple TV", LibraryGroup.Platforms, "Apple TV+ | discover-tv | network=apple " + NotSeries + " minvotes=100"),
        new("platform-disney", "Disney+", LibraryGroup.Platforms, "Disney+ | discover-tv | network=disney " + NotSeries + " minvotes=100"),
        new("platform-prime", "Prime Video", LibraryGroup.Platforms, "Prime Video | discover-tv | network=prime " + NotSeries + " minvotes=100"),
        new("platform-hbo", "HBO Max", LibraryGroup.Platforms, "HBO | discover-tv | network=hbo " + NotSeries + " minvotes=100"),
        new("platform-paramount", "Paramount+", LibraryGroup.Platforms, "Paramount+ | discover-tv | network=paramount " + NotSeries + " minvotes=100"),

        new("genre-action", "Acción", LibraryGroup.Genres, "Acción | discover-movies | genre=28 minvotes=100"),
        // No horror comedies (they read as horror) and no animation (it has its own row and filled this one with
        // children's films) -- owner, 2026-12-12.
        new("genre-comedy", "Comedia", LibraryGroup.Genres, "Comedia | discover-movies | genre=35 nogenre=27,16 minvotes=100"),
        new("genre-horror", "Terror", LibraryGroup.Genres, "Terror | discover-movies | genre=27 minvotes=100"),
        new("genre-scifi", "Ciencia ficción", LibraryGroup.Genres, "Ciencia ficción | discover-movies | genre=878 minvotes=100"),
        new("genre-romance", "Romance", LibraryGroup.Genres, "Romance | discover-movies | genre=10749 minvotes=100"),
        new("genre-animation", "Animación", LibraryGroup.Genres, "Animación | discover-movies | genre=16 " + NotAnime + " minvotes=100"),
        new("genre-anime-movies", "Películas de anime", LibraryGroup.Genres, "Películas de anime | discover-movies | genre=16 lang=ja minvotes=100"),
        new("genre-documentary", "Documentales", LibraryGroup.Genres, "Documentales | discover-movies | genre=99 minvotes=50"),
        new("genre-family", "En familia", LibraryGroup.Genres, "En familia | discover-movies | genre=10751 minvotes=100", Folder: "Familiares"),

        new("series-popular", "Series populares", LibraryGroup.Series, "Series populares | popular-tv"),
        new("series-top", "Series mejor valoradas", LibraryGroup.Series, "Series mejor valoradas | top-tv"),
        new("series-korean", "Series coreanas", LibraryGroup.Series, "Series coreanas | discover-tv | country=KR nogenre=16,10764,10767 minvotes=20"),
        new("series-airing", "En emisión hoy", LibraryGroup.Series, "En emisión hoy | airing-today"),
        new("series-anime", "Anime", LibraryGroup.Series, "Anime | discover-tv | genre=16 lang=ja minvotes=50"),
        // Children's shows (10762) deliberately allowed: much of western animation is for kids.
        new("series-animated", "Series animadas", LibraryGroup.Series, "Series animadas | discover-tv | genre=16 " + NotAnime + " nogenre=10763,10764,10767 minvotes=50"),
    };

    /// <summary>The keys listed in <c>DisabledLibraries</c> (comma, semicolon or whitespace separated; any case).</summary>
    public static HashSet<string> Disabled(string? configured)
        => (configured ?? string.Empty)
            .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
