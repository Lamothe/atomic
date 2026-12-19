#!/usr/bin/env bash
set -euo pipefail

source="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
release="$1"
browser="$release/Applications/Browser"

# The browser carries its own patched Electron runtime independently of the suite runtime.
npm --prefix "$source" ci --include=dev --no-audit --no-fund --prefer-offline
env -u ELECTRON_SKIP_BINARY_DOWNLOAD npm --prefix "$source" run setup
dotnet build "$source/sdk/Atomic.Desktop" -c Release --nologo
npm --prefix "$source" run build:plugins

mkdir -p "$release/bin" "$browser"
cp -a "$source/"{package.json,launch-atomic,src,resources,node_modules} "$browser/"
for project in Atomic.Desktop Atomic.PluginHost samples/PageTitle; do
    mkdir -p "$browser/sdk/$project/bin/Release"
    cp -a "$source/sdk/$project/bin/Release/net10.0" "$browser/sdk/$project/bin/Release/"
done
install -D -m 644 "$source/sdk/samples/page-reference.mjs" "$browser/sdk/samples/page-reference.mjs"

cat > "$release/bin/local.atomic.Browser" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
flags=(--class=local.atomic.Browser)
if [[ -n "${WAYLAND_DISPLAY:-}" ]]; then flags+=(--ozone-platform=wayland); fi
exec "$root/Applications/Browser/launch-atomic" "${flags[@]}" "$@"
LAUNCH
chmod 755 "$release/bin/local.atomic.Browser"
