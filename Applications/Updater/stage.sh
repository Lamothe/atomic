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
install -m 644 "$app/"{atomic_updater.py,workflow.py,targets.tsv} "$dst/"
install -Dm644 "$app/desktop/atomic-updater.png" "$dst/desktop/atomic-updater.png"
install -m 755 "$recipe" "$dst/build-suite.sh"
install -m 755 "$app/stage.sh" "$dst/stage.sh"
cat > "$tree/release/bin/local.atomic.Updater" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec python3 -B "$root/Applications/Updater/atomic_updater.py" "$@"
LAUNCH
chmod 755 "$tree/release/bin/local.atomic.Updater"
cat > "$tree/system/applications/local.atomic.Updater.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=ATOMIC Updater
Comment=Build and publish updates from the ATOMIC repository
Exec=/usr/local/lib/atomic-suite/current/bin/local.atomic.Updater
TryExec=/usr/local/lib/atomic-suite/current/bin/local.atomic.Updater
Icon=/usr/local/lib/atomic-suite/current/Applications/Updater/desktop/atomic-updater.png
Terminal=false
StartupNotify=true
StartupWMClass=local.atomic.Updater
Categories=System;
ENTRY
desktop-file-validate "$tree/system/applications/local.atomic.Updater.desktop"
