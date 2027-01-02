#!/usr/bin/env bash
set -euo pipefail
app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="${1:?Pass the staging tree path.}"
dst="$tree/release/Applications/Scheduler"
mkdir -p "$dst" "$tree/release/bin" "$tree/system/applications"
dotnet publish "$app/src/Atomic.Scheduler/Atomic.Scheduler.csproj" -c Release -r linux-x64 -o "$dst/ui" --nologo -m:1
install -Dm644 "$app/desktop/atomic-scheduler.svg" "$dst/desktop/atomic-scheduler.svg"
install -m644 "$app/desktop/atomic-scheduler.service" "$dst/desktop/atomic-scheduler.service"
cat > "$tree/release/bin/atomic-scheduler" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
export ATOMIC_SCHEDULER_ROOT="$root"
exec "$root/Applications/Scheduler/ui/Atomic.Scheduler" "$@"
LAUNCH
chmod 755 "$tree/release/bin/atomic-scheduler"
cat > "$tree/system/applications/atomic-scheduler.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=ATOMIC Scheduler
Comment=Edit ATOMIC schedules and see run history
Exec=/usr/local/lib/atomic-suite/current/bin/atomic-scheduler
TryExec=/usr/local/lib/atomic-suite/current/bin/atomic-scheduler
Icon=/usr/local/lib/atomic-suite/current/Applications/Scheduler/desktop/atomic-scheduler.svg
Terminal=false
StartupWMClass=atomic.scheduler
Categories=Utility;
ENTRY
desktop-file-validate "$tree/system/applications/atomic-scheduler.desktop"
