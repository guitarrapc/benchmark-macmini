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

    /// <summary>Memory state of the machine when the job started, see <c>Cli.MemoryState</c>.</summary>
    public string? MemoryAtStart { get; set; }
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
/// One directory per job: job.json, log.txt, results/. Only the worker writes there.
/// Clients talk to the worker through files in the requests directory: "id.json" asks for
/// a job, "id.cancel" asks to cancel one. A request counts as a queued job until the
/// worker has turned it into a job directory.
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
    public static string RequestPath(string id) => Path.Combine(Settings.RequestsDir, id + ".json");
    public static string CancelRequestPath(string id) => Path.Combine(Settings.RequestsDir, id + ".cancel");

    public static bool Exists(string id) => File.Exists(Path.Combine(Dir(id), "job.json"));
    public static bool IsCancelRequested(string id) => File.Exists(CancelRequestPath(id));

    public static string NewId() => $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}";

    public static bool IsValidId(string id) =>
        id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static Job? Load(string id)
    {
        if (!IsValidId(id)) return null;
        return ReadFile(Path.Combine(Dir(id), "job.json")) ?? ReadRequest(id);
    }

    /// <summary>A request the worker has not picked up yet, shown as a queued job.</summary>
    public static Job? ReadRequest(string id)
    {
        var request = ReadFile(RequestPath(id));
        if (request is null) return null;
        request.Id = id;
        request.State = JobState.Queued;
        return request;
    }

    private static Job? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Job>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Asks the worker to run a job.</summary>
    public static void Submit(Job job)
    {
        Directory.CreateDirectory(Settings.RequestsDir);
        var tmp = Path.Combine(Settings.RequestsDir, $".{job.Id}.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(job, Json));
        File.Move(tmp, RequestPath(job.Id), overwrite: true);
    }

    /// <summary>Asks the worker to cancel a job.</summary>
    public static void RequestCancel(string id)
    {
        Directory.CreateDirectory(Settings.RequestsDir);
        File.WriteAllText(CancelRequestPath(id), "");
    }

    public static IEnumerable<string> RequestIds(string extension) =>
        Directory.Exists(Settings.RequestsDir)
            ? Directory.GetFiles(Settings.RequestsDir, "*" + extension)
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Where(id => !id.StartsWith('.'))
                .Order(StringComparer.Ordinal)
            : [];

    public static void Save(Job job)
    {
        Directory.CreateDirectory(Dir(job.Id));
        var path = Path.Combine(Dir(job.Id), "job.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(job, Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>All jobs and pending requests, oldest first (ids sort chronologically).</summary>
    public static List<Job> All()
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(Settings.JobsDir))
        {
            foreach (var dir in Directory.GetDirectories(Settings.JobsDir)) ids.Add(Path.GetFileName(dir));
        }
        foreach (var id in RequestIds(".json")) ids.Add(id);
        return ids.Select(Load).OfType<Job>().ToList();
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
