#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
repo="${ATOMIC_BUILD_SOURCE:-$repo}"
if [[ "${1:-}" == --selective-targets-version ]]; then
    printf '1\n'
    exit
fi
tree="${1:?Pass the staging tree path.}"
shift
targets=( "$@" )
if (( ${#targets[@]} == 0 )); then
    targets=(desktop slicer studio piano videos downloader katana home files terminal browser netflix viewer comfyui updater)
fi
for target in "${targets[@]}"; do
    case "$target" in
        desktop|slicer|studio|piano|videos|downloader|katana|home|files|terminal|browser|netflix|viewer|comfyui|updater) ;;
        *) printf 'Unknown ATOMIC target: %s\n' "$target" >&2; exit 2 ;;
    esac
done
release="$tree/release"
applications="$repo/Applications"
system="$tree/system"
install_root=/usr/local/lib/atomic-suite/current

mkdir -p "$release/bin" "$system/applications"

build_desktop() {
    mkdir -p "$release/session"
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
    install -m 755 "$repo/Desktop/scripts/atomic-web-browser" "$system/atomic-web-browser"
    install -m 644 "$repo/Desktop/scripts/atomic.desktop" "$system/atomic.desktop"
}

# The desktop Electron apps share the runtime locked by Slicer.
stage_electron() {
    if [[ -x "$release/electron/electron" ]]; then
        return
    fi
    local src="$1" runtime="$1/node_modules/electron/dist"
    "$repo/scripts/install-electron-linux.sh" "$src"
    test -x "$runtime/electron"
    [[ "$(cat "$runtime/version")" == "$2" ]]
    cp -a "$runtime" "$release/electron"
    mkdir -p "$release/Applications/Shared"
    cp -a "$applications/Shared/WindowChrome" "$release/Applications/Shared/"
    install -m 644 "$applications/Shared/profile.mjs" "$release/Applications/Shared/"
}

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
    case "$id" in
        atomic-home|atomic-downloader)
            sed -i '/^StartupWMClass=/a Actions=Quit;' "$system/applications/$id.desktop"
            cat >> "$system/applications/$id.desktop" <<ENTRY

[Desktop Action Quit]
Name=Quit
Exec=$install_root/bin/$id --quit
ENTRY
            ;;
        atomic-comfyui-launcher)
            sed -i '/^StartupWMClass=/a Actions=LaunchWithoutUpdate;' "$system/applications/$id.desktop"
            cat >> "$system/applications/$id.desktop" <<ENTRY

[Desktop Action LaunchWithoutUpdate]
Name=Launch Without Update
Exec=$install_root/bin/$id --skip-update
ENTRY
            ;;
    esac
    desktop-file-validate "$system/applications/$id.desktop"
}

build_electron_app() {
    local app="$1" id="$2" icon="$3" backend="${4:-}"
    local src="$applications/$app" dst="$release/Applications/$1" label window_class locked electron_version
    electron_version="$(node -p 'require(process.argv[1]).packages["node_modules/electron"].version' "$applications/Slicer/package-lock.json")"
    label="$(node -p 'require(process.argv[1]).productName' "$src/package.json")"
    # The package name identifies the running window. The desktop-file ID still matches existing pins.
    window_class="$(node -p 'require(process.argv[1]).name' "$src/package.json")"
    printf '\nBuilding %s\n' "$label"
    locked="$(node -p 'require(process.argv[1]).packages["node_modules/electron"].version' "$src/package-lock.json")"
    [[ "$locked" == "$electron_version" ]] || { printf '%s needs Electron %s.\n' "$label" "$locked" >&2; return 1; }
    install_js "$app"
    stage_electron "$src" "$electron_version"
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

    if [[ "$id" == atomic-downloader ]]; then
        register_launcher "$id" "$label" "$app/$icon" '%U' 'application/x-bittorrent;x-scheme-handler/magnet;' "$window_class"
    else
        register_launcher "$id" "$label" "$app/$icon" '' '' "$window_class"
    fi
}

build_viewer() {
    printf '\nBuilding ATOMIC 3D Viewer\n'
    centre="$release/Applications/CentreStage"
    dotnet publish "$applications/CentreStage/src/CentreStage/CentreStage.csproj" \
        -c Release --self-contained -o "$centre" --nologo -m:1
    test -x "$centre/atomic-3d-viewer"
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
}

build_piano() {
    printf '\nBuilding ATOMIC Piano\n'
    local dst="$release/Applications/Piano" id=atomic-piano
    dotnet publish "$applications/Piano/src/Atomic.Piano/Atomic.Piano.csproj" \
        -c Release --self-contained -o "$dst" --nologo -m:1
    test -x "$dst/Atomic.Piano"
    install -m 644 "$applications/Piano/desktop/atomic-piano.svg" "$dst/"
    cat > "$release/bin/$id" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/Piano/Atomic.Piano" "$@"
LAUNCH
    chmod 755 "$release/bin/$id"
    register_launcher "$id" 'ATOMIC Piano' Piano/atomic-piano.svg '' '' local.atomic.Piano
}

build_comfyui() {
    printf '\nStaging ATOMIC ComfyUI Launcher\n'
    mkdir -p "$release/Applications/ComfyUILauncher"
    install -m 755 "$applications/ComfyUILauncher/launch.sh" "$release/Applications/ComfyUILauncher/"
    install -m 644 "$applications/ComfyUILauncher/comfyui.png" "$release/Applications/ComfyUILauncher/"
    cat > "$release/bin/atomic-comfyui-launcher" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/ComfyUILauncher/launch.sh" "$@"
LAUNCH
    chmod 755 "$release/bin/atomic-comfyui-launcher"
    register_launcher atomic-comfyui-launcher 'ATOMIC ComfyUI Launcher' ComfyUILauncher/comfyui.png
}

for target in "${targets[@]}"; do
    case "$target" in
        desktop) build_desktop ;;
        slicer)
            build_electron_app Slicer atomic-slicer desktop/atomic-slicer.png
            "$repo/scripts/install-slicer-profile.sh" "$release/Applications/Slicer/cura"
            ;;
        studio) build_electron_app AudioStudio atomic-studio desktop/audio-studio.png AudioStudio.Backend ;;
        piano) build_piano ;;
        videos) build_electron_app HomeTheatre atomic-videos desktop/home-theatre.png HomeTheatre.Backend ;;
        downloader) build_electron_app Downloader atomic-downloader desktop/atomic-downloader.png Atomic.Downloader.Backend ;;
        katana)
            install_js Katana/Katana.Web/UI
            build_electron_app Katana/Katana.Desktop atomic-katana katana.png
            ;;
        home)
            install_js SmartHome/SmartHome/UI
            build_electron_app SmartHome/SmartHome.Desktop atomic-home smart-home.png
            ;;
        files)
            printf '\nBuilding ATOMIC Files\n'
            "$applications/Files/stage.sh" "$tree"
            ;;
        terminal)
            printf '\nBuilding ATOMIC Terminal\n'
            "$applications/Terminal/stage.sh" "$tree"
            ;;
        browser)
            printf '\nBuilding ATOMIC Browser\n'
            "$applications/Browser/stage.sh" "$release"
            install -m 644 "$applications/Browser/desktop/atomic-browser.desktop" "$system/applications/"
            desktop-file-validate "$system/applications/atomic-browser.desktop"
            ;;
        netflix)
            printf '\nBuilding ATOMIC Netflix\n'
            "$applications/Netflix/stage.sh" "$release"
            register_launcher atomic-netflix 'ATOMIC Netflix' Netflix/desktop/atomic-netflix.png
            ;;
        viewer) build_viewer ;;
        comfyui) build_comfyui ;;
        updater)
            printf '\nStaging ATOMIC Updater\n'
            if [[ -x "$applications/Updater/stage.sh" ]]; then
                "$applications/Updater/stage.sh" "$tree"
            else
                printf 'This revision predates Updater; staging the bundled version.\n'
                "${ATOMIC_UPDATER_ASSETS:?Updater source unavailable}/stage.sh" "$tree"
                touch "$release/.updater-bundled"
            fi
            ;;
    esac
done

# An already-installed Updater can still publish a new build using its old
# manifest. Only stage the extra IDs when that consumer actually needs them.
consumer="${ATOMIC_UPDATER_ASSETS:-$applications/Updater}/targets.tsv"
if [[ -f "$consumer" ]]; then
    for target in "${targets[@]}"; do
        canonical="$(awk -F '\t' -v key="$target" '$1 == key { print $3 }' "$applications/Updater/targets.tsv")"
        if [[ "$canonical" != - ]]; then
            test -x "$release/bin/$canonical"
            test -f "$system/applications/$canonical.desktop"
        fi
        previous="$(awk -F '\t' -v key="$target" '$1 == key { print $3 }' "$consumer")"
        if [[ "$canonical" == - || -z "$canonical" || -z "$previous" || "$previous" == "$canonical" ]]; then
            continue
        fi
        [[ "$previous" =~ ^[[:alnum:]._-]+$ ]] || exit 2
        ln -sf "$canonical" "$release/bin/$previous"
        sed -e "s|$install_root/bin/$canonical|$install_root/bin/$previous|g" \
            "$system/applications/$canonical.desktop" > "$system/applications/$previous.desktop"
        desktop-file-validate "$system/applications/$previous.desktop"
    done
fi
