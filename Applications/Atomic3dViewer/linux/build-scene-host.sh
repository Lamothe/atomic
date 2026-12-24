#!/usr/bin/env bash
# Build the CPU inference ABI for the opt-in scene-trained neural rendering demo.
set -euo pipefail
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DLSS5="${DLSS5_LINUX:-/home/michael/Projects/dlss5-linux}"
TRAIN="$DLSS5/scene-train"
OUT="$REPO/src/Atomic3dViewer/runtimes/linux-x64/native"

# Accept a system libtorch or the one inside an existing ComfyUI virtualenv.
find_torch() {
    local candidate
    for candidate in /opt/libtorch "$HOME"/.local/share/ComfyUI/.venv/lib/python*/site-packages/torch \
                     "$HOME"/Projects/ComfyUI/.venv/lib/python*/site-packages/torch; do
        if [[ -d "$candidate/include" ]]; then printf '%s\n' "$candidate"; return 0; fi
    done
    return 1
}
TORCH_ROOT="${TORCH_ROOT:-$(find_torch || true)}"

if [[ ! -f "$TRAIN/host.cpp" || ! -d "$TORCH_ROOT/include" ]]; then
    echo "error: scene-train or libtorch not found (set DLSS5_LINUX / TORCH_ROOT)" >&2
    exit 1
fi

cmake -S "$TRAIN" -B "$TRAIN/build" -DTORCH_ROOT="$TORCH_ROOT" -DCMAKE_BUILD_TYPE=Release
cmake --build "$TRAIN/build" --target scene_host --parallel 1
mkdir -p "$OUT"
install -m 755 "$TRAIN/build/libscene_host.so" "$OUT/libscene_host.so"
echo "built $OUT/libscene_host.so"
