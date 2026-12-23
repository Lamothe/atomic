#!/usr/bin/env bash
set -euo pipefail

app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="${1:?Pass the staging tree path.}"
recipe="$app/build-suite.sh"
if [[ ! -f "$recipe" ]]; then
    recipe="$app/../../scripts/build-suite.sh"
fi
dst="$tree/release/Applications/Updater"

mkdir -p "$dst" "$tree/release/bin" "$tree/system/applications"
project="$app/src/Atomic.Updater/Atomic.Updater.csproj"
if [[ -f "$project" ]]; then
    dotnet publish "$project" -c Release --self-contained -o "$dst/ui" --nologo -m:1
else
    # The installed updater can stage its own bundled UI when building older releases.
    mkdir -p "$dst/ui"
    cp -a "$app/ui/." "$dst/ui/"
fi
test -x "$dst/ui/Atomic.Updater"
install -m 644 "$app/"{release_status.py,workflow.py,targets.tsv} "$dst/"
install -Dm644 "$app/desktop/atomic-updater.png" "$dst/desktop/atomic-updater.png"
install -m 755 "$recipe" "$dst/build-suite.sh"
install -m 755 "$app/stage.sh" "$dst/stage.sh"
cat > "$tree/release/bin/local.atomic.Updater" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
assets="$root/Applications/Updater"
if [[ $# == 1 && ( "$1" == --system || "$1" == atomic-updater://system/ ) ]]; then
    exec "$assets/ui/Atomic.Updater" "$assets" system
fi
if (( $# )); then
    exec python3 -B "$assets/workflow.py" "$@"
fi
exec "$assets/ui/Atomic.Updater" "$assets"
LAUNCH
chmod 755 "$tree/release/bin/local.atomic.Updater"
cat > "$tree/system/applications/local.atomic.Updater.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=ATOMIC Updater
Comment=Update Fedora packages and the ATOMIC suite
Exec=/usr/local/lib/atomic-suite/current/bin/local.atomic.Updater %u
TryExec=/usr/local/lib/atomic-suite/current/bin/local.atomic.Updater
Icon=/usr/local/lib/atomic-suite/current/Applications/Updater/desktop/atomic-updater.png
Terminal=false
StartupNotify=true
StartupWMClass=local.atomic.Updater
Categories=System;
ENTRY
desktop-file-validate "$tree/system/applications/local.atomic.Updater.desktop"
