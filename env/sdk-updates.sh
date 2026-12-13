#!/bin/bash
# Looks up the newest .NET SDK of every channel pinned in env/mise.toml, using
# Microsoft's release metadata, and prints one "old -> new" line per outdated pin.
#
#   env/sdk-updates.sh           report only
#   env/sdk-updates.sh --write   also rewrite env/mise.toml
#
# Needs curl and jq.

set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
file="$root/env/mise.toml"
metadata="https://builds.dotnet.microsoft.com/dotnet/release-metadata"

write=0
case "${1:-}" in
  "") ;;
  --write) write=1 ;;
  *) echo "sdk-updates: unknown option: $1" >&2; exit 2 ;;
esac

for current in $(sed -n -e 's/^[[:space:]]*"\([0-9][0-9.]*\)".*/\1/p' "$file"); do
  channel="${current%.*}"   # 10.0.405 -> 10.0
  latest="$(curl -fsSL --retry 3 "$metadata/$channel/releases.json" | jq -r '."latest-sdk"')"
  if ! echo "$latest" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$'; then
    echo "sdk-updates: unexpected latest SDK for channel $channel: '$latest'" >&2
    exit 1
  fi

  # Never move backwards, whatever the metadata says.
  newest="$(printf '%s\n%s\n' "$current" "$latest" | sort -V | tail -n 1)"
  [ "$newest" = "$current" ] && continue

  echo "$current -> $latest"
  if [ "$write" -eq 1 ]; then
    sed -e "s/\"${current//./\\.}\"/\"$latest\"/" "$file" > "$file.tmp"
    mv "$file.tmp" "$file"
  fi
done
