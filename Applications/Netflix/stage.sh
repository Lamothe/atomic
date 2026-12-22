#!/usr/bin/env bash
set -euo pipefail
app=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
release="${1:?Pass the release directory.}"
dst="$release/Applications/Netflix"

"$app/setup-runtime"
source "$app/runtime.sh"
mkdir -p "$dst/desktop" "$release/bin"
install -m 755 "$app/launch-atomic" "$dst/"
install -m 644 "$app/"{main.cjs,navigation.cjs,runtime.sh} "$dst/"
install -m 644 "$app/desktop/atomic-netflix.png" "$dst/desktop/"
cp -a -- "$runtime" "$dst/runtime"

cat > "$release/bin/local.atomic.Netflix" <<'LAUNCH'
#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
exec "$root/Applications/Netflix/launch-atomic"
LAUNCH
chmod 755 "$release/bin/local.atomic.Netflix"
