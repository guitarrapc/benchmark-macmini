using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Bench;

/// <summary>Compares two BenchmarkDotNet artifact directories written by the full JSON exporter.</summary>
internal static class Compare
{
    private sealed record Row(double Mean, double Lower, double Upper, long? Allocated);

    /// <summary>
    /// Returns a GitHub markdown table, or null when the two runs have no benchmark in common.
    /// A difference is called faster or slower only when the confidence intervals of the two
    /// means do not overlap; anything else is within measurement noise and reported as "same".
    /// </summary>
    public static string? Render(string baselineDir, string targetDir)
    {
        var baseline = Load(baselineDir);
        var target = Load(targetDir);
        var common = target.Keys.Where(baseline.ContainsKey).ToList();
        if (common.Count == 0) return null;

        var sb = new StringBuilder();
        sb.AppendLine("| Benchmark | Baseline | Target | Ratio | Verdict | Alloc baseline | Alloc target |");
        sb.AppendLine("|---|---:|---:|---:|---|---:|---:|");
        foreach (var name in common)
        {
            var (b, t) = (baseline[name], target[name]);
            var verdict = t.Upper < b.Lower ? "faster" : t.Lower > b.Upper ? "slower" : "same";
            var ratio = b.Mean > 0 ? (t.Mean / b.Mean).ToString("0.00", CultureInfo.InvariantCulture) : "-";
            sb.AppendLine($"| {name} | {Time(b.Mean)} | {Time(t.Mean)} | {ratio} | {verdict} | {Bytes(b.Allocated)} | {Bytes(t.Allocated)} |");
        }

        var onlyBaseline = baseline.Keys.Except(target.Keys).Order().ToList();
        var onlyTarget = target.Keys.Except(baseline.Keys).Order().ToList();
        if (onlyBaseline.Count > 0) sb.AppendLine().AppendLine($"Only in baseline: {string.Join(", ", onlyBaseline)}");
        if (onlyTarget.Count > 0) sb.AppendLine().AppendLine($"Only in target: {string.Join(", ", onlyTarget)}");
        return sb.ToString();
    }

    private static Dictionary<string, Row> Load(string directory)
    {
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return rows;
        foreach (var path in Directory.EnumerateFiles(directory, "*-report-full.json", SearchOption.AllDirectories).Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Benchmarks", out var benchmarks)) continue;
            foreach (var b in benchmarks.EnumerateArray())
            {
                if (!b.TryGetProperty("Statistics", out var stats) || stats.ValueKind != JsonValueKind.Object) continue;
                if (Number(stats, "Mean") is not { } mean) continue;

                var name = $"{Text(b, "Type")}.{Text(b, "Method")}";
                if (Text(b, "Parameters") is { Length: > 0 } parameters) name += $" [{parameters}]";

                double lower = mean, upper = mean;
                if (stats.TryGetProperty("ConfidenceInterval", out var ci) && ci.ValueKind == JsonValueKind.Object)
                {
                    lower = Number(ci, "Lower") ?? mean;
                    upper = Number(ci, "Upper") ?? mean;
                }

                long? allocated = null;
                if (b.TryGetProperty("Memory", out var memory) && memory.ValueKind == JsonValueKind.Object
                    && Number(memory, "BytesAllocatedPerOperation") is { } bytes)
                {
                    allocated = (long)bytes;
                }

                rows[name] = new Row(mean, lower, upper, allocated);
            }
        }
        return rows;
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Time(double nanoseconds)
    {
        (string unit, double scale)[] units = [("s", 1e9), ("ms", 1e6), ("us", 1e3)];
        foreach (var (unit, scale) in units)
        {
            if (nanoseconds >= scale) return (nanoseconds / scale).ToString("0.000", CultureInfo.InvariantCulture) + " " + unit;
        }
        return nanoseconds.ToString("0.000", CultureInfo.InvariantCulture) + " ns";
    }

    private static string Bytes(long? bytes) => bytes is null ? "-" : $"{bytes} B";
}
