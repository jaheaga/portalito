using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Portalito.Sports;

/// <summary>An automatic event the owner removed: the script must not publish it again.</summary>
public sealed record SportsSkip
{
    /// <summary>Gets the script's own key for the event (<c>espn-esp.1-123456</c>).</summary>
    public string Key { get; init; } = string.Empty;

    public string? Title { get; init; }

    /// <summary>Gets when the event starts: the skip is forgotten some days after.</summary>
    public DateTimeOffset? Start { get; init; }

    /// <summary>Gets when it was removed.</summary>
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// What the events script leaves for the "Sports" page, in <c>portalito</c> under Jellyfin's data folder, apart from the
/// settings so saving them never loses it: its last run's report (<c>sports-report.json</c>, kept as the script wrote it)
/// and the automatic events the owner removed (<c>sports-skip.json</c>). Each file is written whole, through a temporary file.
/// </summary>
public sealed class SportsStore
{
    /// <summary>The biggest report kept: a run's report is a few kilobytes.</summary>
    public const int MaxReportBytes = 512 * 1024;

    /// <summary>How long after its start a skip is kept (the event is long over by then).</summary>
    public static readonly TimeSpan KeepSkip = TimeSpan.FromDays(2);

    /// <summary>How long a skip without a start is kept.</summary>
    public static readonly TimeSpan KeepSkipWithoutStart = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly object _gate = new();
    private readonly string _folder;
    private readonly TimeProvider _time;

    public SportsStore(string dataPath, TimeProvider? time = null)
    {
        _folder = Path.Combine(dataPath, "portalito");
        _time = time ?? TimeProvider.System;
    }

    private string ReportPath => Path.Combine(_folder, "sports-report.json");

    private string SkipPath => Path.Combine(_folder, "sports-skip.json");

    /// <summary>The last report, with <c>Received</c> (when it came), or null before the first.</summary>
    public JsonNode? Report()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(ReportPath) ? JsonNode.Parse(File.ReadAllText(ReportPath)) : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Keeps <paramref name="report"/> (a JSON object) as the last report. False when it isn't one or is too big.</summary>
    public bool SaveReport(JsonNode? report)
    {
        if (report is not JsonObject body)
        {
            return false;
        }

        body["Received"] = _time.GetUtcNow();
        var text = body.ToJsonString(Json);
        if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxReportBytes)
        {
            return false;
        }

        lock (_gate)
        {
            WriteWhole(ReportPath, text);
        }

        return true;
    }

    /// <summary>The skips still kept, soonest start first.</summary>
    public IReadOnlyList<SportsSkip> Skips()
    {
        lock (_gate)
        {
            return Current(ReadSkips());
        }
    }

    /// <summary>Adds (or refreshes) a skip; the old ones are forgotten on the way.</summary>
    public SportsSkip AddSkip(string key, string? title, DateTimeOffset? start)
    {
        var skip = new SportsSkip { Key = key.Trim(), Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(), Start = start, At = _time.GetUtcNow() };
        lock (_gate)
        {
            var skips = Current(ReadSkips()).Where(s => !string.Equals(s.Key, skip.Key, StringComparison.Ordinal)).Append(skip).ToList();
            WriteWhole(SkipPath, JsonSerializer.Serialize(skips, Json));
        }

        return skip;
    }

    /// <summary>Removes a skip, so the script may publish that event again. False when there was none.</summary>
    public bool RemoveSkip(string key)
    {
        lock (_gate)
        {
            var skips = Current(ReadSkips());
            var left = skips.Where(s => !string.Equals(s.Key, key, StringComparison.Ordinal)).ToList();
            if (left.Count == skips.Count)
            {
                return false;
            }

            WriteWhole(SkipPath, JsonSerializer.Serialize(left, Json));
            return true;
        }
    }

    private List<SportsSkip> Current(IEnumerable<SportsSkip> skips)
    {
        var now = _time.GetUtcNow();
        return skips
            .Where(s => s.Start is { } start ? now - start < KeepSkip : now - s.At < KeepSkipWithoutStart)
            .OrderBy(s => s.Start ?? DateTimeOffset.MaxValue)
            .ToList();
    }

    private List<SportsSkip> ReadSkips()
    {
        try
        {
            return File.Exists(SkipPath) ? JsonSerializer.Deserialize<List<SportsSkip>>(File.ReadAllText(SkipPath), Json) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new();
        }
    }

    private void WriteWhole(string path, string text)
    {
        Directory.CreateDirectory(_folder);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}
