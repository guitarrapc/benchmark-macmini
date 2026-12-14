# benchmark-macmini

`bench` is a small job runner that turns a dedicated machine (a Mac mini here) into a place
to throw [BenchmarkDotNet](https://benchmarkdotnet.org/) runs at, from a shell, over SSH, or
from a coding agent.

- **Serial**: one worker per machine, so benchmarks never run concurrently.
- **Detached**: a job keeps running after the caller disconnects; fetch the result later.
- **Stateful**: `bench status` says whether the machine is idle, what is running, and whether
  it accepts jobs.
- **A/B in one job**: `--baseline` runs both refs back to back and prints a comparison.
- **Any repository**: jobs name a GitHub repository and ref; nothing is registered per repository.
- **Works from a sandbox**: a client only drops a request file; the worker validates it and
  runs outside the client's sandbox.

It is a .NET 11 console app. `env/` holds the definition of the machine it runs on: the
pinned .NET SDKs and the script that keeps the machine in sync with this repository.

## Architecture

Clients only talk to `bin/bench` on the benchmark machine. It writes a request, a single worker
runs the job against a pushed commit fetched from GitHub, and the results stay on the machine. The
toolchain is declared in this repository and applied to the machine every day.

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

[docs/architecture.md](docs/architecture.md) has more diagrams: how a job runs, job states,
sandboxed clients, the daily update, and the state kept on disk.

## Setup on the benchmark machine

Needs git and curl (macOS: `xcode-select --install`). Everything else is installed for you.

```sh
git clone https://github.com/guitarrapc/benchmark-macmini ~/benchmark-macmini
cd ~/benchmark-macmini
env/bootstrap.sh          # mise, pinned .NET SDKs, bench, smoke benchmark, daily update schedule
env/macos-settings.sh     # once, uses sudo: no sleep, no Spotlight, no automatic macOS updates
bin/bench status
```

Optionally put it on `PATH`: `ln -s ~/benchmark-macmini/bin/bench /usr/local/bin/bench`.

Private repositories are fetched with the machine's own git credentials
(for example `gh auth login && gh auth setup-git` with a read-only token).

## How the machine stays up to date

The repository is the definition of the machine, and every change to the machine is a commit.

- `env/mise.toml` pins the exact .NET SDK versions. [mise](https://mise.jdx.dev/) installs
  them (official Microsoft builds) into `~/.bench/dotnet`, which `bench` puts first on `PATH`.
- The `update-sdk` workflow checks Microsoft's release metadata every day. When a channel
  has a newer SDK, it provisions a macOS and a Linux runner from scratch with it, runs the
  end-to-end test, and only then commits the new version to `main`. Each pin stays on its
  own channel; a new .NET major is added by hand.
- Every day at 04:17 a launchd agent runs `env/update.sh` on the machine. If `main` moved, it
  1. puts `bench` into maintenance mode, so new jobs are refused with the reason,
  2. waits for the running job to finish,
  3. pulls, reinstalls the toolchain if `env/mise.toml` changed, and rebuilds `bench`,
  4. verifies: `bench doctor`, the declared SDKs, and a dry benchmark on every runtime,
  5. leaves maintenance mode.

  If a step fails, `bench` stays in maintenance mode with the failing step as the reason,
  and the next run tries again. The log is `~/.bench/update.log`.
- When the toolchain changes it is rebuilt from nothing, so the installed SDKs and runtimes
  are exactly the declared ones. Reverting a commit really rolls the runtime back.
- Each job records the commit the machine was at (`env:` in `bench result` and
  `bench status`), so a shift in numbers can be matched to an environment change in `git log`.

Useful commands:

```sh
env/update.sh             # update now if main moved
env/update.sh --force     # re-apply even if nothing changed
env/update.sh --no-pull   # apply the current checkout (testing a branch)
tests/e2e.sh              # end-to-end test of bench against a throwaway repository
```

Not updated automatically: macOS itself (do it by hand, numbers can shift) and mise.

## Usage

```sh
bench status
bench run guitarrapc/Foo my-branch --baseline main --filter '*Parser*'
bench wait <id>            # blocks, then prints the result
bench result <id>
bench log <id> -f
bench cancel <id>
bench list
```

`bench run` prints a job id and returns immediately; add `--wait` to block.

| Option | Meaning |
|---|---|
| `--project <path>` | Benchmark `.csproj` relative to the repository root. Default: the only project referencing BenchmarkDotNet. |
| `--filter <glob>` | BenchmarkDotNet `--filter`. Default `*`. |
| `--baseline <ref>` | Also run this ref in the same job and write a comparison table. |
| `--disasm <pattern>` | Dump JIT assembly of matching methods (`DOTNET_JitDisasm`), e.g. `'MyType:MyMethod'`. Works on arm64. |
| `--timeout <minutes>` | Kill the job after this long. Default 60. |
| `-- <args>` | Passed to BenchmarkDotNet verbatim, e.g. `-- --job short`. |

Exit codes: `0` ok, `1` job failed, `2` usage error, `3` job not finished, `4` not accepting jobs.

### Requirements for the benchmarked repository

- The ref must be **pushed**: a branch, a tag, or a commit reachable from one. Commits that
  exist only in a fork are rejected.
- The benchmark project must pass `args` through:
  `BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);`
- Its BenchmarkDotNet version must support the target framework (.NET 11 needs 0.16+).

### Comparison verdicts

With `--baseline`, a benchmark is reported `faster` or `slower` only when the confidence
intervals of the two means do not overlap; otherwise it is `same`.

## From other machines

```sh
ssh mac-mini '~/benchmark-macmini/bin/bench run guitarrapc/Foo my-branch --wait'
```

## From Claude

`.claude/skills/bench/SKILL.md` teaches Claude Code the workflow (status, push, submit with
a SHA, wait, report). It loads automatically in sessions opened in this repository. To use it
from other repositories, install it for your user:

```sh
mkdir -p ~/.claude/skills && ln -s ~/benchmark-macmini/.claude/skills/bench ~/.claude/skills/bench
```

A cloud session reaches the machine through Remote Control: the Claude desktop app on the
Mac mini shares a folder (for example `~/claude`), and the session runs commands there.
Those commands are sandboxed: they can read `~/.bench` but write only inside the shared
folder. So point the requests directory into the shared folder, once:

```sh
echo "requests_dir=$HOME/claude/bench-requests" >> ~/.bench/config
env/update.sh --force      # reinstalls the worker agent so it watches that directory
```

After that `~/benchmark-macmini/bin/bench run ...` works from the session: it writes
`<id>.json` into the requests directory, and a launchd agent starts the worker, outside
the sandbox, as soon as the directory changes. The worker copies only the fields a client
may choose and validates them again, so a request cannot do more than `bench run` can.

## Configuration

State lives in `$BENCH_HOME` (default `~/.bench`): `jobs/<id>/` holds `job.json`, `log.txt`
and `results/`; `repos/` caches fetched repositories. Only the worker writes there.
Clients ask through files in the requests directory: `<id>.json` for a job, `<id>.cancel`
to cancel one.

`~/.bench/config` is optional, `key=value` per line:

| Key | Default | Meaning |
|---|---|---|
| `allowed_owners` | `guitarrapc` | Comma-separated GitHub owners whose repositories may run. |
| `git_base` | `https://github.com` | Base URL repositories are fetched from. |
| `requests_dir` | `~/.bench/requests` | Where clients drop requests. Put it inside the shared folder for sandboxed clients. |
| `timeout_minutes` | `60` | Default job timeout. |
| `min_free_gb` | `5` | Refuse jobs below this much free disk. |
| `max_queue` | `20` | Refuse jobs when this many are queued. |

Create `~/.bench/maintenance` (its first line is shown as the reason) to stop accepting
jobs and to hold the queued ones; delete it to resume (queued jobs start within a minute). While it exists, the daily update is skipped too. `bench prune [days]` deletes finished jobs older than N days.

## Keeping results stable

- Use the machine for nothing else, and disable sleep (`sudo pmset -a sleep 0`), Spotlight
  indexing, automatic updates and Time Machine.
- Compare with `--baseline` rather than against numbers from an earlier job.
- Read memory from the `memory:` line of `bench status` and `bench result`, which counts
  what the OS can reclaim at once. The "Available" figure in a BenchmarkDotNet header on
  macOS counts only unused pages and looks tiny on a healthy machine.
- A job runs code from the repository with the permissions of the user running `bench`. Use a
  dedicated non-admin account, keep no other secrets on the machine, and keep
  `allowed_owners` to accounts you control.
