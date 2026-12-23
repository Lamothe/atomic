#!/usr/bin/env bash
# Build against the published compositor and replace the dashboard module and its helpers.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
publish="${1:-$root/build/atomic}"
if [ ! -f "$publish/Atomic.Compositor.dll" ]; then
    echo "atomic: publish the compositor before building the dashboard widgets" >&2
    exit 1
fi
publish="$(cd "$publish" && pwd)"

stage="$(mktemp -d "$publish/.dashboard-XXXXXX")"
trap 'rm -rf "$stage"' EXIT
"${DOTNET:-dotnet}" build "$root/src/Atomic.DashboardWidgets/Atomic.DashboardWidgets.csproj" \
    -c Release -o "$stage" -p:AtomicHostDirectory="$publish" --nologo
install -m 644 "$root/src/Atomic.Compositor/atomic-dialog.py" "$root/src/Atomic.Compositor/atomic-uninstall.py" "$stage"
module_dir="$publish/modules/dashboard/v11"
mkdir -p "$module_dir"
mv -f "$stage/atomic-dialog.py" "$publish/atomic-dialog.py"
mv -f "$stage/atomic-uninstall.py" "$publish/atomic-uninstall.py"
mv -f "$stage/Atomic.DashboardWidgets.dll" "$module_dir/Atomic.DashboardWidgets.dll"
echo "Published the dashboard widgets to $module_dir"
