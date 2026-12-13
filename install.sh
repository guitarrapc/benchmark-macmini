#!/bin/sh
# Builds bench into ./artifacts/bench. Run again after `git pull`.
set -eu
root=$(cd "$(dirname "$0")" && pwd)
for d in "$HOME/.dotnet" /usr/local/share/dotnet /opt/homebrew/bin /usr/local/bin; do
  [ -d "$d" ] && case ":$PATH:" in *":$d:"*) ;; *) PATH="$PATH:$d" ;; esac
done
# The toolchain managed by env/update.sh wins over anything else on the machine.
managed="${BENCH_HOME:-$HOME/.bench}/dotnet"
if [ -x "$managed/dotnet" ]; then
  PATH="$managed:$PATH"
  DOTNET_ROOT="$managed"
  export DOTNET_ROOT
fi
export PATH DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
command -v dotnet >/dev/null 2>&1 || { echo "install: dotnet (.NET 11 SDK) not found" >&2; exit 1; }
dotnet publish "$root/src/Bench" -c Release -o "$root/artifacts/bench" --nologo -v quiet
echo "built $root/artifacts/bench/bench.dll"
echo "run:  $root/bin/bench doctor"
