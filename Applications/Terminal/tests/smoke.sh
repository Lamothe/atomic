#!/usr/bin/env bash
# Run the published launcher on an isolated display and session bus.
set -euo pipefail
app="$(realpath -- "${1:?Pass the staged release/bin/local.atomic.Terminal launcher.}")"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -m 700 "$work/runtime"
export GDK_BACKEND=x11 XDG_RUNTIME_DIR="$work/runtime" XDG_STATE_HOME="$work" GTK_A11Y=none
unset WAYLAND_DISPLAY ATOMIC_TERMINAL_NEW_INSTANCE ATOMIC_FILES_NEW_INSTANCE

timeout 25s xvfb-run -a dbus-run-session -- bash -euo pipefail -c '
    app="$1" work="$2"
    "$app" --working-directory="$work" -- /bin/bash -c '\''
        test -t 0 && test -t 1 || exit 1
        printf "%s\n" "$PWD" "$TERM" > first
        until [[ -e done ]]; do sleep .05; done
    '\'' &
    pid=$!
    trap '\''kill "$pid" 2>/dev/null || true'\'' EXIT
    until [[ -s "$work/first" ]]; do sleep .05; done
    "$app" --tab -d "$work" -- /bin/bash -c '\''printf "%s\n" "$1" > second'\'' _ "two words"
    until [[ -s "$work/second" ]]; do sleep .05; done
    touch "$work/done"
    wait "$pid"
    grep -Fx "$work" "$work/first"
    grep -Fx xterm-256color "$work/first"
    grep -Fx "two words" "$work/second"
' bash "$app" "$work"
