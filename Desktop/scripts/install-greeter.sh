#!/usr/bin/env bash
# Stage the Fedora greeter and leave the current display manager running.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [ "${1:-}" = --install-published ]; then
    if [ "$(id -u)" -ne 0 ] || [ "$#" -ne 4 ]; then
        echo "The published greeter must be registered as root." >&2
        exit 2
    fi
    stage="$2"
    wallpaper="$3"
    seat_user="$4"
    if ! rpm -q greetd >/dev/null; then
        dnf install greetd
    fi
    test -x /usr/bin/agreety
    test -x "$stage/publish/pin/atomic-pin"
    if ! id atomic-greeter >/dev/null 2>&1; then
        useradd --system --user-group --no-create-home --home-dir /run/atomic-greeter \
            --shell /usr/sbin/nologin --groups video,input,render atomic-greeter
    fi

    "$root/scripts/install-session.sh" --install-published "$stage/publish" "$seat_user"
    install -d -m 755 /etc/atomic
    install -m 755 "$root/scripts/"{atomic-greeter,atomic-login-pin} /usr/local/bin/
    ln -sTf /usr/local/lib/atomic/pin/atomic-pin /usr/local/bin/atomic-pin
    install -m 644 "$wallpaper" /etc/atomic/login-wallpaper.jpg
    install -d -m 755 -o root -g root /var/cache/atomic
    login_image="$wallpaper"
    if [ -f "$stage/current-wallpaper.jpg" ]; then
        login_image="$stage/current-wallpaper.jpg"
    fi
    install -m 644 -o "$seat_user" -g root "$login_image" /var/cache/atomic/login-wallpaper.jpg
    install -m 644 "$stage/atomic-greeter.conf" /etc/tmpfiles.d/atomic-greeter.conf
    systemd-tmpfiles --create /etc/tmpfiles.d/atomic-greeter.conf

    if [ ! -e /etc/greetd/config.toml.before-atomic ]; then
        cp -p /etc/greetd/config.toml /etc/greetd/config.toml.before-atomic
    fi
    install -m 644 "$stage/config.toml" /etc/greetd/config.toml
    cmp "$stage/config.toml" /etc/greetd/config.toml
    test -x /usr/local/bin/atomic-greeter
    echo "ATOMIC greeter installed. See Desktop/docs/atomic-login.md for the boot switch and recovery."
    exit 0
fi

if [ "$#" -ne 1 ] || [ ! -f "$1" ]; then
    echo "Usage: $0 /path/to/wallpaper.jpg" >&2
    exit 2
fi
wallpaper="$(realpath "$1")"

mkdir -p "$root/build"
stage="$(mktemp -d "$root/build/greeter.XXXXXX")"
trap 'rm -rf -- "$stage"' EXIT
install -m 644 "$wallpaper" "$stage/login-wallpaper.jpg"

dotnet publish "$root/src/Atomic.Compositor/Atomic.Compositor.csproj" \
    -c Release --self-contained -o "$stage/publish" --nologo -m:1
test -x "$stage/publish/Atomic.Compositor"
test -f "$stage/publish/libcoreclr.so"
dotnet publish "$root/tools/Atomic.Pin/Atomic.Pin.csproj" \
    -c Release --self-contained -o "$stage/publish/pin" --nologo -m:1
test -x "$stage/publish/pin/atomic-pin"
"$root/scripts/publish-taskbar.sh" "$stage/publish"
"$root/scripts/publish-dashboard.sh" "$stage/publish"
"$root/scripts/publish-window-chrome.sh" "$stage/publish"
if [ -x "$root/build/atomic/libexec/xwayland-satellite" ]; then
    cp -R "$root/build/atomic/libexec" "$stage/publish/"
fi
"$stage/publish/Atomic.Compositor" --greeter-preview "$stage/preview.png" "$wallpaper"

cat > "$stage/config.toml" <<'EOF'
[terminal]
vt = 1

[default_session]
command = "/usr/local/bin/atomic-greeter"
user = "atomic-greeter"
EOF
cat > "$stage/atomic-greeter.conf" <<'EOF'
d /run/atomic-greeter 0700 atomic-greeter atomic-greeter -
EOF

printf '\nAdministrator authentication is needed to register the desktop and login screen.\n'
sudo -- "$root/scripts/install-greeter.sh" --install-published "$stage" "$stage/login-wallpaper.jpg" "$(id -un)"
