#!/usr/bin/env bash
# Publishes ATOMIC for the current user and verifies the artefact. No
# sudo: scripts/atomic-session prefers this build, so an update is this
# script plus a session restart. `install-session.sh` remains for the
# one-time session registration (which does need sudo).
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# Both login and VT launchers use this location, regardless of where the
# deploy script was invoked. Do not report an update from another checkout.
expected_root="$HOME/Projects/atomic/Desktop"
if [ ! -d "$expected_root" ] || [ ! "$root" -ef "$expected_root" ]; then
    echo "atomic: both launchers use $expected_root/build/atomic; run deploy.sh from that checkout" >&2
    exit 1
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

if [ "${1:-}" = --taskbar ]; then
    DOTNET="$dotnet" "$root/scripts/publish-taskbar.sh"
    exit
fi
if [ "${1:-}" = --dashboard ]; then
    DOTNET="$dotnet" "$root/scripts/publish-dashboard.sh"
    exit
fi
if [ "${1:-}" = --window-chrome ]; then
    DOTNET="$dotnet" "$root/scripts/publish-window-chrome.sh"
    exit
fi

"$dotnet" publish "$root/src/Atomic.Compositor/Atomic.Compositor.csproj" \
    -c Release --self-contained -o "$root/build/atomic" --nologo
"$dotnet" publish "$root/src/Atomic.Drive.Service/Atomic.Drive.Service.csproj" \
    -c Release -r linux-x64 --self-contained -o "$root/build/atomic/drive" --nologo

DOTNET="$dotnet" "$root/scripts/publish-taskbar.sh"
DOTNET="$dotnet" "$root/scripts/publish-dashboard.sh"
DOTNET="$dotnet" "$root/scripts/publish-window-chrome.sh"

# The artefact must stand alone: the session runs it on machines without
# the SDK. A missing libcoreclr.so means the publish was not
# self-contained and the session would fail on start.
if [ ! -f "$root/build/atomic/libcoreclr.so" ]; then
    echo "atomic: publish is not self-contained (no libcoreclr.so); refusing" >&2
    exit 1
fi

if [ ! -x "$root/build/atomic/Atomic.Compositor" ]; then
    echo "atomic: compositor binary missing from the publish" >&2
    exit 1
fi

if [ ! -x "$root/build/atomic/drive/Atomic.Drive.Service" ]; then
    echo "atomic: Drive service binary missing from the publish" >&2
    exit 1
fi

# The dev launcher (scripts/atomic-dev.sh) is the VT entry point; put it on
# PATH as `atomic` so the workflow is just "run atomic". No sudo: it lives
# in the user's own ~/.local/bin.
mkdir -p "$HOME/.local/bin"
ln -sf "$root/scripts/atomic-dev.sh" "$HOME/.local/bin/atomic"

# The login session uses a separately installed wrapper. A newer user build
# alone cannot fix an old wrapper that still launches the system copy. Warn
# after a successful publish without blocking the VT-only workflow.
installed_session=/usr/local/bin/atomic-session
installed_desktop=/usr/share/wayland-sessions/atomic.desktop
if [ -e "$installed_session" ] || [ -e "$installed_desktop" ]; then
    if [ ! -x "$installed_session" ] || [ ! -r "$installed_desktop" ] \
        || ! cmp -s "$root/scripts/atomic-session" "$installed_session" \
        || ! cmp -s "$root/scripts/atomic.desktop" "$installed_desktop"; then
        echo "WARNING: the installed ATOMIC login launcher or session entry differs from this repository." >&2
        echo "The login session may use an old build; refresh the registration with scripts/install-session.sh." >&2
    fi
fi

echo "Published to $root/build/atomic — restart the ATOMIC session to pick it up."
echo "Run it from a VT with: atomic"
