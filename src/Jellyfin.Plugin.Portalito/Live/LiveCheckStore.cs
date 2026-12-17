using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>What is known about one live channel from its checks.</summary>
public sealed record LiveCheckEntry
{
    /// <summary>Gets the channel's name, as its "En vivo" file says.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the "En vivo" folder its file is in (the first one, when it's in several).</summary>
    public string Folder { get; init; } = string.Empty;

    /// <summary>Gets the playlist address its file holds: a hidden channel's file is gone, and it's still checked.</summary>
    public string? Url { get; init; }

    /// <summary>Gets how many checks in a row failed.</summary>
    public int Failures { get; init; }

    /// <summary>Gets a value indicating whether the channel is left out of the "En vivo" libraries.</summary>
    public bool Hidden { get; init; }

    /// <summary>Gets when it was last checked (an unknown outcome included).</summary>
    public DateTimeOffset? Checked { get; init; }

    /// <summary>Gets when it last worked.</summary>
    public DateTimeOffset? Worked { get; init; }

    /// <summary>Gets the last check's outcome.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LiveCheckOutcome? Last { get; init; }

    /// <summary>Gets why the last check didn't find it working.</summary>
    public string? Problem { get; init; }

    /// <summary>Gets the audio-video skew the last working check measured, in seconds.</summary>
    public double? Skew { get; init; }
}

/// <summary>
/// The live channels' check results (<c>portalito/live-checks.json</c> under Jellyfin's data folder), by channel code.
/// The rules, from the Pluto TV plugin: a channel is hidden after <see cref="FailuresToHide"/> failed checks in a row, or
/// at once when it's <see cref="LiveCheckOutcome.Gone"/>; a check that works brings it back; an unknown outcome changes
/// nothing. Written whole, through a temporary file.
/// </summary>
public sealed class LiveCheckStore
{
    /// <summary>Failed checks in a row that hide a channel.</summary>
    public const int FailuresToHide = 2;

    /// <summary>The file's name under <c>portalito</c> in Jellyfin's data folder.</summary>
    public const string FileName = "live-checks.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, LiveCheckEntry>? _entries;

    public LiveCheckStore(string dataPath) => _path = PathIn(dataPath);

    /// <summary>The store's file for Jellyfin's data folder <paramref name="dataPath"/>.</summary>
    public static string PathIn(string dataPath) => System.IO.Path.Combine(dataPath, "portalito", FileName);

    /// <summary>Gets or sets when the portal's channels were last all checked (they're checked less often than the IPTV ones).</summary>
    public DateTimeOffset? PortalRound { get; set; }

    /// <summary>Every channel's entry, by code.</summary>
    public IReadOnlyDictionary<string, LiveCheckEntry> All
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, LiveCheckEntry>(Load(), StringComparer.Ordinal);
            }
        }
    }

    /// <summary>The codes of the hidden channels, read from the file in <paramref name="dataPath"/> (empty when there's none or it doesn't read).</summary>
    public static IReadOnlySet<string> HiddenIn(string dataPath)
        => Read(PathIn(dataPath)).Channels.Where(p => p.Value.Hidden).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The entry after a check of <paramref name="before"/> (null: never checked) came out as <paramref name="result"/> at
    /// <paramref name="now"/>. Pure.
    /// </summary>
    public static LiveCheckEntry After(LiveCheckEntry? before, string name, string folder, LiveCheckResult result, DateTimeOffset now, string? url = null)
    {
        var entry = (before ?? new LiveCheckEntry()) with { Name = name, Folder = folder, Checked = now, Last = result.Outcome, Url = url ?? before?.Url };
        return result.Outcome switch
        {
            LiveCheckOutcome.Works => entry with { Failures = 0, Hidden = false, Worked = now, Problem = null, Skew = result.Skew },
            LiveCheckOutcome.Gone => entry with { Failures = entry.Failures + 1, Hidden = true, Problem = result.Problem },
            LiveCheckOutcome.Fails => entry with { Failures = entry.Failures + 1, Hidden = entry.Hidden || entry.Failures + 1 >= FailuresToHide, Problem = result.Problem },
            _ => entry with { Problem = result.Problem ?? entry.Problem },
        };
    }

    /// <summary>Applies one round's results and saves.</summary>
    public void Apply(IEnumerable<(LiveChannelFile Channel, LiveCheckResult Result)> results, DateTimeOffset now)
    {
        lock (_gate)
        {
            var entries = Load();
            foreach (var (channel, result) in results)
            {
                entries[channel.Code] = After(entries.GetValueOrDefault(channel.Code), channel.Name, channel.Folder, result, now, channel.Url);
            }

            Save(entries);
        }
    }

    /// <summary>Forgets the channels no "En vivo" library holds any more.</summary>
    public void Keep(IReadOnlySet<string> codes)
    {
        lock (_gate)
        {
            var entries = Load();
            var gone = entries.Keys.Where(c => !codes.Contains(c)).ToList();
            if (gone.Count == 0)
            {
                return;
            }

            foreach (var code in gone)
            {
                entries.Remove(code);
            }

            Save(entries);
        }
    }

    /// <summary>Saves <see cref="PortalRound"/> with the entries.</summary>
    public void SavePortalRound(DateTimeOffset at)
    {
        lock (_gate)
        {
            PortalRound = at;
            Save(Load());
        }
    }

    private Dictionary<string, LiveCheckEntry> Load()
    {
        if (_entries is null)
        {
            var file = Read(_path);
            _entries = file.Channels;
            PortalRound ??= file.PortalRound;
        }

        return _entries;
    }

    private void Save(Dictionary<string, LiveCheckEntry> entries)
    {
        _entries = entries;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new StoreFile { PortalRound = PortalRound, Channels = entries }, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private static StoreFile Read(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path), Json) is { } file)
            {
                file.Channels = new Dictionary<string, LiveCheckEntry>(file.Channels ?? new(), StringComparer.Ordinal);
                return file;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A file that doesn't read hides nothing.
        }

        return new StoreFile();
    }

    private sealed class StoreFile
    {
        public DateTimeOffset? PortalRound { get; set; }

        public Dictionary<string, LiveCheckEntry> Channels { get; set; } = new(StringComparer.Ordinal);
    }
}
