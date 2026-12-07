using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Portalito.Metadata;

namespace Jellyfin.Plugin.Portalito.Catalog;

/// <summary>
/// The Latin American names of the channel's titles the portal files under a Portuguese name (owner decision
/// 2026-12-06: no Portuguese names). A title whose name looks Portuguese (<see cref="MaybePortuguese"/>) is looked up on
/// TMDB once (<see cref="TmdbClient.LatinTitle"/>) and the answer kept for good -- the name to show, or "keep" when the
/// portal's own name stays -- so listings only pay for it the first time. Saved as JSON next to the plugin's other data,
/// writes batched, like <see cref="ChannelLogoStore"/>.
/// </summary>
public sealed partial class LatinNames
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(5);

    private readonly string? _path;
    private readonly ConcurrentDictionary<string, string> _names;
    private readonly object _saveGate = new();
    private int _savePending;
    private int _renamedCount;

    /// <summary>What's kept for a title whose portal name stays.</summary>
    private const string Kept = "=";
    private readonly ConcurrentDictionary<string, Lazy<Task>> _pending = new(StringComparer.Ordinal);

    /// <summary>How many TMDB lookups run at once, across all listings.</summary>
    private static readonly SemaphoreSlim Slots = new(6);

    /// <param name="path">The JSON file to load and save; null keeps the map in memory only (tests).</param>
    public LatinNames(string? path)
    {
        _path = path;
        _names = new ConcurrentDictionary<string, string>(Load(path), StringComparer.Ordinal);
        _renamedCount = _names.Values.Count(v => v.Length > 0 && v != Kept);
    }

    /// <summary>
    /// Whether a name may be Portuguese and is worth a TMDB check: letters and words Spanish doesn't use ("ção", "ã",
    /// "Homem", "você", "uma", "do", "da"...). Cheap, and loose on purpose -- TMDB has the last word.
    /// </summary>
    public static bool MaybePortuguese(string? name) => name is not null && Portuguese().IsMatch(name);

    /// <summary>
    /// The <c>TitleNames</c> setting: <c>Portal name = Name to show</c> entries separated by <c>;</c> or new lines,
    /// keyed by the normalized portal name (a series' season marker or year aside, as titles are matched).
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseOverrides(string? text)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in (text ?? string.Empty).Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = entry.IndexOf('=', StringComparison.Ordinal);
            if (at > 0 && entry[..at].Trim() is { Length: > 0 } portal && entry[(at + 1)..].Trim() is { Length: > 0 } shown)
            {
                names[OverrideKey(portal)] = shown;
            }
        }

        return names;
    }

    /// <summary>The name <c>TitleNames</c> gives a portal name, if any.</summary>
    public static string? Override(IReadOnlyDictionary<string, string> overrides, string name)
        => overrides.Count > 0 && overrides.TryGetValue(OverrideKey(name), out var shown) ? shown : null;

    /// <summary>The configured <c>TitleNames</c>, parsed once per change.</summary>
    public static IReadOnlyDictionary<string, string> CurrentOverrides()
    {
        var text = Plugin.Instance?.Configuration.TitleNames ?? string.Empty;
        var cached = Volatile.Read(ref _overrides);
        if (!ReferenceEquals(cached.Text, text) && cached.Text != text)
        {
            cached = new ParsedOverrides(text, ParseOverrides(text));
            Volatile.Write(ref _overrides, cached);
        }

        return cached.Names;
    }

    // A class, so a reader never sees one setting's text with another's names (a tuple field can be read torn).
    private sealed record ParsedOverrides(string Text, IReadOnlyDictionary<string, string> Names);

    private static ParsedOverrides _overrides = new(string.Empty, new Dictionary<string, string>());

    private static string OverrideKey(string name)
        => TmdbMatching.Normalize(Regex.Replace(name, @"\s*\(\d{4}\)\s*$", string.Empty));

    /// <summary>The key a title is kept under: its kind, portal name and year.</summary>
    public static string KeyFor(bool isSeries, string name, int? year)
        => (isSeries ? "s|" : "m|") + TmdbMatching.Normalize(name) + "|" + year?.ToString(CultureInfo.InvariantCulture);

    /// <summary>What's known for a title: true with the name to show (null when the portal's name stays).</summary>
    public bool TryGet(string key, out string? shown)
    {
        // "" is how 1.2.2.0's first lookups (without the Portuguese search) kept a name: looked up again once.
        if (_names.TryGetValue(key, out var known) && known.Length > 0)
        {
            shown = known == Kept ? null : known;
            return true;
        }

        shown = null;
        return false;
    }

    /// <summary>Records a looked-up title: the name to show, or null to keep the portal's.</summary>
    public void Record(string key, string? shown)
    {
        var value = shown ?? Kept;
        if (_names.TryGetValue(key, out var known) && known == value)
        {
            return;
        }

        if (value != Kept && (known is null || known.Length == 0 || known == Kept))
        {
            Interlocked.Increment(ref _renamedCount);
        }

        _names[key] = value;
        ScheduleSave();
    }

    /// <summary>
    /// Changes with every 50 titles renamed: part of the channel's data version, so Jellyfin lists its folders again
    /// (it keeps listings 3 hours) once enough new names were learned, and they reach the titles already saved. Worked
    /// out from the kept names, so a restart doesn't change it.
    /// </summary>
    public int Generation => Volatile.Read(ref _renamedCount) / 50;

    /// <summary>
    /// Looks the titles up (<paramref name="lookUp"/>: the name to show, or null to keep the portal's), a few at a time,
    /// each once even when several listings ask, and keeps the answers. A failed lookup is tried again next time.
    /// </summary>
    public Task LookUpAsync(IEnumerable<Metadata.TitleQuery> titles, Func<Metadata.TitleQuery, Task<string?>> lookUp)
        => Task.WhenAll(titles.Select(query =>
        {
            var key = KeyFor(query.IsSeries, query.Title, query.Year);
            var lazy = _pending.GetOrAdd(key, _ => new Lazy<Task>(() => Task.Run(async () =>
            {
                await Slots.WaitAsync().ConfigureAwait(false);
                try
                {
                    Record(key, await lookUp(query).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
                {
                    // TMDB unreachable or slow: the portal's name for now.
                }
                finally
                {
                    Slots.Release();
                }
            })));
            var task = lazy.Value;

            // Dropped once done -- only after it was added (a lookup finishing first would otherwise leave its task
            // behind for good, and a failed one would never be tried again) and only this entry, not a newer one.
            _ = task.ContinueWith(_ => _pending.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, lazy)), TaskScheduler.Default);
            return task;
        }));

    /// <summary>Writes pending changes now (tests, and a last chance before shutdown).</summary>
    public void Flush()
    {
        Interlocked.Exchange(ref _savePending, 0);
        Save();
    }

    [GeneratedRegex(@"ç|ã|õ|ê|\b(homem|mulher|vingadores|você|não|uma|um|do|da|dos|das|em|pelo|pela|seu|sua|meu|minha|nossa|nosso|e|o|os|ao|aos|à|às)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Portuguese();

    private void ScheduleSave()
    {
        if (_path is null || Interlocked.Exchange(ref _savePending, 1) == 1)
        {
            return;
        }

        // On a fire-and-forget task: swallow anything Save() doesn't (a serialization fault) so it can't go unobserved.
        _ = Task.Delay(SaveDelay).ContinueWith(
            _ =>
            {
                try
                {
                    Flush();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            },
            TaskScheduler.Default);
    }

    private static Dictionary<string, string> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new Dictionary<string, string>();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Started over: names are looked up again as titles are listed.
        }

        return new Dictionary<string, string>();
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        lock (_saveGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_names));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not fatal: kept in memory and saved on the next change.
            }
        }
    }
}
