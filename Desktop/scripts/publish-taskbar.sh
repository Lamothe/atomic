#!/usr/bin/env bash
# Build against the published compositor and replace only the taskbar module.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
publish="${1:-$root/build/atomic}"
if [ ! -f "$publish/Atomic.Compositor.dll" ]; then
    echo "atomic: publish the compositor before building the taskbar module" >&2
    exit 1
fi
publish="$(cd "$publish" && pwd)"

stage="$(mktemp -d "$publish/.taskbar-XXXXXX")"
trap 'rm -rf "$stage"' EXIT
"${DOTNET:-dotnet}" build "$root/src/Atomic.Taskbar/Atomic.Taskbar.csproj" \
    -c Release -o "$stage" -p:AtomicHostDirectory="$publish" --nologo
module_dir="$publish/modules/v10"
mkdir -p "$module_dir"
mv -f "$stage/Atomic.Taskbar.dll" "$module_dir/Atomic.Taskbar.dll"
echo "Published the taskbar module to $module_dir"
