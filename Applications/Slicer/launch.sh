#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
if [[ ! -f dist/index.html ]]; then
    npm run build
fi

exec ./node_modules/.bin/electron --class=atomic-slicer . "$@"
