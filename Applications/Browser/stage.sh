#!/usr/bin/env bash
set -euo pipefail

source="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
release="$1"
browser="$release/Applications/Browser"

# The browser carries its own patched Electron runtime independently of the suite runtime.
npm --prefix "$source" ci --include=dev --no-audit --no-fund --prefer-offline
env -u ELECTRON_SKIP_BINARY_DOWNLOAD npm --prefix "$source" run setup
dotnet build "$source/sdk/Atomic.Desktop" -c Release --nologo

mkdir -p "$release/bin" "$release/Applications/Shared" "$browser"
cp -a "$source/../Shared/WindowChrome" "$release/Applications/Shared/"
cp -a "$source/"{package.json,launch-atomic,src,resources,node_modules} "$browser/"
mkdir -p "$browser/sdk/Atomic.Desktop/bin/Release"
cp -a "$source/sdk/Atomic.Desktop/bin/Release/net10.0" "$browser/sdk/Atomic.Desktop/bin/Release/"

cat > "$release/bin/local.atomic.Browser" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
flags=(--class=local.atomic.Browser)
if [[ -n "${WAYLAND_DISPLAY:-}" ]]; then flags+=(--ozone-platform=wayland); fi
exec "$root/Applications/Browser/launch-atomic" "${flags[@]}" "$@"
LAUNCH
chmod 755 "$release/bin/local.atomic.Browser"
