#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
tree="$1"
release="$tree/release"
applications="$repo/Applications"
system="$tree/system"
install_root=/usr/local/lib/atomic-suite/current

mkdir -p "$release/Applications/Shared" "$release/bin" "$release/session" "$system/applications"
cp -a "$applications/Shared/WindowChrome" "$release/Applications/Shared/"
install -m 644 "$applications/Shared/profile.mjs" "$release/Applications/Shared/"

printf '\nBuilding ATOMIC Desktop and the greeter\n'
dotnet publish "$repo/Desktop/src/Atomic.Compositor/Atomic.Compositor.csproj" \
    -c Release --self-contained -o "$release/session" --nologo -m:1
for module in taskbar dashboard; do
    "$repo/Desktop/scripts/publish-$module.sh" "$release/session"
done
if [[ -x "$repo/Desktop/scripts/publish-window-chrome.sh" ]]; then
    "$repo/Desktop/scripts/publish-window-chrome.sh" "$release/session"
fi
test -x "$release/session/Atomic.Compositor"
test -f "$release/session/libcoreclr.so"
dotnet publish "$repo/Desktop/tools/Atomic.Driver/Atomic.Driver.csproj" \
    -c Release --self-contained -o "$release/driver" --nologo -m:1
test -x "$release/driver/atomic-driver"
dotnet publish "$repo/Desktop/tools/Atomic.Pin/Atomic.Pin.csproj" \
    -c Release --self-contained -o "$release/pin" --nologo -m:1
test -x "$release/pin/atomic-pin"
install -m 755 "$repo/Desktop/scripts/atomic-login-pin" "$system/atomic-login-pin"
install -m 755 "$repo/Desktop/scripts/"{atomic-session,atomic-greeter} "$release/session/"
install -m 755 "$repo/Desktop/scripts/atomic-askpass" "$system/atomic-askpass"
install -m 644 "$repo/Desktop/scripts/atomic.desktop" "$system/atomic.desktop"

# All Electron apps currently lock the same runtime. Stage one copy for the suite.
electron_dir="$applications/Slicer/node_modules/electron/dist"
electron_version="$(node -p 'require(process.argv[1]).packages["node_modules/electron"].version' "$applications/Slicer/package-lock.json")"
if [[ -x "$electron_dir/electron" && "$(cat "$electron_dir/version")" == "$electron_version" ]]; then
    cp -a "$electron_dir" "$release/electron"
fi

install_js() {
    ELECTRON_SKIP_BINARY_DOWNLOAD=1 npm --prefix "$applications/$1" ci --include=dev --no-audit --no-fund --prefer-offline
}

register_launcher() {
    local id="$1" label="$2" icon="$3" argv="${4:-}" mime="${5:-}"
    local window_class="${6:-$id}"
    cat > "$system/applications/$id.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=$label
Exec=$install_root/bin/$id${argv:+ $argv}
TryExec=$install_root/bin/$id
Icon=$install_root/Applications/$icon
Terminal=false
StartupWMClass=$window_class
ENTRY
    if [[ -n "$mime" ]]; then
        printf 'MimeType=%s\n' "$mime" >> "$system/applications/$id.desktop"
    fi
    desktop-file-validate "$system/applications/$id.desktop"
}

build_electron_app() {
    local app="$1" id="$2" icon="$3" backend="${4:-}"
    local window_class="${5:-$id}"
    local src="$applications/$app" dst="$release/Applications/$1" label locked
    label="$(node -p 'require(process.argv[1]).productName' "$src/package.json")"
    printf '\nBuilding %s\n' "$label"
    locked="$(node -p 'require(process.argv[1]).packages["node_modules/electron"].version' "$src/package-lock.json")"
    [[ "$locked" == "$electron_version" ]] || { printf '%s needs Electron %s.\n' "$label" "$locked" >&2; return 1; }
    install_js "$app"
    if [[ "$app" == Slicer && ! -x "$release/electron/electron" ]]; then
        env -u ELECTRON_SKIP_BINARY_DOWNLOAD npm --prefix "$src" run setup:electron
        test -x "$electron_dir/electron"
        cp -a "$electron_dir" "$release/electron"
    fi
    npm --prefix "$src" run build
    mkdir -p "$dst"
    cp -a "$src/"{package.json,dist} "$dst/"
    if [[ -d "$src/desktop" ]]; then
        cp -a "$src/desktop" "$dst/"
    else
        cp -a "$src/main.mjs" "$src/$icon" "$dst/"
    fi
    if [[ -n "$backend" ]]; then
        test -f "$src/backend/bin/Release/net10.0/$backend.dll"
        mkdir -p "$dst/backend/bin/Release"
        cp -a "$src/backend/bin/Release/net10.0" "$dst/backend/bin/Release/"
    fi
    if [[ "$app" == Slicer ]]; then
        install -m 644 "$src/machine.mjs" "$dst/machine.mjs"
    fi

    cat > "$release/bin/$id" <<LAUNCH
#!/usr/bin/env bash
set -euo pipefail
root="\$(cd -- "\$(dirname -- "\${BASH_SOURCE[0]}")/.." && pwd -P)"
flags=(--class=$window_class)
if [[ -n "\${WAYLAND_DISPLAY:-}" ]]; then flags+=(--ozone-platform=wayland); fi
LAUNCH
    if [[ "$app" == Slicer ]]; then
        cat >> "$release/bin/$id" <<'LAUNCH'
export CURA_DEFINITIONS="${CURA_DEFINITIONS:-$root/Applications/Slicer/cura/definitions}"
LAUNCH
    fi
    if [[ "$app" == HomeTheatre ]]; then
        cat >> "$release/bin/$id" <<'LAUNCH'
export HOME_THEATRE_CONFIG_DIR="${HOME_THEATRE_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/atomic/home-theatre}"
LAUNCH
    fi
    printf 'exec "$root/electron/electron" "${flags[@]}" "$root/Applications/%s" "$@"\n' "$app" >> "$release/bin/$id"
    chmod 755 "$release/bin/$id"

    if [[ "$id" == swarm ]]; then
        register_launcher "$id" "$label" "$app/$icon" '%U' 'application/x-bittorrent;x-scheme-handler/magnet;' "$window_class"
    else
        register_launcher "$id" "$label" "$app/$icon" '' '' "$window_class"
    fi
}

build_electron_app Slicer atomic-slicer desktop/atomic-slicer.png
"$repo/scripts/install-slicer-profile.sh" "$release/Applications/Slicer/cura"
build_electron_app AudioStudio audio-studio desktop/audio-studio.png AudioStudio.Backend
# Electron advertises this product-name ID on Wayland. Keep the desktop ID for existing pins.
build_electron_app HomeTheatre home-theatre desktop/home-theatre.png HomeTheatre.Backend atomic-videos
build_electron_app Swarm swarm desktop/swarm.png Swarm.Backend
install_js Katana/Katana.Web/UI
build_electron_app Katana/Katana.Desktop katana katana.png
install_js SmartHome/SmartHome/UI
build_electron_app SmartHome/SmartHome.Desktop smart-home smart-home.png


printf '\nBuilding ATOMIC Files\n'
"$applications/Files/stage.sh" "$tree"

printf '\nBuilding ATOMIC Browser\n'
"$applications/Browser/stage.sh" "$release"
register_launcher local.atomic.Browser 'ATOMIC Browser' Browser/resources/atomic-launcher.png

printf '\nBuilding ATOMIC 3D Viewer\n'
centre="$release/Applications/CentreStage"
dotnet publish "$applications/CentreStage/src/CentreStage/CentreStage.csproj" \
    -c Release --self-contained -o "$centre" --nologo -m:1
test -x "$centre/CentreStage"
install -m 755 "$applications/CentreStage/linux/run-centrestage.sh" "$centre/"
install -m 644 "$applications/CentreStage/linux/centrestage.svg" "$centre/"
cat > "$release/bin/atomic-3d-viewer" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/CentreStage/run-centrestage.sh" "$@"
LAUNCH
chmod 755 "$release/bin/atomic-3d-viewer"
register_launcher atomic-3d-viewer 'ATOMIC 3D Viewer' CentreStage/centrestage.svg '%F' 'model/gltf-binary;model/gltf+json;'

printf '\nStaging ATOMIC ComfyUI Launcher\n'
mkdir -p "$release/Applications/ComfyUILauncher"
install -m 755 "$applications/ComfyUILauncher/launch.sh" "$release/Applications/ComfyUILauncher/"
install -m 644 "$applications/ComfyUILauncher/comfyui.png" "$release/Applications/ComfyUILauncher/"
cat > "$release/bin/comfyui-launcher" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/ComfyUILauncher/launch.sh" "$@"
LAUNCH
chmod 755 "$release/bin/comfyui-launcher"
register_launcher comfyui-launcher 'ATOMIC ComfyUI Launcher' ComfyUILauncher/comfyui.png
