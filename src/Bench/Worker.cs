using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Bench;

/// <summary>
/// The detached process that runs queued jobs one at a time. An exclusive lock on
/// worker.lock guarantees a single worker, and therefore a single benchmark, per machine.
/// </summary>
internal static partial class Worker
{
    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsid();

    private sealed class JobStopped(string state, string message) : Exception(message)
    {
        public string State { get; } = state;
    }

    /// <summary>
    /// Starts a worker that outlives the calling process and its terminal. Does nothing
    /// when this process may not write $BENCH_HOME (a sandboxed client): a worker started
    /// from there would be confined the same way, so the machine's own launchd agent,
    /// which watches the requests directory, starts it instead.
    /// </summary>
    public static void Spawn()
    {
        if (Environment.GetEnvironmentVariable("BENCH_NO_SPAWN") == "1" || !CanWriteHome()) return;

        var self = Environment.ProcessPath ?? "dotnet";
        var dll = typeof(Worker).Assembly.Location;
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        // The shell detaches stdio so that a caller capturing our output is not kept waiting.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("log=\"$1\"; shift; \"$@\" >>\"$log\" 2>&1 </dev/null &");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(Settings.WorkerLog);
        psi.ArgumentList.Add(self);
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(dll);
        }
        psi.ArgumentList.Add("worker");
        using var shell = Process.Start(psi);
        shell?.WaitForExit();
    }

    private static bool CanWriteHome()
    {
        try
        {
            Directory.CreateDirectory(Settings.Home);
            using var probe = new FileStream(Settings.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true; // locked by a running worker, so it is writable
        }
    }

    /// <summary>
    /// Whether a worker is running, judged from its heartbeat file so that a client which
    /// can only read $BENCH_HOME gets the same answer as everyone else.
    /// </summary>
    public static bool IsAlive()
    {
        try
        {
            return File.Exists(Settings.HeartbeatFile)
                && DateTime.UtcNow - File.GetLastWriteTimeUtc(Settings.HeartbeatFile) < TimeSpan.FromSeconds(15);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static DateTime lastBeat;

    private static void Beat()
    {
        if (DateTime.UtcNow - lastBeat < TimeSpan.FromSeconds(2)) return;
        lastBeat = DateTime.UtcNow;
        File.WriteAllText(Settings.HeartbeatFile, lastBeat.ToString("O"));
    }

    public static int Run()
    {
        try
        {
            setsid(); // leave the caller's session so a hangup does not reach us
        }
        catch (Exception)
        {
            // Not fatal: the worker still runs, it just shares the caller's session.
        }

        Settings.EnsureDirectories();
        Cli.CpuName(); // refresh the copy that sandboxed clients read
        while (true)
        {
            using (var held = TryLock(attempts: 10))
            {
                if (held is null) return 0; // another worker owns the queue
                try
                {
                    Beat();

                    // We hold the lock, so a job still marked running lost its worker.
                    foreach (var orphan in JobStore.All().Where(j => j.State == JobState.Running))
                    {
                        Finish(orphan, JobState.Failed, "worker died while the job was running");
                    }

                    while (NextJob() is { } job)
                    {
                        RunJob(job);
                    }
                }
                finally
                {
                    File.Delete(Settings.HeartbeatFile);
                }
            }

            // A job may have been queued between the last check and the unlock.
            if (OnHold() || !JobStore.All().Any(j => j.State == JobState.Queued)) return 0;
        }
    }

    /// <summary>Queued jobs wait while the machine is in maintenance mode (for example during an update).</summary>
    private static bool OnHold() => File.Exists(Settings.MaintenanceFile);

    private static Job? NextJob()
    {
        Beat();
        Ingest();
        if (OnHold()) return null;
        return JobStore.All().FirstOrDefault(j => j.State == JobState.Queued && JobStore.Exists(j.Id));
    }

    /// <summary>
    /// Turns request files into jobs. A request is untrusted input: only the fields a client
    /// may choose are copied, and they are validated again here.
    /// </summary>
    private static void Ingest()
    {
        foreach (var id in JobStore.RequestIds(".json").ToList())
        {
            var path = JobStore.RequestPath(id);
            try
            {
                var request = JobStore.ReadRequest(id);
                if (request is null || !JobStore.IsValidId(id) || JobStore.Exists(id))
                {
                    File.Move(path, path + ".rejected", overwrite: true);
                    continue;
                }

                var job = new Job
                {
                    Id = id,
                    Repo = request.Repo ?? "",
                    Ref = request.Ref ?? "",
                    Baseline = request.Baseline,
                    Project = request.Project,
                    Filter = request.Filter ?? "",
                    Disasm = request.Disasm,
                    TimeoutMinutes = request.TimeoutMinutes,
                    ExtraArgs = request.ExtraArgs ?? [],
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                try
                {
                    Cli.Validate(job);
                    JobStore.Save(job);
                }
                catch (UsageException ex)
                {
                    JobStore.Save(job);
                    Finish(job, JobState.Failed, $"request rejected: {ex.Message}");
                }
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[worker] cannot take request {id}: {ex.Message}");
            }
        }

        // Cancel requests for jobs that are not running are settled here; a running job is
        // stopped by Exec.
        foreach (var id in JobStore.RequestIds(".cancel").ToList())
        {
            var job = JobStore.Exists(id) ? JobStore.Load(id) : null;
            if (job is { State: JobState.Running }) continue;
            if (job is { State: JobState.Queued }) Finish(job, JobState.Canceled);
            else File.Delete(JobStore.CancelRequestPath(id));
        }
    }

    private static FileStream? TryLock(int attempts)
    {
        Directory.CreateDirectory(Settings.Home);
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                return new FileStream(Settings.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (i + 1 < attempts) Thread.Sleep(200);
            }
        }
        return null;
    }

    private static void Finish(Job job, string state, string? error = null)
    {
        job.State = state;
        job.Error = error;
        job.FinishedAt = DateTimeOffset.UtcNow;
        JobStore.Save(job);
        Log(job, $"job finished: {state}{(error is null ? "" : $" ({error})")}");
        File.Delete(JobStore.CancelRequestPath(job.Id));
    }

    private static void Log(Job job, string message) =>
        JobStore.AppendLog(job.Id, $"[bench] {DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {message}");

    private static void RunJob(Job job)
    {
        job.State = JobState.Running;
        job.StartedAt = DateTimeOffset.UtcNow;
        job.EnvRevision = Settings.EnvRevision();
        job.MemoryAtStart = Cli.MemoryState();
        JobStore.Save(job);
        Log(job, $"job {job.Id} started: {job.Repo} @ {job.Ref}");

        var deadline = DateTimeOffset.UtcNow.AddMinutes(job.TimeoutMinutes);
        var mirror = Path.Combine(Settings.ReposDir, job.Repo + ".git");
        try
        {
            Execute(job, mirror, deadline);
            Finish(job, JobState.Succeeded);
        }
        catch (JobStopped stopped)
        {
            Finish(job, stopped.State, stopped.State == JobState.Canceled ? null : stopped.Message);
        }
        catch (Exception ex)
        {
            Finish(job, JobState.Failed, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Cleanup(job, mirror);
        }
    }

    private static void Execute(Job job, string mirror, DateTimeOffset deadline)
    {
        var url = $"{Settings.GitBase}/{job.Repo}.git";
        if (!Directory.Exists(mirror))
        {
            Directory.CreateDirectory(mirror);
            Exec(job, deadline, "git init", Settings.Home, null, "git", "init", "--quiet", "--bare", mirror);
            Exec(job, deadline, "git remote add", Settings.Home, null,
                "git", "--git-dir", mirror, "remote", "add", "origin", url);
        }

        // Only branches and tags of the repository itself are fetched, so a commit that
        // exists only in a fork can never be checked out.
        Log(job, $"fetch {url}");
        Exec(job, deadline, "git fetch", Settings.Home, null,
            "git", "--git-dir", mirror, "fetch", "--prune", "--force", "origin",
            "+refs/heads/*:refs/heads/*", "+refs/tags/*:refs/tags/*");

        job.Sha = ResolveCommit(mirror, job.Ref) ?? throw new JobStopped(JobState.Failed,
            $"ref '{job.Ref}' is not a branch, tag or commit reachable from a branch of {job.Repo} (is it pushed?)");
        if (job.Baseline is not null)
        {
            job.BaselineSha = ResolveCommit(mirror, job.Baseline) ?? throw new JobStopped(JobState.Failed,
                $"baseline '{job.Baseline}' is not a branch, tag or reachable commit of {job.Repo}");
        }
        JobStore.Save(job);

        if (job.BaselineSha is not null)
        {
            RunBenchmark(job, mirror, "baseline", job.BaselineSha, deadline);
        }
        RunBenchmark(job, mirror, "target", job.Sha, deadline);

        if (job.BaselineSha is not null)
        {
            var results = JobStore.ResultsDir(job.Id);
            var table = Compare.Render(Path.Combine(results, "baseline"), Path.Combine(results, "target"));
            if (table is not null) File.WriteAllText(Path.Combine(results, "compare.md"), table);
        }
    }

    private static string? ResolveCommit(string mirror, string reference)
    {
        string[] candidates = [$"refs/heads/{reference}^{{commit}}", $"refs/tags/{reference}^{{commit}}", $"{reference}^{{commit}}"];
        foreach (var candidate in candidates)
        {
            var sha = Capture("git", "--git-dir", mirror, "rev-parse", "--verify", "--quiet", candidate);
            if (string.IsNullOrEmpty(sha)) continue;
            var reachable = Capture("git", "--git-dir", mirror, "for-each-ref", "--count=1",
                "--contains", sha, "refs/heads", "refs/tags");
            return string.IsNullOrEmpty(reachable) ? null : sha;
        }
        return null;
    }

    private static void RunBenchmark(Job job, string mirror, string label, string sha, DateTimeOffset deadline)
    {
        var tree = Path.Combine(Settings.WorkDir, job.Id, label);
        var output = Path.Combine(JobStore.ResultsDir(job.Id), label);
        Directory.CreateDirectory(Path.GetDirectoryName(tree)!);
        Directory.CreateDirectory(output);

        Log(job, $"checkout {label} {sha}");
        Exec(job, deadline, $"checkout of {label}", Settings.Home, null,
            "git", "--git-dir", mirror, "worktree", "add", "--detach", "--force", tree, sha);

        var project = job.Project ?? FindProject(tree);
        if (!File.Exists(Path.Combine(tree, project)))
        {
            throw new JobStopped(JobState.Failed, $"project not found in {label}: {project}");
        }
        job.ResolvedProject = project;
        JobStore.Save(job);

        List<string> argv =
        [
            "dotnet", "run", "-c", "Release", "--project", project, "--",
            "--filter", job.Filter, "--exporters", "github", "fulljson", "--artifacts", output,
            .. job.ExtraArgs,
        ];

        if (job.Disasm is not null)
        {
            // --envVars reaches only the benchmark processes, not the build.
            argv.AddRange(["--envVars", $"DOTNET_JitDisasm:{job.Disasm}",
                $"DOTNET_JitStdOutFile:{Path.Combine(output, "jitdisasm.txt")}"]);
        }

        Log(job, $"run {label}: {string.Join(' ', argv)}");
        // Run from the repository root so its global.json and NuGet.config apply.
        Exec(job, deadline, $"benchmark run of {label}", tree, null, [.. argv]);

        if (!Directory.EnumerateFiles(output, "*-report-github.md", SearchOption.AllDirectories).Any())
        {
            throw new JobStopped(JobState.Failed,
                $"no BenchmarkDotNet report produced for {label} (does Main pass args to BenchmarkSwitcher, and does the filter match?)");
        }
    }

    private static string FindProject(string tree)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var found = Directory.EnumerateFiles(tree, "*.csproj", options)
            .Where(p => File.ReadAllText(p).Contains("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetRelativePath(tree, p))
            .Order(StringComparer.Ordinal)
            .ToList();
        return found.Count switch
        {
            1 => found[0],
            0 => throw new JobStopped(JobState.Failed, "no project referencing BenchmarkDotNet found; pass --project"),
            _ => throw new JobStopped(JobState.Failed, $"several benchmark projects found, pass --project: {string.Join(", ", found)}"),
        };
    }

    private static void Cleanup(Job job, string mirror)
    {
        try
        {
            var work = Path.Combine(Settings.WorkDir, job.Id);
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            if (Directory.Exists(mirror)) Capture("git", "--git-dir", mirror, "worktree", "prune");
        }
        catch (Exception ex)
        {
            Log(job, $"cleanup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs a command with its output appended to the job log. Kills the whole process
    /// tree and throws when the job is canceled, times out, or the command fails.
    /// </summary>
    private static void Exec(Job job, DateTimeOffset deadline, string what, string cwd,
        Dictionary<string, string>? env, params string[] argv)
    {
        var psi = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in argv.Skip(1)) psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        foreach (var (key, value) in env ?? []) psi.Environment[key] = value;

        using var log = new StreamWriter(new FileStream(JobStore.LogPath(job.Id), FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        var gate = new object();
        void Write(string? line)
        {
            if (line is null) return;
            lock (gate)
            {
                log.WriteLine(line);
                log.Flush();
            }
        }

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        string? stopped = null;
        while (!process.WaitForExit(500))
        {
            Beat();
            if (JobStore.IsCancelRequested(job.Id)) stopped = JobState.Canceled;
            else if (DateTimeOffset.UtcNow >= deadline) stopped = JobState.TimedOut;
            if (stopped is null) continue;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Exited between the check and the kill.
            }
            break;
        }
        process.WaitForExit(); // also drains the output handlers

        if (stopped is null && JobStore.IsCancelRequested(job.Id)) stopped = JobState.Canceled;
        if (stopped == JobState.Canceled) throw new JobStopped(JobState.Canceled, "canceled");
        if (stopped == JobState.TimedOut)
        {
            throw new JobStopped(JobState.TimedOut, $"timed out after {job.TimeoutMinutes} minutes during: {what}");
        }
        if (process.ExitCode != 0)
        {
            throw new JobStopped(JobState.Failed, $"{what} failed (exit {process.ExitCode})");
        }
    }

    /// <summary>Runs a short command and returns its trimmed stdout, or null when it fails.</summary>
    public static string? Capture(params string[] argv)
    {
        try
        {
            var psi = new ProcessStartInfo(argv[0])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in argv.Skip(1)) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return null;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
