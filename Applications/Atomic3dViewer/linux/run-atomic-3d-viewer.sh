#!/usr/bin/env bash
# Launch ATOMIC 3D Viewer on X11/XWayland when a display is available.
#
# Under native Wayland the compositor ignores placement hints and decides at
# map time where the window lives and which monitor a double-click maximise
# targets. On the two-display setup that showed up as the window landing /
# full-screening on the wrong screen. X11 placement is deterministic and
# honours ATOMIC_3D_VIEWER_WINDOW_POS="x,y" when set.
#
# Forcing X11 takes both halves: XDG_SESSION_TYPE=x11 steers the toolkit's
# platform selection to X11, and WAYLAND_DISPLAY=wayland-none makes any
# Wayland connect fail. (Unsetting WAYLAND_DISPLAY alone does NOT work -
# libwayland falls back to the default socket "wayland-0"; and a bogus
# WAYLAND_DISPLAY alone CRASHES - Silk.NET selects Wayland from the session
# type and hard-fails instead of falling back.)
# A Wayland desktop application may start without DISPLAY in its environment.
# In that case, keep the session's native platform and socket.
#
# Usage: run-atomic-3d-viewer.sh [args...]   (same args as atomic-3d-viewer,
# e.g. run-atomic-3d-viewer.sh /path/to/model.glb)
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
bin="$here/atomic-3d-viewer"
if [[ ! -x "$bin" ]]; then
  bin="$here/../src/Atomic3dViewer/bin/Release/net10.0/atomic-3d-viewer"
fi

if [[ ! -x "$bin" ]]; then
  echo "error: $bin not built - run: dotnet build -c Release --project src/Atomic3dViewer" >&2
  exit 1
fi

if [[ -n "${DISPLAY:-}" ]]; then
  export XDG_SESSION_TYPE=x11 WAYLAND_DISPLAY=wayland-none
fi
exec "$bin" "$@"
