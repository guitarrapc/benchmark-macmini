#!/bin/bash
# First-time setup of a benchmark machine. Safe to run again.
#
#   env/bootstrap.sh                 install mise, apply the environment, schedule daily updates
#   env/bootstrap.sh --no-schedule   same, without any launchd agent (CI, Linux)
#
# Needs git and curl. Nothing here uses sudo; machine-wide settings are in
# env/macos-settings.sh.

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
export BENCH_HOME="${BENCH_HOME:-$HOME/.bench}"
label="com.github.guitarrapc.bench-update"

schedule=1
for arg in "$@"; do
  case "$arg" in
    --no-schedule) schedule=0 ;;
    *) echo "bootstrap: unknown option: $arg" >&2; exit 2 ;;
  esac
done

command -v git >/dev/null 2>&1 || { echo "bootstrap: git not found (macOS: xcode-select --install)" >&2; exit 1; }

PATH="$HOME/.local/bin:$PATH"
if ! command -v mise >/dev/null 2>&1; then
  echo "bootstrap: installing mise into ~/.local/bin"
  curl -fsSL https://mise.run | sh
fi

if [ "$schedule" -eq 0 ]; then export BENCH_NO_AGENTS=1; fi
"$root/env/update.sh" --no-pull --force

if [ "$schedule" -eq 1 ] && [ "$(uname -s)" = "Darwin" ]; then
  plist="$HOME/Library/LaunchAgents/$label.plist"
  mkdir -p "$(dirname "$plist")"
  cat > "$plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>$label</string>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/bash</string>
    <string>$root/env/update.sh</string>
  </array>
  <key>EnvironmentVariables</key>
  <dict>
    <key>BENCH_HOME</key>
    <string>$BENCH_HOME</string>
    <key>PATH</key>
    <string>$HOME/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin</string>
  </dict>
  <key>StartCalendarInterval</key>
  <dict>
    <key>Hour</key>
    <integer>4</integer>
    <key>Minute</key>
    <integer>17</integer>
  </dict>
  <key>StandardOutPath</key>
  <string>$BENCH_HOME/update.log</string>
  <key>StandardErrorPath</key>
  <string>$BENCH_HOME/update.log</string>
</dict>
</plist>
EOF
  launchctl bootout "gui/$(id -u)/$label" 2>/dev/null || true
  launchctl bootstrap "gui/$(id -u)" "$plist"
  echo "bootstrap: daily update scheduled at 04:17 ($plist)"
fi

cat <<EOF

bootstrap: done.
  status:           $root/bin/bench status
  update log:       $BENCH_HOME/update.log
  update now:       $root/env/update.sh
  machine settings: $root/env/macos-settings.sh   (one time, uses sudo)
EOF
