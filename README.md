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

It is a .NET 11 console app. The machine needs the .NET 11 SDK and git, nothing else.

## Setup on the benchmark machine

```sh
git clone https://github.com/guitarrapc/benchmark-macmini ~/benchmark-macmini
cd ~/benchmark-macmini
./install.sh          # dotnet publish into ./artifacts/bench
bin/bench doctor
```

Optionally put it on `PATH`: `ln -s ~/benchmark-macmini/bin/bench /usr/local/bin/bench`.
To update: `git pull && ./install.sh`.

Private repositories are fetched with the machine's own git credentials
(for example `gh auth login && gh auth setup-git` with a read-only token).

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

A cloud session reaches the machine by attaching to this folder through Remote Control
(Claude desktop app on the Mac mini, or `claude remote-control` in `~/benchmark-macmini`).

## Configuration

State lives in `$BENCH_HOME` (default `~/.bench`): `jobs/<id>/` holds `job.json`, `log.txt`
and `results/`; `repos/` caches fetched repositories.

`~/.bench/config` is optional, `key=value` per line:

| Key | Default | Meaning |
|---|---|---|
| `allowed_owners` | `guitarrapc` | Comma-separated GitHub owners whose repositories may run. |
| `git_base` | `https://github.com` | Base URL repositories are fetched from. |
| `timeout_minutes` | `60` | Default job timeout. |
| `min_free_gb` | `5` | Refuse jobs below this much free disk. |
| `max_queue` | `20` | Refuse jobs when this many are queued. |

Create `~/.bench/maintenance` (its first line is shown as the reason) to stop accepting
jobs; delete it to resume. `bench prune [days]` deletes finished jobs older than N days.

## Keeping results stable

- Use the machine for nothing else, and disable sleep (`sudo pmset -a sleep 0`), Spotlight
  indexing, automatic updates and Time Machine.
- Compare with `--baseline` rather than against numbers from an earlier job.
- A job runs code from the repository with the permissions of the user running `bench`. Use a
  dedicated non-admin account, keep no other secrets on the machine, and keep
  `allowed_owners` to accounts you control.
