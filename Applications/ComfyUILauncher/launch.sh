#!/usr/bin/env bash
set -eu

repo="$HOME/Projects/ComfyUI"
managed=0
service=comfyui.service
if [[ ! -x "$repo/.venv/bin/python" || ! -x "$repo/comfyui.sh" ]]; then
    repo="${XDG_DATA_HOME:-$HOME/.local/share}/atomic/comfyui"
    managed=1
    service=atomic-comfyui.service
fi
python="$repo/.venv/bin/python"
uv="$HOME/.local/bin/uv"
if [[ ! -x "$uv" ]]; then uv=uv; fi
url=http://127.0.0.1:8188
state="${XDG_STATE_HOME:-$HOME/.local/state}/comfyui-launcher"
mkdir -p "$state"
exec 9>"$state/launch.lock"
flock -n 9 || exit 0
log="$state/launch.log"
exec >>"$log" 2>&1
printf '\n%s ComfyUI %s\n' "$(date -Is)" "${1:-update}"

notify() {
    printf '%s\n' "$1"
    notify-send -a 'ATOMIC ComfyUI Launcher' 'ATOMIC ComfyUI Launcher' "$1" 9>&- || true
}

ready() {
    curl -fsS --noproxy '*' --max-time 2 "$url/system_stats" |
        "$python" -c 'import json, sys; data = json.load(sys.stdin); sys.exit(not ("system" in data and "devices" in data))'         >/dev/null 2>&1
}

open_browser() {
    flock -u 9
    gio open "$url/" 9>&- || notify "Could not open the browser. Open $url/ manually."
}

if [[ ! -x "$python" ]]; then
    notify 'Run the ATOMIC installer to set up ComfyUI.'
    exit 1
fi
cd "$repo"
if ready 2>/dev/null; then
    open_browser
    exit 0
fi

# An existing service might still be starting up.
if ! systemctl --user is-active --quiet "$service"; then
    if (( !managed )) && [[ ${1:-update} != --skip-update ]]; then
        notify 'Checking for updates and syncing Python dependencies…'
        if ! GIT_TERMINAL_PROMPT=0 timeout 90 git fetch --no-tags origin master ||
           ! git merge --ff-only --no-autostash FETCH_HEAD; then
            notify "Git update skipped. Using the current checkout. Details in $log"
        fi

        # Keep the existing GPU stack, including the CUDA-specific wheel versions.
        if ! "$python" - <<'PY' > "$state/gpu-constraints.txt"
from importlib.metadata import PackageNotFoundError, version

for package in ("torch", "torchvision", "torchaudio", "triton"):
    try:
        print(f"{package}=={version(package)}")
    except PackageNotFoundError:
        if package in ("torch", "torchvision"):
            raise
PY
        then
            notify "Could not identify the installed GPU packages. Details in $log"
            exit 1
        fi
        if ! UV_NO_PROGRESS=1 timeout 600 "$uv" pip install --python "$python" \
                --constraint "$state/gpu-constraints.txt" --requirements requirements.txt; then
            notify "Dependency update failed. See $log or use Launch Without Update from the launcher menu."
            exit 1
        fi
    fi

    notify 'Starting ComfyUI…'
    if (( managed )); then
        systemd-run --user --unit="$service" --collect --working-directory="$repo" \
            -- "$python" main.py --cpu --listen 127.0.0.1 9>&- ||
            { notify "Could not start ComfyUI. Details in $log"; exit 1; }
    elif ! ./comfyui.sh start 9>&-; then
        notify "Could not start ComfyUI. Details in $log"
        exit 1
    fi
fi

deadline=$((SECONDS + 120))
while (( SECONDS < deadline )); do
    if ready 2>/dev/null; then
        open_browser
        exit 0
    fi
    if ! systemctl --user is-active --quiet "$service"; then
        break
    fi
    sleep 1
done

journalctl --user -u "$service" -n 60 --no-pager || true
notify "ComfyUI did not become ready. Details in $log"
exit 1
