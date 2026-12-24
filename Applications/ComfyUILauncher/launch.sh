#!/usr/bin/env bash
set -eu

url=http://127.0.0.1:8188
checkout="$HOME/Projects/ComfyUI"
state="${XDG_STATE_HOME:-$HOME/.local/state}/comfyui-launcher"
mkdir -p "$state"
exec 9>"$state/launch.lock"
flock -n 9 || exit 0
log="$state/launch.log"
exec >>"$log" 2>&1

notify() {
    printf '%s\n' "$1"
    notify-send -a 'ATOMIC ComfyUI Launcher' 'ATOMIC ComfyUI Launcher' "$1" 9>&- || true
}

ready() { curl -fsS --noproxy '*' --max-time 2 -o /dev/null "$url/system_stats"; }
open_browser() {
    flock -u 9
    gio open "$url/" 9>&- || notify "Could not open the browser. Open $url/ manually."
}

if ready 2>/dev/null; then
    open_browser
    exit 0
fi

# ComfyUI is optional and managed outside ATOMIC. Never install or update it here.
service=comfyui.service
if systemctl --user is-active --quiet "$service"; then
    : # An existing service might still be starting.
elif [[ -x "$checkout/comfyui.sh" ]]; then
    (cd "$checkout" && ./comfyui.sh start) 9>&- ||
        { notify "Could not start ComfyUI. Details in $log"; exit 1; }
elif ! systemctl --user start --no-block "$service" 9>&-; then
    notify 'Set up ComfyUI separately, then start it or configure a comfyui.service user unit.'
    exit 1
fi

notify 'Waiting for ComfyUI…'
deadline=$((SECONDS + 120))
while (( SECONDS < deadline )); do
    if ready 2>/dev/null; then
        open_browser
        exit 0
    fi
    sleep 1
done
journalctl --user -u "$service" -n 60 --no-pager || true
notify "ComfyUI did not become ready. Details in $log"
exit 1
