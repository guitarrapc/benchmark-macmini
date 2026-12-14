#!/bin/bash
# macOS only: proves that a request file alone gets a job run. Installs the worker agent
# with env/update.sh, submits as a client that may not start a worker, and waits for
# launchd to do it. Removes the agent afterwards.

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
bench="$root/bin/bench"
label="com.github.guitarrapc.bench-worker"
domain="gui/$(id -u)"
plist="$HOME/Library/LaunchAgents/$label.plist"

fail() { echo "launchd: FAIL: $*" >&2; tail -n 20 "${BENCH_HOME:-$HOME/.bench}/worker.log" 2>/dev/null || true; exit 1; }
cleanup() { launchctl bootout "$domain/$label" 2>/dev/null || true; rm -f "$plist"; }
trap cleanup EXIT

BENCH_NO_AGENTS=0 "$root/env/update.sh" --no-pull --force
launchctl print "$domain/$label" > /dev/null || fail "worker agent is not loaded"

# The ref does not exist, so the job ends as failed; reaching any final state shows that
# launchd started a worker that took the request.
id="$(BENCH_NO_SPAWN=1 "$bench" run guitarrapc/benchmark-macmini no-such-ref-launchd-test)"
echo "launchd: submitted $id as a request file"
for _ in $(seq 1 90); do
  state="$("$bench" result "$id" | awk '$1 == "state:" { print $2 }' || true)"
  case "$state" in succeeded|failed|canceled|timed_out) break ;; esac
  sleep 1
done
[ "$state" = "failed" ] || fail "job is '$state' after 90s; launchd did not run the worker"
[ -f "${BENCH_HOME:-$HOME/.bench}/jobs/$id/job.json" ] || fail "no job directory"
echo "launchd: OK (job $id reached '$state' through the agent)"
