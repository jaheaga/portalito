using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Metadata;
using Jellyfin.Plugin.Portalito.Portal;

namespace Jellyfin.Plugin.Portalito.Catalog;

/// <summary>A row's portal title (a raw asset, the same shape as a catalog listing's), TMDB's rating of it, if any, and the TMDB entry it was matched from.</summary>
public sealed record RowTitle(JsonObject Item, double? Rating, TmdbEntry? Source = null);

/// <summary>
/// "Destacado" rows built from TMDB lists (trending, popular, discover by country/genre...) and reconciled against the
/// portal: each TMDB title is searched for in the portal and kept only if the portal really has it, so every listed
/// title plays. What's listed follows TMDB's order; what plays is always the portal's own content.
/// </summary>
public sealed class DiscoveryBrowser
{
    /// <summary>At most this many portal titles per row.</summary>
    public const int RowCap = 60;

    /// <summary>Portal searches in flight at once while reconciling a row.</summary>
    public const int SearchConcurrency = 4;

    private static readonly HashSet<string> SeriesTypes = new(StringComparer.OrdinalIgnoreCase) { "teleplay", "series", "variety" };

    /// <summary>How many years a movie's portal date may be from TMDB's: the portal often dates a film by its Latin American release, two or three years after the original.</summary>
    public const int MovieYearTolerance = 3;

    // A version label the portal appends to a name ("Attack on Titan - Español Latino", "…-Spanish audio", "(Castellano)"):
    // only after a separator or in brackets, so a title that merely ends in such a word keeps it.
    private static readonly Regex VersionLabel = new(
        @"\s*(?:[-\u2013]|[(\[])\s*(?:español\s+latino|spanish\s+audio|audio\s+latino|doblaje\s+latino|dual\s+audio|latino|castellano|subtitulad[oa]|sub\s+español)\s*[)\]]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A year in brackets anywhere in a name.
    private static readonly Regex BracketedYear = new(@"[(\[]\s*((?:19|20)\d{2})\s*[)\]]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A year in brackets at the end of a name ("Solo Leveling (2024)").
    private static readonly Regex TrailingYear = new(@"\s*[(\[]\s*(?:19|20)\d{2}\s*[)\]]\s*$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A title the portal doesn't have is remembered too, so it isn't searched again on every opening.
    private static readonly JsonObject NoMatch = new();

    private readonly TmdbClient _tmdb;
    private readonly TtlCache<IReadOnlyList<RowTitle>> _rows;

    // A TMDB title's portal match hardly ever changes, so it's kept a week; a miss only a day (the portal may add it).
    private readonly TtlCache<JsonObject> _titles;
    private readonly TtlCache<JsonObject> _misses;

    public DiscoveryBrowser(TmdbClient tmdb, TimeProvider clock, IReadOnlyList<FeaturedRow> rows)
    {
        _tmdb = tmdb;
        Rows = rows;
        _rows = new TtlCache<IReadOnlyList<RowTitle>>(clock, TimeSpan.FromHours(6), capacity: Math.Max(rows.Count, 1) + 64);
        _titles = new TtlCache<JsonObject>(clock, TimeSpan.FromDays(7), capacity: 20_000);
        _misses = new TtlCache<JsonObject>(clock, TimeSpan.FromDays(1), capacity: 20_000);
    }

    public IReadOnlyList<FeaturedRow> Rows { get; }

    /// <summary>
    /// A row's folder number, from its label: the same row keeps its id (and the image Jellyfin stored for it) wherever it
    /// sits in the list. Ids were the row's position until 0.1.1.3: inserting rows gave the rows after them the positions,
    /// and so the stored collages, of other rows (measured 2026-10-01: Disney+ showing "Películas de anime"). Always
    /// 100000000 or more, so it never equals an old position id.
    /// </summary>
    public static int RowKey(string label)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(label.Trim()));
        return 100_000_000 + (int)(BitConverter.ToUInt32(hash, 0) % 900_000_000);
    }

    /// <summary>The index of the row whose <see cref="RowKey"/> is <paramref name="key"/>; -1 if no row has it (any more).</summary>
    public int IndexOfRow(int key)
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            if (RowKey(Rows[i].Label) == key)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Parses the configured rows: one per line or separated by <c>;</c>, each <c>Label | source | key=value ...</c>
    /// (the parameters are space-separated; list alternatives with commas, e.g. <c>country=JP,KR</c>). Rows with no
    /// label or an unknown source are skipped.
    /// </summary>
    public static IReadOnlyList<FeaturedRow> ParseRows(string? configured)
    {
        var rows = new List<FeaturedRow>();
        foreach (var raw in (configured ?? string.Empty).Split(new[] { ';', '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = raw.Split('|', 3, StringSplitOptions.TrimEntries);
            if (fields.Length < 2 || fields[0].Length == 0 || !TmdbLists.IsKnownSource(fields[1]))
            {
                continue;
            }

            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (fields.Length == 3)
            {
                foreach (var pair in fields[2].Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0)
                    {
                        parameters[pair[..eq]] = pair[(eq + 1)..];
                    }
                }
            }

            // A row is identified by its label (RowKey): a repeated label gets a number, or the second row could never be opened.
            var label = fields[0];
            for (var n = 2; rows.Any(r => string.Equals(r.Label.Trim(), label.Trim(), StringComparison.Ordinal)); n++)
            {
                label = $"{fields[0]} ({n})";
            }

            rows.Add(new FeaturedRow(label, fields[1].ToLowerInvariant(), parameters));
        }

        return rows;
    }

    /// <summary>The row's TMDB titles (for its collage thumbnail; not yet reconciled with the portal).</summary>
    public Task<IReadOnlyList<TmdbEntry>> EntriesAsync(int rowIndex, CancellationToken cancellationToken)
        => _tmdb.ListAsync(Rows[rowIndex], cancellationToken);

    /// <summary>
    /// The row's portal titles: its TMDB list, each title searched in the portal and matched, unmatched ones dropped,
    /// TMDB's order kept, one entry per show, capped at <see cref="RowCap"/>. Each title carries TMDB's rating from the
    /// list itself (no extra calls): the portal often sends no score, and the row is ordered by rating.
    /// </summary>
    public Task<IReadOnlyList<RowTitle>> RowAsync(PortalClient portal, int rowIndex, CancellationToken cancellationToken)
        => RowAsync(portal, Rows[rowIndex], RowCap, TmdbLists.MaxPages, cancellationToken);

    /// <summary>
    /// The same for any row (a configured one, or one a library defines itself), up to <paramref name="cap"/> titles from at
    /// most <paramref name="maxPages"/> TMDB pages -- a library holds more titles than a browsing row.
    /// </summary>
    public async Task<IReadOnlyList<RowTitle>> RowAsync(PortalClient portal, FeaturedRow definition, int cap, int maxPages, CancellationToken cancellationToken)
    {
        var key = string.Join('|', definition.Label, definition.Source, string.Join(' ', definition.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)), cap, maxPages);
        if (_rows.TryGet(key, out var cached))
        {
            return cached;
        }

        var entries = await _tmdb.ListAsync(definition, maxPages, cancellationToken).ConfigureAwait(false);
        var (row, failed) = await ResolveAllAsync(portal, entries, cap, cancellationToken).ConfigureAwait(false);

        // Not while some searches failed (the portal hiccuped, or its session is down): the row would stay partial, or
        // empty, for the whole cache period after the portal recovered.
        if (entries.Count > 0 && failed == 0)
        {
            _rows.Set(key, row);
        }

        return row;
    }

    /// <summary>
    /// The portal titles of any TMDB entries (a "Para ti" library's recommendations): each searched and matched, unmatched
    /// ones dropped, the entries' order kept, one per show, at most <paramref name="cap"/>. Not cached as a whole (each
    /// title's match is). <c>Failed</c> counts searches the portal didn't answer.
    /// </summary>
    public async Task<(IReadOnlyList<RowTitle> Titles, int Failed)> ResolveAllAsync(PortalClient portal, IReadOnlyList<TmdbEntry> entries, int cap, CancellationToken cancellationToken)
    {
        // In batches, stopping once the row is full: a long candidate list (recommendations) costs only the searches it needs.
        var row = new List<RowTitle>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failed = 0;
        using var gate = new SemaphoreSlim(SearchConcurrency);
        for (var start = 0; start < entries.Count && row.Count < cap; start += ResolveBatch)
        {
            var batch = entries.Skip(start).Take(ResolveBatch).ToList();
            var matches = new JsonObject?[batch.Count];
            await Task.WhenAll(batch.Select(async (entry, i) =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var (match, searchFailed) = await ResolveAsync(portal, entry, cancellationToken).ConfigureAwait(false);
                    matches[i] = match;
                    if (searchFailed)
                    {
                        Interlocked.Increment(ref failed);
                    }
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);

            for (var i = 0; i < matches.Length && row.Count < cap; i++)
            {
                if (matches[i] is { } match && seen.Add(ShowKey(match)))
                {
                    row.Add(new RowTitle(match, batch[i].Rating, batch[i]));
                }
            }
        }

        return (row, failed);
    }

    /// <summary>How many titles <see cref="ResolveAllAsync"/> searches before checking whether the row is full.</summary>
    private const int ResolveBatch = 40;

    /// <summary>
    /// The portal asset that is the same title as <paramref name="entry"/>, or null. A candidate matches when it is the
    /// same kind (movie/series) and its name or alias -- compared by <see cref="MatchKey"/> -- equals the entry's
    /// localized, English or original title. Movies must also be within <see cref="MovieYearTolerance"/> years, the
    /// closest winning; for a series the season closest to the show's first air date wins (a season's releaseTime is
    /// its own).
    /// </summary>
    public static JsonObject? PickMatch(IEnumerable<JsonObject> candidates, TmdbEntry entry)
    {
        var wanted = new[] { entry.Title, entry.EnglishTitle, entry.OriginalTitle }
            .Select(MatchKey).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return null;
        }

        // The portal can hold one title twice, filed under another language's name with the English one as its alias
        // ("Vingadores: Ultimato", alias "Avengers: Endgame", next to "Avengers: Endgame"): the one whose own name is the
        // Latin American title comes first, then one named by another of the titles, then one matched by its alias only.
        var spanish = MatchKey(entry.Title);
        int Preference(JsonObject c)
        {
            var name = MatchKey(PortalJson.Str(c["name"]));
            return name.Length > 0 && name == spanish ? 0 : wanted.Contains(name) ? 1 : 2;
        }

        // A year the portal put in the name ("One Piece (2023)") tells a remake or live-action version from the original:
        // it is stripped for comparing names, so it must agree with TMDB's year instead.
        var namedYearTolerance = entry.IsSeries ? 1 : MovieYearTolerance;
        bool NamedYearAgrees(JsonObject c)
            => entry.Year is not { } year
               || new[] { PortalJson.Str(c["name"]), PortalJson.Str(c["alias"]) }.All(t => NamedYear(t) is not { } named || Math.Abs(named - year) <= namedYearTolerance);

        var matching = candidates
            .Where(c => SeriesTypes.Contains(PortalJson.Str(c["programType"]) ?? string.Empty) == entry.IsSeries)
            .Where(c => new[] { PortalJson.Str(c["name"]), PortalJson.Str(c["alias"]) }
                .Any(t => wanted.Contains(MatchKey(t))))
            .Where(NamedYearAgrees)
            .Select(c => (Item: c, Year: PortalJson.Year(c["releaseTime"]), Preference: Preference(c)))
            .OrderBy(m => m.Preference)
            .ToList();

        if (!entry.IsSeries)
        {
            // Without a TMDB year (an upcoming film, say) only an unambiguous title counts: the first of several
            // same-named films of any year was often an older one (as TmdbMatching.Pick refuses too).
            // The preference above decides first (the Latin American copy over one filed under another language's name);
            // among equally preferred copies the closest year wins (a same-named remake is further off).
            return entry.Year is { } year
                ? matching.Where(m => m.Year is { } y && Math.Abs(y - year) <= MovieYearTolerance)
                    .OrderBy(m => m.Preference)
                    .ThenBy(m => Math.Abs(m.Year!.Value - year))
                    .FirstOrDefault().Item
                : matching.DistinctBy(m => PortalJson.Str(m.Item["contentId"])).Count() == 1 ? matching[0].Item : null;
        }

        return entry.Year is { } showYear
            ? matching.OrderBy(m => m.Year is { } y ? Math.Abs(y - showYear) : int.MaxValue).FirstOrDefault().Item
            : matching.FirstOrDefault().Item;
    }

    /// <summary>
    /// The key a title is compared by: its season marker and any trailing version label or bracketed year removed
    /// (<see cref="WithoutVersionLabels"/>), then normalized.
    /// </summary>
    public static string MatchKey(string? name) => TmdbMatching.Normalize(WithoutVersionLabels(SeasonGrouping.WithoutSeason(name)));

    /// <summary>The bracketed year in a name ("One Piece (2023)" -> 2023), the last one if several; null without one.</summary>
    public static int? NamedYear(string? name)
        => BracketedYear.Matches(name ?? string.Empty) is { Count: > 0 } found
           && int.TryParse(found[^1].Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year)
            ? year
            : null;

    /// <summary>A name without the version labels and bracketed year the portal appends ("Attack on Titan - Español Latino (2013)" -> "Attack on Titan").</summary>
    public static string WithoutVersionLabels(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        for (var i = 0; i < 3; i++)
        {
            var stripped = TrailingYear.Replace(VersionLabel.Replace(text, string.Empty), string.Empty).Trim();
            if (stripped == text)
            {
                break;
            }

            text = stripped;
        }

        return text;
    }

    /// <summary>The flattened items of a <c>v3/searchByName</c> answer (<c>searchItemList[].itemList[]</c>).</summary>
    public static IEnumerable<JsonObject> SearchItems(JsonObject payload)
        => PortalJson.Objects(payload["searchItemList"]).SelectMany(group => PortalJson.Objects(group["itemList"]));

    /// <summary>The portal title for <paramref name="entry"/> (null when there's none), and whether a search failed.</summary>
    private async Task<(JsonObject? Match, bool Failed)> ResolveAsync(PortalClient portal, TmdbEntry entry, CancellationToken cancellationToken)
    {
        var key = (entry.IsSeries ? "tv:" : "movie:") + entry.Id;
        if (_titles.TryGet(key, out var cached))
        {
            return (cached, false);
        }

        if (_misses.TryGet(key, out _))
        {
            return (null, false);
        }

        // Search by the Spanish title first, then the English and original ones -- whichever the portal filed it under.
        var searched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in new[] { entry.Title, entry.EnglishTitle, entry.OriginalTitle })
        {
            if (string.IsNullOrWhiteSpace(text) || !searched.Add(TmdbMatching.Normalize(text)))
            {
                continue;
            }

            PortalResponse response;
            try
            {
                response = await portal.SearchAsync(text, size: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (PortalException)
            {
                return (null, true); // transient: not remembered as a miss
            }

            if (!response.IsSuccess)
            {
                return (null, true);
            }

            if (PickMatch(SearchItems(response.Data!), entry) is { } match)
            {
                _titles.Set(key, match);
                return (match, false);
            }
        }

        _misses.Set(key, NoMatch);
        return (null, false);
    }

    private static string ShowKey(JsonObject item)
        => PortalJson.Str(item["programType"]) is { } type && SeriesTypes.Contains(type)
            ? "show:" + SeasonGrouping.WithoutSeason(PortalJson.Str(item["name"]))
            : "movie:" + PortalJson.Str(item["contentId"]);
}
