#!/bin/bash
# End-to-end test of bench against a throwaway local git repository.
# Uses its own BENCH_HOME for jobs, and the dotnet that bin/bench would use.
#
#   tests/e2e.sh

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
bench="$root/bin/bench"
real_home="${BENCH_HOME:-$HOME/.bench}"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

# Keep using the managed toolchain while jobs go to a scratch BENCH_HOME.
if [ -x "$real_home/dotnet/dotnet" ]; then
  export PATH="$real_home/dotnet:$PATH" DOTNET_ROOT="$real_home/dotnet"
fi
export BENCH_HOME="$tmp/home"

fail() { echo "e2e: FAIL: $*" >&2; exit 1; }
field() { "$bench" result "$1" | awk -v key="$2:" '$1 == key { print $2 }'; }

echo "e2e: create a repository with branches main and change"
mkdir -p "$tmp/remotes/guitarrapc" "$tmp/src" "$BENCH_HOME"
cp -R "$root/tests/fixture/." "$tmp/src/"
(
  cd "$tmp/src"
  printf 'bin/\nobj/\n' > .gitignore
  git init -q -b main .
  git add -A
  git -c user.name=e2e -c user.email=e2e@example.com commit -q -m base
  git checkout -q -b change
  echo "// change" >> Bm/Program.cs
  git -c user.name=e2e -c user.email=e2e@example.com commit -q -am change
  git clone -q --bare . "$tmp/remotes/guitarrapc/sample.git"
)
printf 'git_base=file://%s/remotes\ntimeout_minutes=20\n' "$tmp" > "$BENCH_HOME/config"

"$bench" doctor
"$bench" status | grep -q '^state:     idle' || fail "not idle at start"
"$bench" status | grep -q '^accepting: yes' || fail "not accepting at start"

echo "e2e: validation"
if "$bench" run evil/repo main 2>/dev/null; then fail "foreign owner accepted"; fi

echo "e2e: baseline comparison, a queued job, and a ref that does not exist"
first="$("$bench" run guitarrapc/sample change --baseline main --disasm 'SumBench:Sum' -- --job dry)"
sleep 1
second="$("$bench" run guitarrapc/sample main --filter '*Linq*' -- --job dry)"
sleep 1
missing="$("$bench" run guitarrapc/sample no-such-branch)"
"$bench" cancel "$second"

"$bench" wait "$first" > "$tmp/first.txt" || { cat "$tmp/first.txt"; "$bench" log "$first" | tail -n 40; fail "first job failed"; }
grep -q '^## Comparison' "$tmp/first.txt" || fail "no comparison table"
grep -q 'SumBench.Sum' "$tmp/first.txt" || fail "comparison misses SumBench.Sum"
grep -q 'Assembly listing for method SumBench:Sum' "$BENCH_HOME/jobs/$first/results/target/jitdisasm.txt" || fail "no disassembly"

"$bench" wait "$second" > /dev/null 2>&1 && fail "canceled job reported success"
[ "$(field "$second" state)" = "canceled" ] || fail "second job is $(field "$second" state), expected canceled"
"$bench" wait "$missing" > /dev/null 2>&1 && fail "missing ref reported success"
[ "$(field "$missing" state)" = "failed" ] || fail "missing-ref job is $(field "$missing" state), expected failed"

echo "e2e: cancel a running job"
running="$("$bench" run guitarrapc/sample main)"
for _ in $(seq 1 120); do
  [ "$(field "$running" state)" = "running" ] && grep -q 'BenchmarkDotNet' "$BENCH_HOME/jobs/$running/log.txt" 2>/dev/null && break
  sleep 1
done
"$bench" cancel "$running"
"$bench" wait "$running" > /dev/null 2>&1 && fail "canceled running job reported success"
[ "$(field "$running" state)" = "canceled" ] || fail "running job is $(field "$running" state), expected canceled"

sleep 2
"$bench" status | grep -q '^state:     idle' || fail "not idle at the end"
[ -z "$(ls -A "$BENCH_HOME/work")" ] || fail "work directory not cleaned"

"$bench" list
echo "e2e: OK"
