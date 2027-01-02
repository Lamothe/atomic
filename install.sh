#!/usr/bin/env bash
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
stage=
enable_greeter=0

while (($#)); do
    case "$1" in
        --enable-greeter) enable_greeter=1 ;;
        --stage)
            [[ $# -ge 2 && -n "$2" ]] || { printf 'Pass a directory to --stage.\n' >&2; exit 2; }
            stage="$(realpath -m -- "$2")"
            shift ;;
        -h|--help)
            cat <<'HELP'
Usage: ./install.sh [--enable-greeter | --stage DIRECTORY]

Build and install ATOMIC Desktop, the greeter, and the full app suite on Fedora.
  --enable-greeter  Select the ATOMIC greeter and graphical target for the next boot.
  --stage DIR       Build an install tree in a new directory using existing tools.
HELP
            exit 0 ;;
        *) printf 'Unknown option: %s\n' "$1" >&2; exit 2 ;;
    esac
    shift
done

if [[ $(id -u) == 0 ]]; then
    printf 'Run this as the user who will sign in to ATOMIC. The installer calls sudo as needed.\n' >&2
    exit 1
fi
if [[ -n "$stage" && $enable_greeter == 1 ]]; then
    printf 'Choose either --stage or --enable-greeter.\n' >&2
    exit 2
fi
if [[ -n "$stage" && ( -e "$stage" || -L "$stage" ) ]]; then
    printf 'Choose a new staging directory: %s\n' "$stage" >&2
    exit 2
fi

# shellcheck source=/dev/null
source /etc/os-release
if [[ "$ID" != fedora ]]; then
    printf 'The ATOMIC installer targets Fedora Linux.\n' >&2
    exit 1
fi

exec 8<"$repo"
flock -n 8 || { printf 'ATOMIC is already building from this checkout.\n' >&2; exit 1; }

if [[ -z "$stage" ]]; then
    printf '\nInstalling Fedora prerequisites\n'
    fedora_packages=(
        dotnet-sdk-10.0 aspnetcore-runtime-10.0 nodejs24 nodejs24-npm git-core curl ca-certificates cpio unzip
        greetd util-linux dbus-tools PackageKit gtk3 gtk4 libadwaita vte291-gtk4 adwaita-mono-fonts gvfs gvfs-smb gvfs-fuse libnotify mesa-dri-drivers mesa-libEGL libglvnd-gles mesa-libgbm
        gnome-desktop4 gst-thumbnailers gstreamer1-plugin-libav
        at-spi2-core atk cups-libs alsa-lib libXrandr libXcomposite libXdamage nss
        google-noto-sans-fonts google-noto-sans-mono-fonts adwaita-icon-theme
        xorg-x11-server-Xwayland xwayland-satellite
        pipewire pipewire-pulseaudio pipewire-utils wireplumber pulseaudio-utils
        xdg-desktop-portal-gtk gnome-keyring gnome-keyring-pam libsecret lxqt-policykit qt6-qtwayland zenity
        CuraEngine desktop-file-utils
    )
    sudo dnf install -y --setopt=install_weak_deps=False "${fedora_packages[@]}"
    # dnf install does not promote already-installed dependencies to "User", so
    # without this dnf autoremove can later remove packages ATOMIC needs but no
    # installed package depends on (for example vte291-gtk4).
    sudo dnf -y mark user --skip-unavailable "${fedora_packages[@]}"
    # RPM Fusion Free and Nonfree are required (the RPM path declares
    # the same requirements). Install the *-release packages first so
    # that the RPM Fusion repositories are enabled for the ffmpeg step.
    for fusion in free nonfree; do
        if ! rpm -q "rpmfusion-$fusion-release" >/dev/null; then
            printf '\nInstalling RPM Fusion %s repository\n' "$fusion"
            sudo dnf install -y --setopt=install_weak_deps=False "https://download1.rpmfusion.org/$fusion/fedora/rpmfusion-$fusion-release-$VERSION_ID.noarch.rpm"
        fi
    done
    if ! ffmpeg -hide_banner -h encoder=libx264 2>/dev/null | grep -q '^Encoder libx264 '; then
        printf '\nInstalling FFmpeg with H.264 encoding from RPM Fusion Free for ATOMIC Videos\n'
        if rpm -q ffmpeg-free >/dev/null; then
            sudo dnf swap --setopt=install_weak_deps=False ffmpeg-free ffmpeg --allowerasing
        else
            sudo dnf install -y --setopt=install_weak_deps=False ffmpeg --allowerasing
        fi
        sudo dnf -y mark user ffmpeg
    fi
fi

dotnet --list-sdks | awk '$1 ~ /^10\./ { found=1 } END { exit !found }' ||
    { printf 'The .NET 10 SDK is required.\n' >&2; exit 1; }
[[ "$(node --version)" == v24.* ]] || { printf 'Node.js 24 is required.\n' >&2; exit 1; }

if [[ -n "$stage" ]]; then
    mkdir -p -- "$(dirname -- "$stage")"
    work="$(mktemp -d "$(dirname -- "$stage")/.atomic-build-XXXXXXXX")"
else
    # Fedora Server's RAM-backed /tmp can be too small for the full suite.
    work="$(mktemp -d "${TMPDIR:-/var/tmp}/atomic-build-XXXXXXXX")"
fi
trap 'rm -rf -- "$work"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1
# A clean checkout can identify the exact source used for the staged suite.
revision=
if status="$(git -C "$repo" status --porcelain 2>/dev/null)" && [[ -z "$status" ]]; then
    revision="$(git -C "$repo" rev-parse HEAD)"
fi
"$repo/scripts/build-suite.sh" "$work/tree" 8<&-
if [[ -n "$revision" ]] && [[ "$(git -C "$repo" rev-parse HEAD)" == "$revision" ]] &&
    [[ -z "$(git -C "$repo" status --porcelain)" ]]; then
    printf '%s\n' "$revision" > "$work/tree/release/.revision"
fi

if [[ -n "$stage" ]]; then
    mv -T -- "$work/tree" "$stage"
    printf '\nATOMIC build staged in %s\n' "$stage"
else
    atomic_videos_config="${ATOMIC_VIDEOS_CONFIG_DIR:-${XDG_CONFIG_HOME:-$HOME/.config}/atomic/atomic-videos}"
    legacy_videos_config="${XDG_CONFIG_HOME:-$HOME/.config}/atomic/home-theatre"
    for file in settings.local.json history.local.json history.mercury.local.json; do
        if [[ -f "$legacy_videos_config/$file" && ! -e "$atomic_videos_config/$file" && ! -L "$atomic_videos_config/$file" ]]; then
            mkdir -p -m 700 -- "$atomic_videos_config"
            install -m 600 "$legacy_videos_config/$file" "$atomic_videos_config/$file"
        fi
    done
    for file in settings.local.json history.local.json history.mercury.local.json; do
        if [[ -f "$repo/Applications/Videos/$file" && ! -e "$atomic_videos_config/$file" && ! -L "$atomic_videos_config/$file" ]]; then
            mkdir -p -m 700 -- "$atomic_videos_config"
            install -m 600 "$repo/Applications/Videos/$file" "$atomic_videos_config/$file"
        fi
    done
    sudo -- "$repo/scripts/install-system.sh" "$work/tree" "$(id -un)" "$enable_greeter"

    printf '\nSetting ATOMIC Browser as the default for web links\n'
    "$repo/Desktop/scripts/atomic-browser-default"
fi
