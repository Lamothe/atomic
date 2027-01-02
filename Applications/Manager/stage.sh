#!/usr/bin/env bash
set -euo pipefail

app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="${1:?Pass the staging tree path.}"
dst="$tree/release/Applications/Manager"

mkdir -p "$dst" "$tree/release/bin" "$tree/system/applications"
project="$app/src/Atomic.Manager/Atomic.Manager.csproj"
if [[ -f "$project" ]]; then
    dotnet publish "$project" -c Release -r linux-x64 -o "$dst/ui" --nologo -m:1
else
    # An installed copy can register its own bundled UI without the source tree.
    mkdir -p "$dst/ui"
    cp -a "$app/ui/." "$dst/ui/"
fi
test -x "$dst/ui/Atomic.Manager"
touch "$dst/scheduler-provider-v1"
install -Dm644 "$app/desktop/atomic-manager.png" "$dst/desktop/atomic-manager.png"
install -m 755 "$app/stage.sh" "$dst/stage.sh"
cat > "$tree/release/bin/atomic-manager" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
assets="$root/Applications/Manager"
if [[ $# == 1 && ( "$1" == --system || "$1" == atomic-manager://system/ || "$1" == atomic-updater://system/ ) ]]; then
    exec "$assets/ui/Atomic.Manager" "$assets" system
fi
exec "$assets/ui/Atomic.Manager" "$assets" "$@"
LAUNCH
chmod 755 "$tree/release/bin/atomic-manager"
cat > "$tree/system/applications/atomic-manager.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=ATOMIC Manager
Comment=Update Fedora and ATOMIC packages on this computer or a fleet
Exec=/usr/local/lib/atomic-suite/current/bin/atomic-manager %u
TryExec=/usr/local/lib/atomic-suite/current/bin/atomic-manager
Icon=/usr/local/lib/atomic-suite/current/Applications/Manager/desktop/atomic-manager.png
Terminal=false
StartupNotify=true
StartupWMClass=atomic.manager
Categories=System;
ENTRY
desktop-file-validate "$tree/system/applications/atomic-manager.desktop"
