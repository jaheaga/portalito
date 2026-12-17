using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Portalito.Live;

/// <summary>
/// CPU use read from <c>/proc</c> (Linux, Docker included; null elsewhere), as in the Pluto TV and BBC plugins' status
/// pages: the whole machine's, and each ffmpeg reading a live channel's playlist from this server's proxy -- by the
/// channel code in its input address. Percent of the whole machine (100 = every core busy), from the change since the
/// previous reading; readings closer than <see cref="MinGap"/> reuse the last values.
/// </summary>
public static partial class ProcCpu
{
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(2);
    private static readonly object Gate = new();
    private static readonly Dictionary<int, (long Ticks, DateTime At, double? Percent)> Processes = new();
    private static (long Busy, long Total, double? Percent) _machine;
    private static DateTime _machineAt;

    /// <summary>The machine's CPU use now; null without <c>/proc/stat</c>.</summary>
    public static double? Machine()
    {
        try
        {
            var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
            if (line is null)
            {
                return null;
            }

            var numbers = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(n => long.Parse(n, CultureInfo.InvariantCulture)).ToArray();
            var idle = numbers[3] + (numbers.Length > 4 ? numbers[4] : 0);
            var total = numbers.Sum();
            lock (Gate)
            {
                var now = DateTime.UtcNow;
                if (now - _machineAt < MinGap)
                {
                    return _machine.Percent;
                }

                var (busy0, total0, _) = _machine;
                var percent = total0 > 0 && total > total0 ? 100.0 * ((total - idle) - busy0) / (total - total0) : (double?)null;
                _machine = (total - idle, total, percent);
                _machineAt = now;
                return percent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// The ffmpeg processes reading a live channel through this server (channel code -> CPU percent, summed when several
    /// read the same channel; null percent on the first reading). Empty without <c>/proc</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, double?> LiveFfmpeg()
    {
        var found = new Dictionary<string, double?>(StringComparer.Ordinal);
        if (!Directory.Exists("/proc"))
        {
            return found;
        }

        var now = DateTime.UtcNow;
        var seen = new HashSet<int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var command = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ');
                if (!command.Contains("ffmpeg", StringComparison.Ordinal) || ChannelOf(command) is not { } code)
                {
                    continue;
                }

                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                var ticks = long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture);
                double? percent;
                lock (Gate)
                {
                    seen.Add(pid);
                    if (Processes.TryGetValue(pid, out var last) && now - last.At < MinGap)
                    {
                        percent = last.Percent;
                    }
                    else
                    {
                        // Clock ticks are 1/100 s on Linux; divided over every core.
                        percent = Processes.TryGetValue(pid, out last) && now > last.At
                            ? (ticks - last.Ticks) / 100.0 / (now - last.At).TotalSeconds / Environment.ProcessorCount * 100.0
                            : null;
                        Processes[pid] = (ticks, now, percent);
                    }
                }

                found[code] = found.TryGetValue(code, out var sum) && sum is { } s ? s + (percent ?? 0) : percent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                // The process ended meanwhile, or isn't ours to read.
            }
        }

        lock (Gate)
        {
            foreach (var gone in Processes.Keys.Where(p => !seen.Contains(p)).ToList())
            {
                Processes.Remove(gone);
            }
        }

        return found;
    }

    /// <summary>The live channel an ffmpeg command line reads: a portal channel's code, or an IPTV one's as <c>x&lt;id&gt;</c>.</summary>
    public static string? ChannelOf(string command)
        => LiveInput().Match(command) is { Success: true } m
            ? (m.Groups["x"].Success ? "x" : string.Empty) + Uri.UnescapeDataString(m.Groups["code"].Value)
            : null;

    [GeneratedRegex(@"/Portalito/(?:(?<x>x)(?:tv|tvd|live)|tv|live)/(?<code>[^/.?\s""]+)\.m3u8")]
    private static partial Regex LiveInput();
}
