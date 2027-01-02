#!/usr/bin/env bash
# Prepare each RPM's application tree from the common source-build stage.
set -euo pipefail
shopt -s nullglob dotglob

stage="${1:?Pass the suite stage}"
buildroot="${2:?Pass the RPM build root}"
# Optional third argument: build only this package (see build-rpm.sh
# --only). Empty installs every application, as in a full-suite build.
only="${3:-}"
case "$only" in
    ""|atomic-desktop|atomic-electron|atomic-files|atomic-terminal|atomic-browser|atomic-downloader|atomic-studio|atomic-piano|atomic-videos|atomic-slicer|atomic-images|atomic-3d-viewer|atomic-comfyui-launcher|atomic-home|atomic-katana|atomic-manager|atomic-scheduler) ;;
    *) printf 'Unknown single-package selection: %s\n' "$only" >&2; exit 2 ;;
esac
want() { [[ -z "$only" || "$only" == "$1" ]]; }
root=/usr/lib/atomic-suite
staged_root=/usr/local/lib/atomic-suite/current

declare -A payloads=([Shared]=1)
declare -A launchers=() entries=()

install_app() {
    local id="$1" payload="$2" runtime="$3" entry path dest
    shift 3
    local app="$root/apps/$id"
    local target="$buildroot$app"
    mkdir -p "$target/bin" "$target/Applications" "$buildroot/usr/share/atomic/capabilities" \
        "$buildroot/usr/share/applications" "$buildroot/usr/bin"
    payloads[${payload%%/*}]=1
    mkdir -p "$(dirname "$target/Applications/$payload")"
    cp -a "$stage/release/Applications/$payload" "$target/Applications/$payload"
    case "$runtime" in
        shared|private) cp -a "$stage/release/Applications/Shared" "$target/Applications/Shared" ;;
        native) ;;
        *) return 1 ;;
    esac
    if [[ "$runtime" == shared ]]; then
        ln -s ../../electron "$target/electron"
    fi

    test -x "$stage/release/bin/$id"
    install -m 755 "$stage/release/bin/$id" "$target/bin/$id"
    launchers[$id]=1
    cat > "$buildroot/usr/bin/$id" <<WRAPPER
#!/usr/bin/bash
exec "$app/bin/$id" "\$@"
WRAPPER
    chmod 755 "$buildroot/usr/bin/$id"

    for entry in "$id" "$@"; do
        entries[$entry.desktop]=1
        dest="$buildroot/usr/share/applications/$entry.desktop"
        sed "s|$staged_root/|$app/|g" "$stage/system/applications/$entry.desktop" > "$dest"
        desktop-file-validate "$dest"
        # Check the main Exec and TryExec, plus desktop actions. Launchers
        # resolve against this app's root rather than the Desktop release.
        while IFS='=' read -r key path; do
            case "$key" in
                Exec|TryExec)
                    path="${path%% *}"
                    [[ "$path" == "$app/"* && -x "$buildroot$path" ]] || {
                        printf '%s: bad launcher: %s\n' "$entry" "$path" >&2
                        return 1
                    }
                    ;;
            esac
        done < "$dest"
    done

    local cap="$buildroot/usr/share/atomic/capabilities/$id.capabilities"
    case "$id" in
        atomic-browser)
            printf '%s\n' '# Browser owns its vault and does not use the Desktop broker' > "$cap"
            # Electron's zip helper ships native modules for multiple
            # architectures. Only the Fedora x86-64 build belongs in the RPM.
            find "$target/Applications/Browser/node_modules/@electron-internal/extract-zip" \
                -maxdepth 1 -name 'index.*.node' ! -name 'index.linux-x64-gnu.node' -delete
            ;;
        atomic-terminal) printf '%s\n' vault.secrets.rpm-signing-passphrase.read > "$cap" ;;
        *) printf '%s\n' '# no vault access' > "$cap" ;;
    esac
}

if want atomic-files; then
    install_app atomic-files Files native atomic-google-drive
fi
if want atomic-terminal; then
    install_app atomic-terminal Terminal native
fi
if want atomic-browser; then
    install_app atomic-browser Browser shared
fi
if want atomic-downloader; then
    install_app atomic-downloader Downloader shared
fi
if want atomic-studio; then
    install_app atomic-studio Studio shared
fi
if want atomic-piano; then
    install_app atomic-piano Piano native
fi
if want atomic-videos; then
    install_app atomic-videos Videos private
fi
if want atomic-slicer; then
    install_app atomic-slicer Slicer shared
fi
if want atomic-images; then
    install_app atomic-images Images native
fi
if want atomic-3d-viewer; then
    install_app atomic-3d-viewer Atomic3dViewer native
fi
if want atomic-comfyui-launcher; then
    install_app atomic-comfyui-launcher ComfyUILauncher native
fi
if want atomic-home; then
    install_app atomic-home Home/Atomic.Home.Desktop shared
fi
if want atomic-katana; then
    install_app atomic-katana Katana/Atomic.Katana.Desktop shared
fi
if want atomic-scheduler; then
    install_app atomic-scheduler Scheduler native
fi
if want atomic-manager; then
    install_app atomic-manager Manager native
fi

# The Browser compatibility launcher is for source installs only.
launchers[local.atomic.Browser]=1
check_stage() {
    local -n known="$1"
    shift
    local path
    for path in "$@"; do
        [[ ${known[${path##*/}]+present} ]] || {
            printf 'Unpackaged stage entry: %s\n' "$path" >&2
            return 1
        }
    done
}
check_stage launchers "$stage/release/bin/"*
check_stage entries "$stage/system/applications/"*
check_stage payloads "$stage/release/Applications/"*
