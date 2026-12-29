#!/usr/bin/env bash
set -euo pipefail

app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
tree="$1"
release="$tree/release"
id=atomic-images
destination="$release/Applications/Images"
install_root=/usr/local/lib/atomic-suite/current

mkdir -p "$destination" "$release/bin" "$tree/system/applications"
dotnet publish "$app/src/Atomic.Images/Atomic.Images.csproj" \
    -c Release -r linux-x64 -o "$destination" --nologo -m:1
test -x "$destination/Atomic.Images"
install -m 644 "$app/desktop/$id.svg" "$destination/$id.svg"

cat > "$release/bin/$id" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/Images/Atomic.Images" "$@"
LAUNCH
chmod 755 "$release/bin/$id"
cat > "$tree/system/applications/$id.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=Images
Comment=View images, capture screenshots, highlight and redact
Exec=$install_root/bin/$id %F
TryExec=$install_root/bin/$id
Icon=$install_root/Applications/Images/$id.svg
Terminal=false
StartupNotify=true
StartupWMClass=atomic.images
Categories=Graphics;Viewer;
MimeType=image/png;image/jpeg;image/webp;image/gif;image/bmp;image/tiff;
ENTRY
desktop-file-validate "$tree/system/applications/$id.desktop"
