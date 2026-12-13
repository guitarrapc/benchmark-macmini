using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bench;

internal static class JobState
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Canceled = "canceled";
    public const string TimedOut = "timed_out";
}

internal sealed class Job
{
    public string Id { get; set; } = "";
    public string State { get; set; } = JobState.Queued;
    public string Repo { get; set; } = "";
    public string Ref { get; set; } = "";
    public string? Baseline { get; set; }
    public string? Project { get; set; }
    public string Filter { get; set; } = "*";
    public string? Disasm { get; set; }
    public int TimeoutMinutes { get; set; }
    public List<string> ExtraArgs { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Sha { get; set; }
    public string? BaselineSha { get; set; }
    public string? ResolvedProject { get; set; }

    /// <summary>The environment revision of the machine when the job ran.</summary>
    public string? EnvRevision { get; set; }
    public string? Error { get; set; }

    [JsonIgnore]
    public bool IsTerminal =>
        State is JobState.Succeeded or JobState.Failed or JobState.Canceled or JobState.TimedOut;

    public string Summary()
    {
        var baseline = Baseline is null ? "" : $" baseline={Baseline}";
        return $"{Id}  {State,-9}  {Repo} @ {Ref}  filter={Filter}{baseline}";
    }
}

/// <summary>
/// One directory per job: job.json, log.txt, results/. After a job is created only the
/// worker rewrites job.json; other processes ask for cancellation with a marker file.
/// </summary>
internal static class JobStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Dir(string id) => Path.Combine(Settings.JobsDir, id);
    public static string LogPath(string id) => Path.Combine(Dir(id), "log.txt");
    public static string ResultsDir(string id) => Path.Combine(Dir(id), "results");
    public static string CancelMarker(string id) => Path.Combine(Dir(id), "cancel");

    public static string NewId() => $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}";

    public static bool IsValidId(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static Job? Load(string id)
    {
        if (!IsValidId(id)) return null;
        var path = Path.Combine(Dir(id), "job.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<Job>(File.ReadAllText(path), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Save(Job job)
    {
        Directory.CreateDirectory(Dir(job.Id));
        var path = Path.Combine(Dir(job.Id), "job.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(job, Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>All jobs, oldest first (ids sort chronologically).</summary>
    public static List<Job> All()
    {
        if (!Directory.Exists(Settings.JobsDir)) return [];
        return Directory.GetDirectories(Settings.JobsDir)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .Select(id => Load(id!))
            .OfType<Job>()
            .ToList();
    }

    public static void AppendLog(string id, string line)
    {
        using var stream = new FileStream(LogPath(id), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(stream);
        writer.WriteLine(line);
    }

    public static string[] ReadLog(string id)
    {
        if (!File.Exists(LogPath(id))) return [];
        using var stream = new FileStream(LogPath(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n');
    }

    /// <summary>The last BenchmarkDotNet progress line, e.g. "Remained 3 (60.0 %) benchmark(s) to run...".</summary>
    public static string? Progress(string id)
    {
        const string marker = "// ** Remained";
        var line = ReadLog(id).LastOrDefault(l => l.StartsWith(marker, StringComparison.Ordinal));
        return line?["// ** ".Length..].Trim(' ', '*');
    }
}
