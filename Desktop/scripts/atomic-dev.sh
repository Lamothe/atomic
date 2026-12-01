#!/usr/bin/env bash
# Runs ATOMIC on this VT right now, without logging out of GNOME.
#
# The seat takes one compositor at a time, so you cannot pick "ATOMIC" at
# the login screen while GNOME is running. This is the flip-to-a-VT-and-go
# path. The proper login is "ATOMIC" in the login screen's session list
# (atomic.desktop -> atomic-session). Both run the same build.
#
# Any previous instance is stopped first: two compositors on one seat steal
# each other's input devices and the keyboard dies while the desktop keeps
# rendering. That is a hard failure mode, not a nuisance — never bypass this.
#
# Runs the repo build (scripts/deploy.sh publishes it; install-session.sh
# copies the same bits to /usr/local). Needs the input group, hence sg.
# Appends to /tmp/atomic.log so a crash survives into the next run.
set -u

ROOT="$HOME/Projects/atomic/Desktop"
BIN="$ROOT/build/atomic/Atomic.Compositor"
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
export XDG_CURRENT_DESKTOP=ATOMIC
export XDG_SESSION_TYPE=wayland
unset GTK_THEME ADW_DEBUG_COLOR_SCHEME

prepare_log() {
    # Cap the log so months of appends do not grow without bound.
    if [ -f /tmp/atomic.log ] && [ "$(stat -c %s /tmp/atomic.log 2>/dev/null || echo 0)" -gt 5242880 ]; then
        : > /tmp/atomic.log
    fi
}

if [ "${1:-}" = --live ]; then
    shift
    if ! command -v dotnet >/dev/null || ! command -v python3 >/dev/null; then
        echo "atomic-dev: live reload needs the .NET SDK and Python 3" >&2
        exit 1
    fi
    prepare_log
    echo "atomic-dev: starting $(date '+%d/%m/%Y %H:%M:%S') (live reload)" >> /tmp/atomic.log
    if id -nG | tr ' ' '\n' | grep -qx input; then
        exec python3 "$ROOT/scripts/atomic-live.py" "$@" >> /tmp/atomic.log 2>&1
    fi
    printf -v live_command '%q ' python3 "$ROOT/scripts/atomic-live.py" "$@"
    exec sg input -c "$live_command" >> /tmp/atomic.log 2>&1
fi

if [ ! -x "$BIN" ]; then
    echo "atomic-dev: no build at $BIN" >&2
    echo "atomic-dev: run $ROOT/scripts/deploy.sh first" >&2
    exit 1
fi

for pid in $(pgrep -f "$BIN" || true); do
    echo "atomic-dev: stopping previous instance $pid"
    kill "$pid" 2>/dev/null || true
done

# Settle: the control socket must stop answering before the new instance
# starts, or its single-instance check refuses to run.
for _ in $(seq 1 20); do
    pgrep -f "$BIN" >/dev/null 2>&1 || break
    sleep 0.25
done
for pid in $(pgrep -f "$BIN" || true); do
    echo "atomic-dev: force-stopping $pid"
    kill -9 "$pid" 2>/dev/null || true
done
sleep 0.5

prepare_log

echo "atomic-dev: starting $(date '+%d/%m/%Y %H:%M:%S') ($BIN)" >> /tmp/atomic.log

if id -nG | tr ' ' '\n' | grep -qx input; then
    exec "$BIN" >> /tmp/atomic.log 2>&1
fi
exec sg input -c "$BIN" >> /tmp/atomic.log 2>&1
