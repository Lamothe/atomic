#!/usr/bin/env bash
set -euo pipefail

app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="${1:?Pass the staging tree path.}"
release="$tree/release"
id=atomic-terminal
destination="$release/Applications/Terminal"
install_root=/usr/local/lib/atomic-suite/current

mkdir -p "$destination" "$release/bin" "$tree/system/applications"
dotnet publish "$app/src/Atomic.Terminal/Atomic.Terminal.csproj" \
    -c Release --self-contained -o "$destination" --nologo -m:1
test -x "$destination/Atomic.Terminal"
install -m 644 "$app/desktop/atomic-terminal.svg" "$destination/"

cat > "$release/bin/$id" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/Terminal/Atomic.Terminal" "$@"
LAUNCH
chmod 755 "$release/bin/$id"
cat > "$tree/system/applications/$id.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=ATOMIC Terminal
Comment=Run commands in a terminal
Exec=$install_root/bin/$id
TryExec=$install_root/bin/$id
Icon=$install_root/Applications/Terminal/atomic-terminal.svg
Terminal=false
StartupNotify=true
StartupWMClass=local.atomic.Terminal
Categories=System;TerminalEmulator;
Keywords=terminal;shell;console;command line;
X-ExecArg=--
X-TerminalArgExec=--
X-TerminalArgTitle=--title
X-TerminalArgDir=--working-directory
Actions=NewWindow;NewTab;

[Desktop Action NewWindow]
Name=New Window
Exec=$install_root/bin/$id --new-window

[Desktop Action NewTab]
Name=New Tab
Exec=$install_root/bin/$id --tab
ENTRY
desktop-file-validate "$tree/system/applications/$id.desktop"
