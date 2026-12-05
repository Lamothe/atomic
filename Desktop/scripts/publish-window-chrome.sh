#!/usr/bin/env bash
# Build against the published compositor and replace just the window chrome module.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
publish="${1:-$root/build/atomic}"
if [ ! -f "$publish/Atomic.Compositor.dll" ]; then
    echo "atomic: publish the compositor before building the window chrome module" >&2
    exit 1
fi
publish="$(cd "$publish" && pwd)"

stage="$(mktemp -d "$publish/.window-chrome-XXXXXX")"
trap 'rm -rf "$stage"' EXIT
"${DOTNET:-dotnet}" build "$root/src/Atomic.WindowChrome/Atomic.WindowChrome.csproj" \
    -c Release -o "$stage" -p:AtomicHostDirectory="$publish" --nologo
module_dir="$publish/modules/window-chrome/v1"
mkdir -p "$module_dir"
mv -f "$stage/Atomic.WindowChrome.dll" "$module_dir/Atomic.WindowChrome.dll"
echo "Published the window chrome module to $module_dir"
