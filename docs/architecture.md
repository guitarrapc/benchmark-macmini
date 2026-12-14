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
flowchart TB
  subgraph clients["Clients"]
    direction LR
    shell["Shell on the machine"]
    ssh["Another machine<br/>over ssh"]
    claude["Claude Code session<br/>via Remote Control (sandboxed)"]
  end

  subgraph machine["Benchmark machine: Mac mini, dedicated non-admin user"]
    cli["bin/bench<br/>(CLI)"]
    requests[("requests dir<br/>{id}.json, {id}.cancel")]
    workerAgent["launchd<br/>bench-worker agent"]
    worker["bench worker<br/>one per machine"]
    home[("~/.bench<br/>jobs, repos, dotnet")]
    updateAgent["launchd bench-update agent<br/>env/update.sh, daily 04:17"]
  end

  subgraph github["GitHub"]
    targets["Benchmarked repositories<br/>(allowed_owners only)"]
    self["benchmark-macmini<br/>main branch"]
    actions["Actions<br/>update-sdk + ci"]
  end
  metadata["Microsoft .NET<br/>release metadata"]

  clients -- "bench run / status / wait / result" --> cli
  cli -- "write request" --> requests
  cli -. "read status and results" .-> home
  requests -- "change" --> workerAgent -- "start" --> worker
  requests -- "take and validate again" --> worker
  worker -- "git fetch branches and tags" --> targets
  worker -- "dotnet run BenchmarkDotNet,<br/>write log and results" --> home
  actions -- "newest SDK per channel" --> metadata
  actions -- "commit verified SDK pin" --> self
  updateAgent -- "git pull" --> self
  updateAgent -- "install SDKs, rebuild bench, verify" --> home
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
  autonumber
  actor client as Client
  participant cli as bin/bench
  participant req as requests dir
  participant agent as launchd bench-worker
  participant worker as bench worker
  participant repo as GitHub repository
  participant job as ~/.bench/jobs/{id}

  client->>cli: bench run owner/repo SHA --baseline main
  cli->>cli: validate owner, refs, project path<br/>check maintenance, disk, queue
  cli->>req: write {id}.json
  cli-->>client: job id
  alt client can write ~/.bench
    cli->>worker: start worker
  else sandboxed client
    req-)agent: directory changed
    agent->>worker: start worker outside the sandbox
  end
  worker->>worker: take worker.lock, or exit if another worker has it
  worker->>req: take {id}.json, copy allowed fields, validate again
  worker->>job: job.json (queued, then running)
  worker->>repo: git fetch branches and tags into repos/owner/repo.git
  worker->>worker: resolve ref to a SHA reachable from a branch or tag
  opt with --baseline
    worker->>worker: worktree of baseline, dotnet run -c Release
  end
  worker->>worker: worktree of target, dotnet run -c Release
  worker->>job: results/baseline, results/target, compare.md, log.txt
  client->>cli: bench wait {id}
  cli->>job: poll job.json until finished
  cli-->>client: comparison table and BenchmarkDotNet reports
```

- Only branches and tags of the repository itself are fetched. A commit that exists only in a fork
  cannot be checked out.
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
  state "request file" as request
  [*] --> request: bench run
  request --> queued: worker takes it
  request --> failed: request rejected
  queued --> running: worker picks the oldest<br/>(not while in maintenance)
  queued --> canceled: bench cancel
  running --> succeeded
  running --> failed: build or run error, ref not pushed,<br/>no report, worker died
  running --> canceled: bench cancel<br/>(process tree killed)
  running --> timed_out: --timeout reached
  succeeded --> [*]
  failed --> [*]
  canceled --> [*]
  timed_out --> [*]
```

A request file that the worker has not taken yet is already shown as `queued` by `bench status` and
`bench list`.

## Sandboxed clients

Commands from a Claude Code session that reaches the machine through Remote Control are sandboxed:
they can read `~/.bench` but write only inside the folder the desktop app shares. Such a client can
neither write a job directory nor start a worker that could. So `bench` never needs it to: the
client only drops a request file, and a launchd agent starts the worker outside the sandbox.

```mermaid
flowchart LR
  subgraph sandbox["Sandboxed session commands"]
    cli["bin/bench<br/>run / cancel / status / wait"]
  end
  subgraph shared["Shared folder"]
    requests[("requests_dir<br/>{id}.json, {id}.cancel")]
  end
  subgraph machine["Outside the sandbox: benchmark user"]
    agent["launchd<br/>bench-worker agent"]
    worker["bench worker"]
    home[("~/.bench<br/>written only by the worker")]
  end

  cli -- "write" --> requests
  cli -. "read only" .-> home
  requests -- "change" --> agent -- "start" --> worker
  requests -- "copy allowed fields,<br/>validate again" --> worker
  worker -- "write" --> home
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
  subgraph actions["GitHub Actions: update-sdk, daily"]
    direction LR
    check["Newest SDK of each pinned channel<br/>from .NET release metadata"]
    verify["ci: bootstrap macos-15 and ubuntu-24.04<br/>from scratch, end-to-end test"]
    commit["Commit env/mise.toml<br/>to main"]
    check -- "newer SDK" --> verify -- "passed" --> commit
  end

  subgraph machine["Benchmark machine: env/update.sh from launchd, daily 04:17"]
    fetch["git fetch main"]
    skip(["Up to date: nothing to do"])
    hold["Maintenance on: new jobs refused, queue held<br/>Wait for the running job, then fast-forward"]
    subgraph apply["Apply"]
      direction LR
      toolchain["Toolchain: if env/mise.toml changed,<br/>rebuild ~/.bench/dotnet from nothing"]
      build["Rebuild bench"]
      smoke["Verify: bench doctor, SDKs,<br/>dry benchmark on every runtime"]
      install["Install the<br/>worker agent"]
      toolchain --> build --> smoke --> install
    end
    done(["Record env-revision, maintenance off,<br/>start queued jobs"])
    failed(["Maintenance stays on with the failing step<br/>as the reason; the next run retries"])

    fetch -- "main moved" --> hold --> apply
    fetch -- "no change" --> skip
    apply -- "all steps passed" --> done
    apply -. "a step fails" .-> failed
  end

  actions -. "new commit on main" .-> fetch
```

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
