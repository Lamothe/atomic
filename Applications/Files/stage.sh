#!/usr/bin/env bash
set -euo pipefail

app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="$1"
release="$tree/release"
id=atomic-files
destination="$release/Applications/Files"
install_root=/usr/local/lib/atomic-suite/current

mkdir -p "$destination" "$release/bin" "$tree/system/applications"
dotnet publish "$app/src/Atomic.Files/Atomic.Files.csproj" \
    -c Release -r linux-x64 -o "$destination" --nologo -m:1
test -x "$destination/Atomic.Files"
install -m 644 "$app/desktop/atomic-files.png" "$destination/atomic-files.png"

cat > "$release/bin/$id" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/Files/Atomic.Files" "$@"
LAUNCH
chmod 755 "$release/bin/$id"
cat > "$tree/system/applications/$id.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=Files
Comment=Browse files and network shares
Exec=$install_root/bin/$id %U
TryExec=$install_root/bin/$id
Icon=$install_root/Applications/Files/atomic-files.png
Terminal=false
StartupNotify=true
StartupWMClass=atomic.files
Categories=System;FileTools;FileManager;
MimeType=inode/directory;
ENTRY
desktop-file-validate "$tree/system/applications/$id.desktop"

cat > "$tree/system/applications/atomic-google-drive.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=Google Drive
Comment=Browse Google Drive in ATOMIC Files
Exec=$install_root/bin/$id --google-drive
TryExec=$install_root/bin/$id
Icon=folder-remote
Terminal=false
StartupNotify=true
StartupWMClass=atomic.files
Categories=System;FileTools;
ENTRY
desktop-file-validate "$tree/system/applications/atomic-google-drive.desktop"
