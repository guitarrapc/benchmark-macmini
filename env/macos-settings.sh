#!/bin/bash
# Machine-wide macOS settings for a dedicated benchmark machine. Run once, by hand; it
# asks for sudo. Each command is idempotent.

set -euo pipefail

[ "$(uname -s)" = "Darwin" ] || { echo "macos-settings: macOS only" >&2; exit 1; }

echo "power: never sleep, restart after a power failure"
sudo pmset -a sleep 0 disksleep 0 powernap 0 autorestart 1

echo "spotlight: disable indexing on all volumes"
sudo mdutil -a -i off

echo "time machine: disable automatic backups"
sudo tmutil disable

# macOS itself is updated by hand, at a time when a shift in the numbers can be noticed.
echo "software update: no automatic download or install"
sudo defaults write /Library/Preferences/com.apple.SoftwareUpdate AutomaticDownload -bool false
sudo defaults write /Library/Preferences/com.apple.SoftwareUpdate AutomaticallyInstallMacOSUpdates -bool false
sudo defaults write /Library/Preferences/com.apple.commerce AutoUpdate -bool false

echo "done. Also enable automatic login for the benchmark user (System Settings > Users & Groups):"
echo "the daily update and the bench worker run in that user's login session."
