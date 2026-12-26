#!/usr/bin/env bash
set -euo pipefail

source="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
release="$1"
browser="$release/Applications/Browser"

# The browser uses the suite's shared Electron runtime (staged by
# build-suite.sh) via Atomic.Desktop; only its npm dependencies ship.
ELECTRON_SKIP_BINARY_DOWNLOAD=1 npm --prefix "$source" ci --include=dev --no-audit --no-fund --prefer-offline
"$source/../../scripts/install-electron-linux.sh" "$source"
dotnet build "$source/sdk/Atomic.Desktop" -c Release --nologo

mkdir -p "$release/bin" "$release/Applications/Shared" "$browser"
cp -a "$source/../Shared/WindowChrome" "$release/Applications/Shared/"
cp -a "$source/"{package.json,launch-atomic,src,resources,node_modules} "$browser/"
rm -rf "$browser/node_modules/electron/dist"
mkdir -p "$browser/sdk/Atomic.Desktop/bin/Release"
cp -a "$source/sdk/Atomic.Desktop/bin/Release/net10.0" "$browser/sdk/Atomic.Desktop/bin/Release/"

cat > "$release/bin/atomic-browser" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
flags=(--class=atomic-browser)
if [[ -n "${WAYLAND_DISPLAY:-}" ]]; then flags+=(--ozone-platform=wayland); fi
exec "$root/Applications/Browser/launch-atomic" "${flags[@]}" "$@"
LAUNCH
chmod 755 "$release/bin/atomic-browser"
# Older login wrappers still look up this launcher.
ln -s atomic-browser "$release/bin/local.atomic.Browser"
