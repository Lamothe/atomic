#!/usr/bin/env bash
set -euo pipefail

legacy="$HOME/Projects/ComfyUI"
if [[ -x "$legacy/.venv/bin/python" && -x "$legacy/comfyui.sh" ]]; then
    printf 'Using the existing ComfyUI installation in %s\n' "$legacy"
    exit 0
fi

managed="${XDG_DATA_HOME:-$HOME/.local/share}/atomic/comfyui"
if [[ ! -f "$managed/requirements.txt" ]]; then
    mkdir -p "$(dirname -- "$managed")"
    git clone --depth 1 --branch v0.46.0 https://github.com/Comfy-Org/ComfyUI.git "$managed"
fi

if [[ ! -f "$managed/.atomic-setup-complete" ]]; then
    printf '\nSetting up ComfyUI with CPU support\n'
    if ! uv python find 3.12 >/dev/null 2>&1; then
        uv python install 3.12
    fi
    uv venv --allow-existing --python 3.12 "$managed/.venv"
    uv pip install --python "$managed/.venv/bin/python" \
        --index https://download.pytorch.org/whl/cpu --requirements "$managed/requirements.txt"
    "$managed/.venv/bin/python" -c 'import torch, torchvision; assert torch.version.cuda is None'
    touch "$managed/.atomic-setup-complete"
fi
