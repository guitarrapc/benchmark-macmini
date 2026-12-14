namespace Bench;

/// <summary>Locations and configuration. State lives in $BENCH_HOME (default ~/.bench).</summary>
internal static class Settings
{
    public static readonly string Home =
        Environment.GetEnvironmentVariable("BENCH_HOME") is { Length: > 0 } home
            ? Path.GetFullPath(home)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bench");

    public static readonly string JobsDir = Path.Combine(Home, "jobs");
    public static readonly string ReposDir = Path.Combine(Home, "repos");
    public static readonly string WorkDir = Path.Combine(Home, "work");
    public static readonly string LockFile = Path.Combine(Home, "worker.lock");
    public static readonly string WorkerLog = Path.Combine(Home, "worker.log");
    public static readonly string ConfigFile = Path.Combine(Home, "config");
    public static readonly string MaintenanceFile = Path.Combine(Home, "maintenance");
    public static readonly string EnvRevisionFile = Path.Combine(Home, "env-revision");
    public static readonly string HeartbeatFile = Path.Combine(Home, "worker.heartbeat");
    public static readonly string CpuNameFile = Path.Combine(Home, "cpu-name");

    private static readonly Dictionary<string, string> Config = LoadConfig();

    /// <summary>GitHub owners whose repositories may be benchmarked.</summary>
    public static string[] AllowedOwners =>
        Get("allowed_owners", "guitarrapc").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Where clients drop job and cancel requests for the worker. It can live outside
    /// $BENCH_HOME so that a sandboxed client, which cannot write there, can still submit.
    /// </summary>
    public static string RequestsDir => Path.GetFullPath(Get("requests_dir", Path.Combine(Home, "requests")));

    public static string GitBase => Get("git_base", "https://github.com").TrimEnd('/');
    public static int MinFreeGb => GetInt("min_free_gb", 5);
    public static int MaxQueue => GetInt("max_queue", 20);
    public static int TimeoutMinutes => GetInt("timeout_minutes", 60);

    public static void EnsureDirectories()
    {
        foreach (var dir in new[] { JobsDir, ReposDir, WorkDir, RequestsDir })
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // A sandboxed client may only read $BENCH_HOME; the worker creates these.
            }
        }
    }

    /// <summary>The repository commit that env/update.sh last applied to this machine, if any.</summary>
    public static string? EnvRevision()
    {
        try
        {
            return File.Exists(EnvRevisionFile) ? File.ReadAllText(EnvRevisionFile).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static long FreeGb()
    {
        try
        {
            return new DriveInfo(Home).AvailableFreeSpace / (1024L * 1024 * 1024);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static string Get(string key, string fallback) =>
        Config.TryGetValue(key, out var value) && value.Length > 0 ? value : fallback;

    private static int GetInt(string key, int fallback) =>
        int.TryParse(Get(key, ""), out var value) && value > 0 ? value : fallback;

    // "key=value" lines; '#' starts a comment line.
    private static Dictionary<string, string> LoadConfig()
    {
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(ConfigFile)) return config;
        foreach (var raw in File.ReadAllLines(ConfigFile))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (line.StartsWith('#') || eq <= 0) continue;
            config[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return config;
    }
}
