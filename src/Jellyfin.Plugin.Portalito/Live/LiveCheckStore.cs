using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>What is known about one live channel from its checks.</summary>
public sealed record LiveCheckEntry
{
    /// <summary>Gets the channel's name, as its "En vivo" file says.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the "En vivo" folder its file is in (the first one A-Z when it's in several, "En vivo · Eventos" only when it's in no other).</summary>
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

    /// <summary>Gets when an "En vivo" library last listed the channel (a hidden one is forgotten some days after).</summary>
    public DateTimeOffset? Listed { get; init; }
}

/// <summary>
/// The live channels' check results (<c>portalito/live-checks.json</c> under Jellyfin's data folder), by channel code.
/// The rules, from the Pluto TV plugin: a channel is hidden after <see cref="FailuresToHide"/> failed checks in a row,
/// whatever the failure (a missing playlist too: the proxy answers 404 for a CDN's bad moment); a check that works brings it back; an unknown outcome changes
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

    /// <summary>How long a hidden channel no library lists any more is kept (still checked) before it's forgotten.</summary>
    public static readonly TimeSpan ForgetUnlisted = TimeSpan.FromDays(14);

    private DateTimeOffset? _portalRound;
    private DateTimeOffset? _fullRound;

    /// <summary>Gets when every channel was last checked (between full rounds only the main feeds are, for their pictures).</summary>
    public DateTimeOffset? FullRound
    {
        get
        {
            lock (_gate)
            {
                Load();
                return _fullRound;
            }
        }
    }

    /// <summary>Saves <see cref="FullRound"/> with the entries.</summary>
    public void SaveFullRound(DateTimeOffset at)
    {
        lock (_gate)
        {
            var entries = Load();
            _fullRound = at;
            Save(entries);
        }
    }

    /// <summary>Gets when the portal's channels were last all checked (they're checked less often than the IPTV ones).</summary>
    public DateTimeOffset? PortalRound
    {
        get
        {
            lock (_gate)
            {
                Load();
                return _portalRound;
            }
        }
    }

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

    /// <summary>Every channel's entry, read from the file in <paramref name="dataPath"/> (empty when there's none or it doesn't read).</summary>
    public static IReadOnlyDictionary<string, LiveCheckEntry> EntriesIn(string dataPath) => Read(PathIn(dataPath)).Channels;

    /// <summary>The codes of the hidden channels, read from the file in <paramref name="dataPath"/> (empty when there's none or it doesn't read).</summary>
    public static IReadOnlySet<string> HiddenIn(string dataPath)
        => Read(PathIn(dataPath)).Channels.Where(p => p.Value.Hidden).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The entry after a check of <paramref name="before"/> (null: never checked) came out as <paramref name="result"/> at
    /// <paramref name="now"/>. Pure.
    /// </summary>
    /// <param name="mayHide">False for a check that can't hide the channel on its own (one before an event): it only counts.</param>
    public static LiveCheckEntry After(LiveCheckEntry? before, string name, string folder, LiveCheckResult result, DateTimeOffset now, string? url = null, bool mayHide = true)
    {
        var entry = (before ?? new LiveCheckEntry()) with { Name = name, Folder = folder, Checked = now, Last = result.Outcome, Url = url ?? before?.Url };
        var hidden = entry.Hidden;
        return result.Outcome switch
        {
            LiveCheckOutcome.Works => entry with { Failures = 0, Hidden = false, Worked = now, Problem = null, Skew = result.Skew },
            // A missing playlist hides like any failure, on the second in a row: the proxy answers 404 for a CDN's moment too.
            LiveCheckOutcome.Gone or LiveCheckOutcome.Fails => entry with { Failures = entry.Failures + 1, Hidden = hidden || (mayHide && entry.Failures + 1 >= FailuresToHide), Problem = result.Problem },
            _ => entry with { Problem = result.Problem ?? entry.Problem },
        };
    }

    /// <summary>Applies one round's results and saves (<paramref name="mayHide"/>: see <see cref="After"/>).</summary>
    public void Apply(IEnumerable<(LiveChannelFile Channel, LiveCheckResult Result)> results, DateTimeOffset now, bool mayHide = true)
    {
        lock (_gate)
        {
            var entries = Load();
            foreach (var (channel, result) in results)
            {
                entries[channel.Code] = After(entries.GetValueOrDefault(channel.Code), channel.Name, channel.Folder, result, now, channel.Url, mayHide);
            }

            Save(entries);
        }
    }

    /// <summary>
    /// Notes the channels the "En vivo" libraries list now (<paramref name="listed"/>), and forgets the ones no library
    /// holds: at once when they're not hidden, after <see cref="ForgetUnlisted"/> when they are (a hidden channel's file
    /// is gone, so it's never listed; one the portal dropped stops being checked in time).
    /// </summary>
    public void Keep(IReadOnlySet<string> listed, DateTimeOffset now)
    {
        lock (_gate)
        {
            var entries = Load();
            foreach (var code in entries.Keys.ToList())
            {
                var entry = entries[code];
                if (listed.Contains(code))
                {
                    entries[code] = entry with { Listed = now };
                }
                else if (!entry.Hidden || now - (entry.Listed ?? entry.Checked ?? now) > ForgetUnlisted)
                {
                    entries.Remove(code);
                }
            }

            Save(entries);
        }
    }

    /// <summary>Saves <see cref="PortalRound"/> with the entries.</summary>
    public void SavePortalRound(DateTimeOffset at)
    {
        lock (_gate)
        {
            var entries = Load();
            _portalRound = at;
            Save(entries);
        }
    }

    private Dictionary<string, LiveCheckEntry> Load()
    {
        if (_entries is null)
        {
            var file = Read(_path);
            _entries = file.Channels;
            _portalRound ??= file.PortalRound;
            _fullRound ??= file.FullRound;
        }

        return _entries;
    }

    private void Save(Dictionary<string, LiveCheckEntry> entries)
    {
        _entries = entries;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new StoreFile { PortalRound = _portalRound, FullRound = _fullRound, Channels = entries }, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private static StoreFile Read(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(path), Json) is { } file)
            {
                file.Channels = new Dictionary<string, LiveCheckEntry>(file.Channels ?? new(), StringComparer.Ordinal);

                // 1.3.18.0 hid on one check (a 404, an ended list); since 1.3.18.1 it takes two in a row. Here, so the
                // sync's HiddenIn and the store read the same.
                foreach (var (code, entry) in file.Channels.Where(p => p.Value.Hidden && p.Value.Failures < FailuresToHide).ToList())
                {
                    file.Channels[code] = entry with { Hidden = false };
                }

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

        public DateTimeOffset? FullRound { get; set; }

        public Dictionary<string, LiveCheckEntry> Channels { get; set; } = new(StringComparer.Ordinal);
    }
}
