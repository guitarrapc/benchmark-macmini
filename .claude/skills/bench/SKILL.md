---
name: bench
description: Run BenchmarkDotNet benchmarks on the dedicated benchmark machine (Mac mini) with the `bench` job runner, and report the results. Use when the user asks to benchmark a C#/.NET change, compare performance against a baseline branch, get JIT assembly for a method, or check whether the benchmark machine is busy.
---

# bench

`bench` queues BenchmarkDotNet jobs on a dedicated machine and runs them strictly one at a
time. A job checks out a **pushed** commit of a GitHub repository, runs its benchmark
project, and keeps the result on the machine. Jobs outlive the session that submitted them.

## Where to run it

`bench` must run **on the benchmark machine**, never in a cloud container or on a laptop:
numbers from anywhere else are not comparable.

- Session attached to the benchmark machine (Remote Control): run the command on that
  machine. Commands there are sandboxed, and `bench` is built for that: `run` and `cancel`
  only drop a request file, and the machine's own worker picks it up within seconds
  (a job shown as `queued` for up to a minute is normal). Do not try to start the worker,
  write under `~/.bench`, or edit its config from the session.
- Otherwise over SSH: `ssh "$BENCH_SSH_HOST" '~/benchmark-macmini/bin/bench status'`.
- If neither is available, say so and stop. Do not run the benchmark locally as a substitute.

The binary is `~/benchmark-macmini/bin/bench` unless `bench` is on `PATH`.

## Steps

1. **Check the machine**: `bench status`. If `accepting: no (...)`, report the reason and
   stop. If a job is running, submitting is still fine: the new job queues behind it.
2. **Make sure the code is pushed.** `bench` only runs commits reachable from a branch or
   tag of the repository on GitHub. Uncommitted or unpushed work is invisible to it: commit
   and push first (ask the user if pushing was not already part of the task).
3. **Submit**, using the full commit SHA so the result is tied to exact code:

   ```
   bench run <owner/repo> <sha> [--baseline main] [--filter '*Parser*'] [--project path/to/Benchmarks.csproj]
   ```

   - `--baseline <ref>`: runs the baseline and the target back to back in the same job and
     prints a comparison table. Use it whenever the question is "did this get faster/slower";
     comparing against numbers from an older job is not reliable.
   - `--filter`: BenchmarkDotNet glob. Narrow it to what the change touches; a full suite can
     take a long time and blocks the queue.
   - `--project`: only needed when the repository has several BenchmarkDotNet projects.
   - `--disasm '<Type>:<Method>'`: writes JIT assembly of matching methods to
     `results/<label>/jitdisasm.txt` (works on arm64 too).
   - `--timeout <minutes>`: default 60.
   - After `--`, arguments go to BenchmarkDotNet verbatim (for example `-- --job short`
     for a quick, noisier run).

   The command prints the job id and returns immediately.
4. **Wait**: `bench wait <id> --max 540`. Exit code 3 means it is still running: call it
   again. Benchmarks commonly take many minutes; run the wait in the background if possible.
5. **Report** from the output of `bench wait` / `bench result <id>`:
   - With a baseline, lead with the comparison table. `faster`/`slower` means the confidence
     intervals do not overlap; `same` means the difference is within noise, so do not
     present a ratio like 1.03 as an improvement.
   - Always state the machine architecture and runtime from the report header (arm64 Apple
     Silicon results do not transfer to x86, especially for SIMD code).
   - Mention allocation changes as well as time.
   - Judge memory from the `memory:` line of the result (`82% free of 16 GB when the job
     started`), not from "Available" in the BenchmarkDotNet header: on macOS that header
     counts only entirely unused pages and is small even on an idle machine. Only a
     `memory:` line marked `(low)` is worth raising.

## Other commands

- `bench result <id>`: result again later. Raw artifacts (full JSON, markdown, disassembly)
  are in the `artifacts:` directory it prints.
- `bench log <id> [-f]`: full build and run log; read it when a job fails.
- `bench cancel <id>`: cancel a queued or running job.
- `bench list [n]`: recent jobs.

Exit codes: 0 ok, 1 job failed, 2 usage error, 3 job not finished, 4 not accepting jobs.

## Common failures

- `ref ... is not a branch, tag or commit reachable from a branch`: the commit is not pushed.
- `no BenchmarkDotNet report produced`: the filter matched nothing, or the project's `Main`
  does not pass `args` to `BenchmarkSwitcher`.
- `owner ... is not allowed`: the repository owner is not in `allowed_owners` in
  `~/.bench/config` on the benchmark machine. That is the machine owner's decision; do not edit it.
- A `NotImplementedException: GetRuntimeVersion` from BenchmarkDotNet means the project's
  BenchmarkDotNet version does not know the target framework yet (for example .NET 11 needs
  0.16 or later).
