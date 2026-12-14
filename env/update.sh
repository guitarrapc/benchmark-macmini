#!/bin/bash
# Brings this machine to the state declared in the repository: pulls the repository,
# installs the toolchain pinned in env/mise.toml, rebuilds bench, and verifies the result.
#
# Benchmarks are never disturbed: the script stops bench from accepting jobs, waits for
# the running job to finish, and only then changes anything. When a step fails, bench
# stays in maintenance mode with the reason, and the next run tries again.
#
#   env/update.sh             pull, and apply if the repository changed
#   env/update.sh --force     apply even if nothing changed
#   env/update.sh --no-pull   apply the current checkout without touching git
#
# Written for the bash 3.2 that ships with macOS.

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
export BENCH_HOME="${BENCH_HOME:-$HOME/.bench}"
dotnet_root="$BENCH_HOME/dotnet"
maintenance="$BENCH_HOME/maintenance"
revision_file="$BENCH_HOME/env-revision"
toolchain_stamp="$BENCH_HOME/toolchain-stamp"
lock="$BENCH_HOME/update.lock"
marker="env-update:"
branch="${BENCH_UPDATE_BRANCH:-main}"
idle_wait_minutes="${BENCH_UPDATE_IDLE_WAIT_MINUTES:-360}"

PATH="$HOME/.local/bin:$PATH:/opt/homebrew/bin:/usr/local/bin"
export PATH DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

pull=1
force=0
stage=prepare
for arg in "$@"; do
  case "$arg" in
    --no-pull) pull=0 ;;
    --force)   force=1 ;;
    --apply)   stage=apply ;;   # internal: second stage, run from the updated checkout
    *) echo "update: unknown option: $arg" >&2; exit 2 ;;
  esac
done

log() { echo "[update] $(date -u +%Y-%m-%dT%H:%M:%SZ) $*"; }
die() { log "error: $*"; exit 1; }

revision() { git -C "$root" rev-parse HEAD; }

# --- prepare: decide whether to update, stop bench, pull ---------------------

acquire_lock() {
  mkdir -p "$BENCH_HOME"
  if ! mkdir "$lock" 2>/dev/null; then
    local pid=""
    [ -f "$lock/pid" ] && pid="$(cat "$lock/pid")"
    if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then
      log "another update is running (pid $pid)"; exit 0
    fi
    rm -rf "$lock"; mkdir "$lock"
  fi
  echo $$ > "$lock/pid"
}

wait_idle() {
  # Without a built bench nothing can be running.
  [ -f "$root/artifacts/bench/bench.dll" ] || return 0
  local waited=0 state
  while :; do
    state="$("$root/bin/bench" status 2>/dev/null | awk '/^state:/ { print $2 }')"
    [ "$state" = "idle" ] && return 0
    if [ "$waited" -ge $(( idle_wait_minutes * 60 )) ]; then return 1; fi
    [ $(( waited % 600 )) -eq 0 ] && log "bench is ${state:-unknown}; waiting for it to become idle"
    sleep 30
    waited=$(( waited + 30 ))
  done
}

prepare() {
  acquire_lock
  trap 'rm -rf "$lock"' EXIT

  # A maintenance file that this script did not write was put there by a person.
  if [ -f "$maintenance" ] && ! head -n 1 "$maintenance" | grep -q "^$marker"; then
    log "manual maintenance mode is on; skipping"; exit 0
  fi

  local target
  if [ "$pull" -eq 1 ]; then
    [ "$(git -C "$root" rev-parse --abbrev-ref HEAD)" = "$branch" ] ||
      die "checkout is not on '$branch'; switch branches or pass --no-pull"
    [ -z "$(git -C "$root" status --porcelain --untracked-files=no)" ] ||
      die "checkout has local changes; commit or discard them, or pass --no-pull"
    git -C "$root" fetch --quiet origin "$branch"
    target="$(git -C "$root" rev-parse FETCH_HEAD)"
  else
    target="$(revision)"
  fi

  local applied=""
  [ -f "$revision_file" ] && applied="$(cat "$revision_file")"
  if [ "$force" -eq 0 ] && [ "$applied" = "$target" ] && [ ! -f "$maintenance" ]; then
    log "up to date ($target)"; exit 0
  fi

  log "updating ${applied:-<nothing>} -> $target"
  echo "$marker updating to $target (started $(date -u +%Y-%m-%dT%H:%M:%SZ))" > "$maintenance"
  if ! wait_idle; then
    rm -f "$maintenance"
    die "bench did not become idle within $idle_wait_minutes minutes; will retry on the next run"
  fi

  if [ "$pull" -eq 1 ]; then
    git -C "$root" merge --quiet --ff-only FETCH_HEAD
  fi

  # Continue with the script from the updated checkout. exec keeps the pid, so the
  # lock stays ours.
  trap - EXIT
  BENCH_UPDATE_LOCKED=1 exec "$root/env/update.sh" --apply
}

# --- apply: install, build, verify -------------------------------------------

step="start"

on_exit() {
  local rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "$marker failed at '$step' for $(revision) on $(date -u +%Y-%m-%dT%H:%M:%SZ); see $BENCH_HOME/update.log" > "$maintenance"
    log "FAILED at '$step'; bench stays in maintenance mode"
  fi
  rm -rf "$lock"
  exit "$rc"
}

run_mise() {
  # mise is only the installer: state is kept apart from any personal mise setup, and
  # the SDKs go to a root that bin/bench puts first on PATH. One job at a time: parallel
  # SDK installs race on the shared dotnet-install script and fail with "Permission denied".
  ( cd "$root/env" && env -u DOTNET_ROOT \
      MISE_DATA_DIR="$BENCH_HOME/mise/data" MISE_STATE_DIR="$BENCH_HOME/mise/state" \
      MISE_CACHE_DIR="$BENCH_HOME/mise/cache" MISE_CONFIG_DIR="$BENCH_HOME/mise/config" \
      MISE_DOTNET_ROOT="$dotnet_root" MISE_TRUSTED_CONFIG_PATHS="$root/env" MISE_YES=1 \
      MISE_JOBS=1 \
      mise "$@" )
}

declared_sdks() {
  sed -n -e 's/^[[:space:]]*"\([0-9][0-9.]*\)".*/\1/p' "$root/env/mise.toml"
}

install_toolchain() {
  command -v mise >/dev/null 2>&1 || die "mise not found; run env/bootstrap.sh"
  local wanted; wanted="$(cksum < "$root/env/mise.toml")"
  if [ -x "$dotnet_root/dotnet" ] && [ -f "$toolchain_stamp" ] && [ "$(cat "$toolchain_stamp")" = "$wanted" ]; then
    log "toolchain unchanged"; return 0
  fi
  # Rebuild from nothing so that the installed SDKs and runtimes are exactly the declared
  # ones: an in-place upgrade would leave older runtimes behind, and a downgrade would
  # leave newer ones that .NET then prefers.
  log "installing toolchain: $(declared_sdks | tr '\n' ' ')"
  rm -rf "$dotnet_root" "$BENCH_HOME/mise" "$toolchain_stamp"
  run_mise install
  echo "$wanted" > "$toolchain_stamp"
}

verify() {
  export PATH="$dotnet_root:$PATH" DOTNET_ROOT="$dotnet_root"
  local sdk installed
  installed="$(dotnet --list-sdks)"
  for sdk in $(declared_sdks); do
    echo "$installed" | grep -q "^$sdk " || die "SDK $sdk is declared but not installed"
  done
  "$root/bin/bench" doctor

  # One dry benchmark per runtime proves the whole chain: restore, build, launch, report.
  local out="$BENCH_HOME/smoke"
  rm -rf "$out"
  ( cd "$root/env/smoke" && dotnet run -c Release -f net11.0 -- \
      --filter '*' --job dry --runtimes net10.0 net11.0 --exporters github --artifacts "$out" ) > "$BENCH_HOME/smoke.log" 2>&1 ||
    { tail -n 30 "$BENCH_HOME/smoke.log"; die "smoke benchmark failed; full log: $BENCH_HOME/smoke.log"; }
  [ -n "$(find "$out" -name '*-report-github.md' 2>/dev/null | head -n 1)" ] ||
    die "smoke benchmark produced no report; see $BENCH_HOME/smoke.log"
}

# The worker agent lets clients that cannot start a worker themselves (a sandboxed Claude
# session may only drop a request file) get their jobs run: launchd starts the worker,
# outside any sandbox, whenever the requests directory changes.
install_worker_agent() {
  [ "$(uname -s)" = "Darwin" ] || return 0
  [ "${BENCH_NO_AGENTS:-}" = "1" ] && return 0
  local label="com.github.guitarrapc.bench-worker"
  local plist="$HOME/Library/LaunchAgents/$label.plist"
  local domain; domain="gui/$(id -u)"
  local requests; requests="$("$root/bin/bench" requests-dir)"
  mkdir -p "$requests" "$(dirname "$plist")"
  cat > "$plist.new" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>$label</string>
  <key>ProgramArguments</key>
  <array>
    <string>$root/bin/bench</string>
    <string>worker</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>BENCH_HOME</key>
    <string>$BENCH_HOME</string>
    <key>PATH</key>
    <string>/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin</string>
  </dict>
  <key>WatchPaths</key>
  <array>
    <string>$requests</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>StartInterval</key>
  <integer>60</integer>
  <key>ProcessType</key>
  <string>Interactive</string>
  <key>StandardOutPath</key>
  <string>$BENCH_HOME/worker.log</string>
  <key>StandardErrorPath</key>
  <string>$BENCH_HOME/worker.log</string>
</dict>
</plist>
PLIST
  if [ -f "$plist" ] && cmp -s "$plist.new" "$plist" && launchctl print "$domain/$label" >/dev/null 2>&1; then
    rm -f "$plist.new"
    return 0
  fi
  mv "$plist.new" "$plist"
  launchctl bootout "$domain/$label" 2>/dev/null || true
  launchctl bootstrap "$domain" "$plist"
  log "worker agent installed; watching $requests"
}

apply() {
  [ "${BENCH_UPDATE_LOCKED:-}" = "1" ] || die "--apply is internal; run env/update.sh without it"
  trap on_exit EXIT

  step="install toolchain";    install_toolchain
  step="build bench";          "$root/install.sh"
  step="verify";               verify
  step="install worker agent"; install_worker_agent

  step="finish"
  revision > "$revision_file"
  rm -f "$maintenance"
  "$root/bin/bench" kick   # jobs that were queued during the update
  log "done: $(revision); SDKs $(declared_sdks | tr '\n' ' ')"
}

case "$stage" in
  prepare) prepare ;;
  apply)   apply ;;
esac
