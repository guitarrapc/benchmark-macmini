using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Bench;

// Exit codes: 0 ok, 1 job failed, 2 usage error, 3 job not finished, 4 not accepting jobs.
try
{
    var rest = args.Skip(1).ToArray();
    return args.FirstOrDefault() switch
    {
        "status" => Cli.Status(),
        "run" => Cli.Run(rest),
        "wait" => Cli.Wait(rest),
        "result" => Cli.Result(rest),
        "log" => Cli.Log(rest),
        "cancel" => Cli.Cancel(rest),
        "list" => Cli.List(rest),
        "prune" => Cli.Prune(rest),
        "doctor" => Cli.Doctor(),
        "worker" => Worker.Run(),
        "kick" => Cli.Kick(),
        "requests-dir" => Cli.RequestsDir(),
        "version" or "--version" => Cli.Version(),
        null or "help" or "-h" or "--help" => Cli.Usage(Console.Out, 0),
        var unknown => Cli.Fail($"unknown command: {unknown}"),
    };
}
catch (UsageException ex)
{
    return Cli.Fail(ex.Message);
}

internal sealed class UsageException(string message) : Exception(message);

internal static partial class Cli
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex RepoPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_./-]*$")]
    private static partial Regex RefPattern();

    private const string RunUsage = """
        usage: bench run <owner/repo> <ref> [options] [-- <extra BenchmarkDotNet args>]

          <ref>                 branch, tag or commit SHA that is pushed to the repository
          --project <path>      benchmark .csproj, relative to the repository root
                                (default: the only project that references BenchmarkDotNet)
          --filter <glob>       BenchmarkDotNet --filter (default: *)
          --baseline <ref>      also run this ref in the same job and compare against it
          --disasm <pattern>    dump JIT assembly of matching methods (DOTNET_JitDisasm)
          --timeout <minutes>   kill the job after this long (default: 60)
          --wait                wait for the job and print its result
        """;

    public static int Usage(TextWriter writer, int exitCode)
    {
        writer.WriteLine("""
            bench - serial BenchmarkDotNet job runner

              bench status                     machine state, running job, queue
              bench run <owner/repo> <ref> ... queue a benchmark job (bench run --help)
              bench wait <id> [--max <sec>]    wait for a job, then print its result
              bench result <id>                print the result of a job
              bench log <id> [-f]              print the job log
              bench cancel <id>                cancel a queued or running job
              bench list [count]               recent jobs
              bench prune [days]               delete finished jobs older than N days (30)
              bench doctor                     check prerequisites

            Jobs wait while $BENCH_HOME/maintenance exists.

            exit codes: 0 ok, 1 job failed, 2 usage error, 3 job not finished, 4 not accepting
            state lives in $BENCH_HOME (default ~/.bench)
            """);
        return exitCode;
    }

    public static int Fail(string message)
    {
        Console.Error.WriteLine($"bench: {message}");
        return 2;
    }

    /// <summary>Starts a worker if this process is allowed to (used after maintenance ends).</summary>
    public static int Kick()
    {
        Worker.Spawn();
        return 0;
    }

    public static int RequestsDir()
    {
        Console.WriteLine(Settings.RequestsDir);
        return 0;
    }

    public static int Version()
    {
        Console.WriteLine(typeof(Cli).Assembly.GetName().Version?.ToString(3));
        return 0;
    }

    // --- status ---------------------------------------------------------------

    /// <summary>Why new jobs cannot be accepted, or null when they can.</summary>
    private static string? RefusalReason(List<Job> jobs)
    {
        if (File.Exists(Settings.MaintenanceFile))
        {
            return $"maintenance: {File.ReadLines(Settings.MaintenanceFile).FirstOrDefault()}".TrimEnd(' ', ':');
        }
        if (Worker.Capture("git", "--version") is null) return "git not found";
        if (Worker.Capture("dotnet", "--version") is null) return "dotnet not found";
        var free = Settings.FreeGb();
        if (free >= 0 && free < Settings.MinFreeGb) return $"low disk space: {free}GB free, need {Settings.MinFreeGb}GB";
        var queued = jobs.Count(j => j.State == JobState.Queued);
        if (queued >= Settings.MaxQueue) return $"queue full: {queued} jobs queued";
        return null;
    }

    public static int Status()
    {
        Settings.EnsureDirectories();
        var jobs = JobStore.All();
        var alive = Worker.IsAlive();
        var running = alive ? jobs.FirstOrDefault(j => j.State == JobState.Running) : null;
        var queued = jobs.Where(j => j.State == JobState.Queued).ToList();
        var reason = RefusalReason(jobs);

        Console.WriteLine($"state:     {(running is not null ? "running" : alive && queued.Count > 0 ? "starting" : "idle")}");
        Console.WriteLine($"accepting: {(reason is null ? "yes" : $"no ({reason})")}");
        if (running is not null)
        {
            Console.WriteLine($"current:   {running.Summary()}");
            Console.WriteLine($"started:   {running.StartedAt:u}");
            if (JobStore.Progress(running.Id) is { } progress) Console.WriteLine($"progress:  {progress}");
        }
        Console.WriteLine($"queued:    {queued.Count}");
        foreach (var job in queued) Console.WriteLine($"           {job.Summary()}");

        Console.WriteLine($"machine:   {Environment.MachineName}");
        Console.WriteLine($"arch:      {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}");
        Console.WriteLine($"cpu:       {CpuName()}");
        Console.WriteLine($"os:        {RuntimeInformation.OSDescription}");
        Console.WriteLine($"sdks:      {DotnetVersions("--list-sdks", prefix: "")}");
        Console.WriteLine($"runtimes:  {DotnetVersions("--list-runtimes", prefix: "Microsoft.NETCore.App ")}");
        Console.WriteLine($"env:       {Settings.EnvRevision() ?? "unmanaged"}");
        Console.WriteLine($"memory:    {MemoryState() ?? "unknown"}");
        Console.WriteLine($"load:      {LoadAverage()}");
        Console.WriteLine($"disk free: {Settings.FreeGb()}GB");
        return 0;
    }

    /// <summary>
    /// The CPU model. A sandboxed client may not query it (sysctl is denied there), so every
    /// process that can read it, the worker included, leaves the answer in $BENCH_HOME for
    /// those that cannot.
    /// </summary>
    public static string CpuName()
    {
        var name = QueryCpuName();
        try
        {
            if (name is not null)
            {
                if (!File.Exists(Settings.CpuNameFile) || File.ReadAllText(Settings.CpuNameFile).Trim() != name)
                {
                    File.WriteAllText(Settings.CpuNameFile, name);
                }
                return name;
            }
            return File.Exists(Settings.CpuNameFile) ? File.ReadAllText(Settings.CpuNameFile).Trim() : "unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return name ?? "unknown";
        }
    }

    private static string? QueryCpuName()
    {
        if (OperatingSystem.IsMacOS())
        {
            return Worker.Capture("sysctl", "-n", "machdep.cpu.brand_string") is { Length: > 0 } brand ? brand : null;
        }
        try
        {
            var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
            return line?[(line.IndexOf(':') + 1)..].Trim();
        }
        catch (IOException)
        {
            return null;
        }
    }

    // Lines look like "11.0.101 [/path]" (SDKs) and "Microsoft.NETCore.App 11.0.1 [/path]" (runtimes).
    private static string DotnetVersions(string option, string prefix)
    {
        var versions = (Worker.Capture("dotnet", option) ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Select(line => line[prefix.Length..].Split(' ')[0])
            .Distinct()
            .ToList();
        return versions.Count > 0 ? string.Join(", ", versions) : "not found";
    }

    /// <summary>
    /// How much memory the system could hand out right now, for example "82% free of 16 GB".
    /// This counts memory the OS can reclaim at once (file cache, purgeable pages), unlike
    /// the "Available" figure in a BenchmarkDotNet header on macOS, which counts only pages
    /// that are entirely unused and so looks alarmingly small on a healthy machine.
    /// </summary>
    public static string? MemoryState()
    {
        long totalBytes;
        int freePercent;
        if (OperatingSystem.IsMacOS())
        {
            // "The system has 17179869184 (...)" and "System-wide memory free percentage: 82%"
            var output = Worker.Capture("memory_pressure", "-Q") ?? "";
            var total = Regex.Match(output, @"The system has (\d+)");
            var free = Regex.Match(output, @"free percentage:\s*(\d+)%");
            if (!total.Success || !free.Success) return null;
            totalBytes = long.Parse(total.Groups[1].Value);
            freePercent = int.Parse(free.Groups[1].Value);
        }
        else
        {
            try
            {
                long Kb(string key) => long.Parse(Regex.Match(
                    File.ReadLines("/proc/meminfo").First(l => l.StartsWith(key + ":", StringComparison.Ordinal)), @"\d+").Value);
                totalBytes = Kb("MemTotal") * 1024;
                freePercent = (int)(Kb("MemAvailable") * 100 / Kb("MemTotal"));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }
        var gb = Math.Round(totalBytes / (1024.0 * 1024 * 1024));
        return $"{freePercent}% free of {gb} GB{(freePercent < 15 ? " (low)" : "")}";
    }

    private static string LoadAverage()
    {
        var uptime = Worker.Capture("uptime") ?? "";
        var index = uptime.LastIndexOf(':');
        return index >= 0 ? uptime[(index + 1)..].Trim() : "unknown";
    }

    // --- run ------------------------------------------------------------------

    public static int Run(string[] args)
    {
        Settings.EnsureDirectories();
        var job = new Job { TimeoutMinutes = Settings.TimeoutMinutes };
        var positional = new List<string>();
        var wait = false;

        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--project": job.Project = Value(); break;
                case "--filter": job.Filter = Value(); break;
                case "--baseline": job.Baseline = Value(); break;
                case "--disasm": job.Disasm = Value(); break;
                case "--timeout":
                    job.TimeoutMinutes = int.TryParse(Value(), out var minutes) && minutes > 0
                        ? minutes
                        : throw new UsageException("--timeout needs a positive number of minutes");
                    break;
                case "--wait": wait = true; break;
                case "-h" or "--help":
                    Console.WriteLine(RunUsage);
                    return 0;
                case "--":
                    job.ExtraArgs.AddRange(args.Skip(i + 1));
                    i = args.Length;
                    break;
                case var option when option.StartsWith('-'):
                    throw new UsageException($"unknown option: {option}");
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count != 2)
        {
            Console.Error.WriteLine(RunUsage);
            return 2;
        }
        (job.Repo, job.Ref) = (positional[0], positional[1]);
        Validate(job);

        var reason = RefusalReason(JobStore.All());
        if (reason is not null)
        {
            Console.Error.WriteLine($"bench: not accepting jobs: {reason}");
            return 4;
        }

        job.Id = JobStore.NewId();
        job.CreatedAt = DateTimeOffset.UtcNow;
        JobStore.Submit(job);
        Worker.Spawn();

        Console.WriteLine(job.Id);
        return wait ? Wait([job.Id]) : 0;
    }

    /// <summary>The rules a job must meet. The worker applies them again to every request it picks up.</summary>
    public static void Validate(Job job)
    {
        if (job.Filter is not { Length: > 0 } || job.Filter.Contains('\n') || (job.Disasm?.Contains('\n') ?? false))
        {
            throw new UsageException("filter and disasm must be single-line and filter must not be empty");
        }
        if (job.ExtraArgs.Any(arg => arg is null))
        {
            throw new UsageException("extra arguments must be strings");
        }
        if (job.TimeoutMinutes is < 1 or > 24 * 60)
        {
            throw new UsageException("timeout must be between 1 minute and 24 hours");
        }
        if (!RepoPattern().IsMatch(job.Repo) || job.Repo.Contains(".."))
        {
            throw new UsageException($"invalid repo: {job.Repo} (expected owner/name)");
        }
        var owner = job.Repo.Split('/')[0];
        if (!Settings.AllowedOwners.Contains(owner, StringComparer.OrdinalIgnoreCase))
        {
            throw new UsageException(
                $"owner '{owner}' is not allowed (allowed_owners={string.Join(',', Settings.AllowedOwners)} in {Settings.ConfigFile})");
        }
        foreach (var reference in new[] { job.Ref, job.Baseline })
        {
            if (reference is not null && (!RefPattern().IsMatch(reference) || reference.Contains("..")))
            {
                throw new UsageException($"invalid ref: {reference}");
            }
        }
        if (job.Project is { } project && (Path.IsPathRooted(project) || project.StartsWith('-') || project.Split('/', '\\').Contains("..")))
        {
            throw new UsageException($"invalid project path: {project} (must be relative to the repository root)");
        }
    }

    // --- result, wait, log, cancel, list, prune -------------------------------

    private static Job RequireJob(string[] args)
    {
        var id = args.FirstOrDefault(a => !a.StartsWith('-')) ?? throw new UsageException("job id required");
        return JobStore.Load(id) ?? throw new UsageException($"no such job: {id}");
    }

    public static int Result(string[] args)
    {
        var job = RequireJob(args);
        var results = JobStore.ResultsDir(job.Id);

        Console.WriteLine($"job:       {job.Id}");
        Console.WriteLine($"state:     {job.State}");
        Console.WriteLine($"repo:      {job.Repo}");
        Console.WriteLine($"ref:       {job.Ref} ({job.Sha ?? "unresolved"})");
        if (job.Baseline is not null) Console.WriteLine($"baseline:  {job.Baseline} ({job.BaselineSha ?? "unresolved"})");
        if (job.ResolvedProject is not null) Console.WriteLine($"project:   {job.ResolvedProject}");
        Console.WriteLine($"filter:    {job.Filter}");
        if (job.EnvRevision is not null) Console.WriteLine($"env:       {job.EnvRevision}");
        if (job.MemoryAtStart is not null) Console.WriteLine($"memory:    {job.MemoryAtStart} when the job started");
        if (job.StartedAt is not null) Console.WriteLine($"started:   {job.StartedAt:u}");
        if (job.FinishedAt is not null) Console.WriteLine($"finished:  {job.FinishedAt:u}");
        Console.WriteLine($"artifacts: {results}");
        if (job.Error is not null) Console.WriteLine($"error:     {job.Error}");

        if (!job.IsTerminal)
        {
            if (JobStore.Progress(job.Id) is { } progress) Console.WriteLine($"progress:  {progress}");
            return 3;
        }
        if (job.State != JobState.Succeeded)
        {
            Console.WriteLine();
            Console.WriteLine("--- last 40 log lines ---");
            foreach (var line in JobStore.ReadLog(job.Id).TakeLast(40)) Console.WriteLine(line);
            return 1;
        }

        Console.WriteLine();
        var comparison = Path.Combine(results, "compare.md");
        if (File.Exists(comparison))
        {
            Console.WriteLine("## Comparison (baseline -> target)");
            Console.WriteLine();
            Console.WriteLine(File.ReadAllText(comparison));
        }
        if (job.Baseline is not null)
        {
            Console.WriteLine($"## Baseline: {job.Baseline}");
            Console.WriteLine();
            PrintReports(Path.Combine(results, "baseline"));
        }
        Console.WriteLine($"## Target: {job.Ref}");
        Console.WriteLine();
        PrintReports(Path.Combine(results, "target"));

        var disasm = Directory.EnumerateFiles(results, "jitdisasm.txt", SearchOption.AllDirectories).Order().ToList();
        if (disasm.Count > 0)
        {
            Console.WriteLine("JIT disassembly:");
            foreach (var path in disasm) Console.WriteLine($"  {path}");
        }
        return 0;
    }

    private static void PrintReports(string directory)
    {
        const string suffix = "-report-github.md";
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*" + suffix, SearchOption.AllDirectories).Order())
        {
            Console.WriteLine($"### {Path.GetFileName(path)[..^suffix.Length]}");
            Console.WriteLine();
            Console.WriteLine(File.ReadAllText(path).TrimEnd());
            Console.WriteLine();
        }
    }

    public static int Wait(string[] args)
    {
        var max = 0;
        var index = Array.IndexOf(args, "--max");
        if (index >= 0 && (index + 1 >= args.Length || !int.TryParse(args[index + 1], out max)))
        {
            throw new UsageException("--max needs a number of seconds");
        }
        var id = RequireJob(index >= 0 ? [.. args[..index], .. args[(index + 2)..]] : args).Id;

        var start = DateTimeOffset.UtcNow;
        string? last = null;
        while (true)
        {
            var job = JobStore.Load(id) ?? throw new UsageException($"no such job: {id}");
            if (job.IsTerminal) break;

            var current = $"{job.State} {JobStore.Progress(id)}".TrimEnd();
            if (current != last) Console.Error.WriteLine($"[{id}] {current}");
            last = current;

            if (max > 0 && (DateTimeOffset.UtcNow - start).TotalSeconds >= max)
            {
                Console.Error.WriteLine($"[{id}] still {job.State} after {max}s; run 'bench wait {id}' again");
                return 3;
            }
            Thread.Sleep(2000);
        }
        return Result([id]);
    }

    public static int Log(string[] args)
    {
        var job = RequireJob(args);
        var follow = args.Contains("-f") || args.Contains("--follow");
        var path = JobStore.LogPath(job.Id);
        long position = 0;
        while (true)
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                stream.Seek(position, SeekOrigin.Begin);
                using var reader = new StreamReader(stream);
                Console.Write(reader.ReadToEnd());
                position = stream.Length;
            }
            if (!follow || (JobStore.Load(job.Id)?.IsTerminal ?? true)) return 0;
            Thread.Sleep(1000);
        }
    }

    public static int Cancel(string[] args)
    {
        var job = RequireJob(args);
        if (job.IsTerminal)
        {
            Console.WriteLine($"job {job.Id} already {job.State}");
            return 0;
        }
        // The worker owns the job: it sees the request, kills the process tree and records the state.
        JobStore.RequestCancel(job.Id);
        Worker.Spawn();
        Console.WriteLine($"cancel requested for {job.Id}");
        return 0;
    }

    public static int List(string[] args)
    {
        var count = 20;
        if (args.Length > 0 && !int.TryParse(args[0], out count)) throw new UsageException("usage: bench list [count]");
        foreach (var job in JobStore.All().TakeLast(count)) Console.WriteLine(job.Summary());
        return 0;
    }

    public static int Prune(string[] args)
    {
        var days = 30;
        if (args.Length > 0 && !int.TryParse(args[0], out days)) throw new UsageException("usage: bench prune [days]");
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        foreach (var job in JobStore.All().Where(j => JobStore.Exists(j.Id) && j.IsTerminal && (j.FinishedAt ?? j.CreatedAt) < cutoff))
        {
            Directory.Delete(JobStore.Dir(job.Id), recursive: true);
            Console.WriteLine($"removed {job.Id}");
        }
        return 0;
    }

    public static int Doctor()
    {
        Settings.EnsureDirectories();
        var ok = true;
        foreach (var tool in new[] { "git", "dotnet" })
        {
            var version = Worker.Capture(tool, "--version");
            Console.WriteLine(version is null ? $"FAIL  {tool} not found" : $"ok    {tool}: {version}");
            ok &= version is not null;
        }
        Console.WriteLine($"ok    home: {Settings.Home} ({Settings.FreeGb()}GB free)");
        Console.WriteLine($"ok    allowed owners: {string.Join(',', Settings.AllowedOwners)}");
        Console.WriteLine($"ok    git base: {Settings.GitBase}");
        Console.WriteLine($"ok    requests: {Settings.RequestsDir}");
        if (File.Exists(Settings.MaintenanceFile)) Console.WriteLine($"warn  maintenance mode is on: {Settings.MaintenanceFile}");
        if (OperatingSystem.IsMacOS())
        {
            // In a sandbox pmset prints only its heading, which says nothing either way.
            var sleep = (Worker.Capture("pmset", "-g") ?? "").Split('\n')
                .Select(l => Regex.Match(l, @"^\s*sleep\s+(\d+)"))
                .FirstOrDefault(m => m.Success);
            Console.WriteLine(sleep is null ? "ok    system sleep: not readable from here"
                : sleep.Groups[1].Value == "0" ? "ok    system sleep disabled"
                : "warn  system sleep is enabled: sudo pmset -a sleep 0");
        }
        return ok ? 0 : 1;
    }
}
