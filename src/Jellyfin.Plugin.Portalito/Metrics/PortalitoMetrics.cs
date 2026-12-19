using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.Portalito.Metrics;

/// <summary>
/// The plugin's own counters for <c>GET /Portalito/Metrics</c> (Prometheus text format), kept since the server started:
/// Prometheus sees a restart as a counter going back to zero and copes. Fed from places that already count or log the
/// same thing -- the portal meter, the live activity, the playback-start timing -- so nothing is measured twice.
/// Counting never throws and costs a dictionary update.
/// </summary>
public static class PortalitoMetrics
{
    private static readonly ConcurrentDictionary<(string Name, string Labels), double> Counters = new();

    /// <summary>Adds <paramref name="amount"/> to a counter, by its labels (name and value pairs).</summary>
    public static void Add(string name, double amount, params (string Name, string Value)[] labels)
        => Counters.AddOrUpdate((name, Labels(labels)), amount, (_, n) => n + amount);

    /// <summary>Adds one to a counter.</summary>
    public static void Count(string name, params (string Name, string Value)[] labels) => Add(name, 1, labels);

    /// <summary>The counters as they are now (tests).</summary>
    public static double Get(string name, params (string Name, string Value)[] labels)
        => Counters.TryGetValue((name, Labels(labels)), out var n) ? n : 0;

    /// <summary>Forgets every counter (tests).</summary>
    public static void Clear() => Counters.Clear();

    /// <summary>Writes every counter, with a <c># TYPE … counter</c> line per name.</summary>
    public static void WriteCounters(StringBuilder text)
    {
        foreach (var group in Counters.ToArray().GroupBy(c => c.Key.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            text.Append("# TYPE ").Append(group.Key).Append(" counter\n");
            foreach (var counter in group.OrderBy(c => c.Key.Labels, StringComparer.Ordinal))
            {
                text.Append(group.Key).Append(counter.Key.Labels).Append(' ').Append(Number(counter.Value)).Append('\n');
            }
        }
    }

    /// <summary>Writes one gauge: its <c># TYPE</c> line and its samples.</summary>
    public static void WriteGauge(StringBuilder text, string name, IEnumerable<(double Value, (string Name, string Value)[] Labels)> samples)
    {
        text.Append("# TYPE ").Append(name).Append(" gauge\n");
        foreach (var (value, labels) in samples)
        {
            text.Append(name).Append(Labels(labels)).Append(' ').Append(Number(value)).Append('\n');
        }
    }

    /// <summary>Writes one gauge without labels.</summary>
    public static void WriteGauge(StringBuilder text, string name, double value)
        => WriteGauge(text, name, new[] { (value, Array.Empty<(string, string)>()) });

    /// <summary><c>{a="x",b="y"}</c>, with the values escaped as the text format asks; empty without labels.</summary>
    internal static string Labels((string Name, string Value)[] labels)
    {
        if (labels.Length == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder("{");
        for (var i = 0; i < labels.Length; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            text.Append(labels[i].Name).Append("=\"")
                .Append((labels[i].Value ?? string.Empty).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal))
                .Append('"');
        }

        return text.Append('}').ToString();
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
