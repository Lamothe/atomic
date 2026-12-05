#!/usr/bin/env bash
# Publishes ATOMIC and registers it as a Wayland login session. Requires sudo —
# once. Day-to-day updates need no sudo at all: scripts/deploy.sh publishes
# the build the session launcher prefers, then the session is restarted.
# Remove the session again with: sudo rm /usr/share/wayland-sessions/atomic.desktop \
#   /usr/local/bin/atomic-session /usr/local/bin/atomic-askpass /usr/local/lib/atomic -r
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if [ "${1:-}" = --install-published ]; then
    if [ "$(id -u)" -ne 0 ] || [ "$#" -ne 3 ]; then
        echo "The published session must be registered as root." >&2
        exit 2
    fi
    publish="$2"
    seat_user="$3"
    test -x "$publish/Atomic.Compositor"
    test -f "$publish/libcoreclr.so"

    install -d /usr/local/lib/atomic
    cp -R "$publish/." /usr/local/lib/atomic/
    install -m 755 "$root/scripts/atomic-session" /usr/local/bin/atomic-session
    install -m 755 "$root/scripts/atomic-askpass" /usr/local/bin/atomic-askpass
    install -m 644 "$root/scripts/atomic.desktop" /usr/share/wayland-sessions/atomic.desktop

    # Archive the previous GDM entry once the renamed entry is registered.
    legacy_entry=/usr/share/wayland-sessions/rosella.desktop
    if [ -f "$legacy_entry" ] && grep -qx 'Name=ATOMIC' "$legacy_entry" \
        && grep -qx 'Exec=/usr/local/bin/rosella-session' "$legacy_entry"; then
        mv -- "$legacy_entry" /usr/local/lib/atomic/previous-session.desktop
    fi

    usermod -aG input "$seat_user"
    echo "Registered the ATOMIC Desktop Environment session."
    exit 0
fi

# The SDK may be installed user-local (e.g. ~/.dotnet).
dotnet="${DOTNET:-$(command -v dotnet || true)}"
if [ -z "$dotnet" ] && [ -x "$HOME/.dotnet/dotnet" ]; then
    dotnet="$HOME/.dotnet/dotnet"
fi
if [ -z "$dotnet" ]; then
    echo "atomic: dotnet SDK not found (install .NET 10 or set DOTNET=/path/to/dotnet)" >&2
    exit 1
fi

owner="${SUDO_USER:-$USER}"
if [ "$(id -u)" = 0 ] && [ -n "${SUDO_USER:-}" ]; then
    # Elevated via sudo: build as the invoking user so root never owns
    # build/obj artefacts in the source tree.
    runuser -u "$owner" -- env DOTNET="$dotnet" "$dotnet" publish "$root/src/Atomic.Compositor/Atomic.Compositor.csproj" \
        -c Release --self-contained -o "$root/build/atomic" --nologo -m:1
    runuser -u "$owner" -- env DOTNET="$dotnet" "$root/scripts/publish-taskbar.sh"
    runuser -u "$owner" -- env DOTNET="$dotnet" "$root/scripts/publish-dashboard.sh"
    runuser -u "$owner" -- env DOTNET="$dotnet" "$root/scripts/publish-window-chrome.sh"
    chown -R "$owner:" "$root/build"
else
    "$dotnet" publish "$root/src/Atomic.Compositor/Atomic.Compositor.csproj" \
        -c Release --self-contained -o "$root/build/atomic" --nologo -m:1
    DOTNET="$dotnet" "$root/scripts/publish-taskbar.sh"
    DOTNET="$dotnet" "$root/scripts/publish-dashboard.sh"
    DOTNET="$dotnet" "$root/scripts/publish-window-chrome.sh"
fi

if [ "$(id -u)" = 0 ]; then
    "$root/scripts/install-session.sh" --install-published "$root/build/atomic" "$owner"
else
    sudo -- "$root/scripts/install-session.sh" --install-published "$root/build/atomic" "$owner"
fi

echo "Installed. 'ATOMIC' now appears in the login screen's session list."
echo "Windows, a cursor and keyboard input (Alt+F4 closes, Super+Esc quits)."
echo "Added $owner to the 'input' group — log out and back in for it to take effect."
echo "Recovery: Ctrl+Alt+F3 (or another VT), pkill -f Atomic.Compositor (or pick GNOME at the greeter)."
