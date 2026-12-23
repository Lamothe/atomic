#!/usr/bin/env bash
set -euo pipefail
cd -- "${1:?Pass the app source directory.}"
# Download the locked Electron release with its packaged checksums. Use Fedora's
# unzip because the native npm extractor can fault on older x86 CPUs.
architecture=$(node -p 'process.arch')
version=$(node -p 'require("./node_modules/electron/package.json").version')
key="electron-v$version-linux-$architecture.zip"
checksum=$(node -p 'require("./node_modules/electron/checksums.json")[process.argv[1]]' "$key")
[[ $checksum =~ ^[a-f0-9]{64}$ ]]
archive=$(node --input-type=commonjs - <<'NODE'
const { createRequire } = require('node:module');
const electronRequire = createRequire(require.resolve('./node_modules/electron/package.json'));
const { downloadArtifact } = electronRequire('@electron/get');
const { version } = electronRequire('./package.json');
downloadArtifact({ version, artifactName: 'electron',
    platform: 'linux', arch: process.arch,
    checksums: electronRequire('./checksums.json') })
    .then(archive => console.log(archive))
    .catch(error => { console.error(error); process.exitCode = 1; });
NODE
)
printf '%s  %s\n' "$checksum" "$archive" | sha256sum --check
package=node_modules/electron
work=$(mktemp -d "$package/.atomic-electron-XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
unzip -q "$archive" -d "$work/dist"
test -x "$work/dist/electron"
[[ $(cat "$work/dist/version") == "$version" ]]
if [[ -f "$work/dist/electron.d.ts" ]]; then
    mv -f -- "$work/dist/electron.d.ts" "$package/electron.d.ts"
fi
rm -rf -- "$package/dist"
mv -T -- "$work/dist" "$package/dist"
printf 'electron' > "$package/path.txt"
