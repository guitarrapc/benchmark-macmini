# Architecture

How `bench` and the benchmark machine fit together. The diagrams are [Mermaid](https://mermaid.js.org/)
and render on GitHub. Names in them are the ones used in the code and scripts, so each box can be
found with a search.

- [Overview](#overview)
- [Running a job](#running-a-job)
- [Job states](#job-states)
- [Sandboxed clients](#sandboxed-clients)
- [Keeping the machine up to date](#keeping-the-machine-up-to-date)
- [State on disk](#state-on-disk)

## Overview

Clients only talk to `bin/bench` on the benchmark machine. `bench` turns a request into a job,
and a single worker runs jobs one at a time against a commit fetched from GitHub. The toolchain
the worker uses is declared in this repository and applied to the machine by `env/update.sh`.

```mermaid
flowchart LR
  client["Clients<br/>shell, ssh, Claude Code"] -- "bench run" --> cli
  subgraph machine["Benchmark machine (Mac mini)"]
    cli["bin/bench"] --> worker["worker<br/>one job at a time"] --> home[("~/.bench<br/>results")]
    update["env/update.sh<br/>daily"] --> home
  end
  worker -- "fetch" --> repos["GitHub<br/>benchmarked repos"]
  update -- "pull" --> self["GitHub<br/>this repo"]
```

| Part | Where | Role |
|---|---|---|
| `bin/bench` | [`bin/bench`](../bin/bench), [`src/Bench/Program.cs`](../src/Bench/Program.cs) | CLI. Validates a job, writes a request, reads status and results. Builds itself on first use. |
| Worker | [`src/Bench/Worker.cs`](../src/Bench/Worker.cs) | Holds `worker.lock`, so only one runs. Turns requests into jobs and runs them in order. |
| bench-worker agent | `install_worker_agent` in [`env/update.sh`](../env/update.sh) | launchd agent that starts the worker when the requests directory changes, and every 60 s. |
| bench-update agent | [`env/bootstrap.sh`](../env/bootstrap.sh) | launchd agent that runs `env/update.sh` daily at 04:17. |
| `env/mise.toml` | [`env/mise.toml`](../env/mise.toml) | Exact .NET SDK versions of the machine. |
| update-sdk, ci | [`.github/workflows/`](../.github/workflows/) | Move each SDK pin to the newest patch of its channel, after a from-scratch test on macOS and Linux. |

## Running a job

`bench run` returns a job id right away. The job runs detached, so the client can disconnect and
come back for the result with `bench wait` or `bench result`.

```mermaid
sequenceDiagram
  actor client as Client
  participant cli as bin/bench
  participant worker as worker
  participant repo as GitHub
  participant job as jobs/{id}

  client->>cli: bench run repo SHA
  cli->>worker: request {id}.json
  cli-->>client: job id
  worker->>worker: validate again
  worker->>repo: fetch branches, tags
  opt --baseline
    worker->>job: run baseline
  end
  worker->>job: run target, compare
  client->>cli: bench wait {id}
  cli->>job: poll
  cli-->>client: results
```

- Before writing the request, `bench run` checks the job (allowed owner, ref and path patterns)
  and that the machine accepts jobs (no maintenance, enough disk, queue not full).
- The request is a file in the requests directory. `bin/bench` starts a worker itself when it can
  write `~/.bench`; otherwise a launchd agent does (see [Sandboxed clients](#sandboxed-clients)).
  Only the worker holding `worker.lock` runs jobs, so there is never more than one benchmark.
- Only branches and tags of the repository itself are fetched. A commit that exists only in a fork
  cannot be checked out.
- Each run is `dotnet run -c Release` in a git worktree of the resolved commit, writing to
  `results/baseline/` and `results/target/` in the job directory.
- The baseline and the target run back to back in the same job. `compare.md` calls a benchmark
  `faster` or `slower` only when the confidence intervals of the two means do not overlap.
- `--disasm` adds `DOTNET_JitDisasm` to the benchmark processes and writes
  `results/{label}/jitdisasm.txt`.
- Each job records `env-revision`, the commit of this repository the machine was at, so a shift in
  numbers can be matched to a toolchain change.

## Job states

```mermaid
stateDiagram-v2
  direction LR
  [*] --> queued: bench run
  queued --> running
  queued --> canceled: cancel
  running --> succeeded
  running --> failed: error
  running --> canceled: cancel
  running --> timed_out: timeout
```

- A request file that the worker has not taken yet is already shown as `queued` by `bench status`
  and `bench list`. A request that fails validation in the worker ends as `failed`.
- `failed` covers a ref that is not pushed, a build or run error, no BenchmarkDotNet report, and a
  worker that died during the job (found by the next worker).
- Queued jobs wait while the machine is in maintenance. `cancel` on a running job kills its
  process tree.

## Sandboxed clients

Commands from a Claude Code session that reaches the machine through Remote Control are sandboxed:
they can read `~/.bench` but write only inside the folder the desktop app shares. Such a client can
neither write a job directory nor start a worker that could. So `bench` never needs it to: the
client only drops a request file, and a launchd agent starts the worker outside the sandbox.

```mermaid
flowchart LR
  subgraph sandbox["Sandboxed session"]
    cli["bin/bench"]
  end
  subgraph machine["Outside the sandbox"]
    worker["worker<br/>started by launchd"] -- "write" --> home[("~/.bench")]
  end
  cli -- "write" --> requests[("requests_dir<br/>in the shared folder")] -- "validate again" --> worker
  cli -. "read only" .-> home
```

A request is untrusted input. The worker copies only the fields a client may choose and applies
the same validation as `bench run` (allowed owner, ref and path patterns, timeout range), so a
request cannot do more than `bench run` can. Point `requests_dir` into the shared folder once; see
[From Claude](../README.md#from-claude).

## Keeping the machine up to date

The repository is the definition of the machine. GitHub Actions moves the SDK pins only after a
from-scratch test passes, and the machine applies whatever is on `main` without disturbing a
running benchmark.

```mermaid
flowchart TB
  subgraph actions["GitHub Actions, daily"]
    direction LR
    check["update-sdk:<br/>newer SDK?"] -- "yes" --> ci["ci: provision macOS<br/>and Linux from scratch"] -- "pass" --> commit["commit the pin<br/>to main"]
  end
  subgraph machine["Benchmark machine, daily 04:17"]
    direction LR
    fetch["env/update.sh:<br/>main moved?"] -- "yes" --> hold["maintenance on,<br/>wait for idle"] --> apply["SDKs, rebuild,<br/>verify"]
    apply -- "ok" --> done(["maintenance off"])
    apply -. "fails" .-> stay(["stay in maintenance,<br/>retry next run"])
  end
  actions -.-> machine
```

- `update-sdk` checks the .NET release metadata for the newest SDK of each pinned channel, and
  `ci` bootstraps `macos-15` and `ubuntu-24.04` with it and runs the end-to-end test.
- On the machine, "maintenance on" means new jobs are refused and queued ones are held. The
  update then fast-forwards the checkout, installs the SDKs if `env/mise.toml` changed, rebuilds
  `bench`, verifies (`bench doctor`, the declared SDKs, a dry benchmark on every runtime) and
  installs the worker agent. On success it records `env-revision` and starts queued jobs; on
  failure the maintenance file names the failing step.
- The toolchain is rebuilt from nothing when it changes, so the installed SDKs and runtimes are
  exactly the declared ones. Reverting a commit rolls the runtime back.
- If the running job does not finish within 6 hours, the update removes its maintenance file
  and tries again on the next run.
- A maintenance file written by a person (one whose first line does not start with `env-update:`)
  makes the update skip, and holds the queue until it is deleted.
- Not updated automatically: macOS itself and mise.

## State on disk

Everything `bench` keeps is under `$BENCH_HOME` (default `~/.bench`), except the requests directory
when `requests_dir` points elsewhere.

```text
~/.bench/
├── config                 optional settings, key=value per line
├── maintenance            present: no new jobs; first line is the reason
├── env-revision           commit of this repository applied to the machine
├── dotnet/                pinned SDKs and runtimes, first on PATH for bench
├── mise/                  mise data, kept apart from any personal mise setup
├── requests/              default requests_dir: {id}.json, {id}.cancel
├── jobs/{id}/
│   ├── job.json           request, state, resolved SHAs, env revision, error
│   ├── log.txt            build and run log
│   └── results/
│       ├── baseline/      BenchmarkDotNet artifacts of the baseline (with --baseline)
│       ├── target/        BenchmarkDotNet artifacts of the target
│       └── compare.md     comparison table (with --baseline)
├── repos/{owner}/{repo}.git   bare mirror: branches and tags only
├── work/{id}/             worktrees while a job runs, removed afterwards
├── worker.lock            held by the one running worker
├── worker.heartbeat       fresh while a worker is alive
├── worker.log, update.log, smoke.log
└── toolchain-stamp, update.lock, smoke/   bookkeeping of env/update.sh
```
