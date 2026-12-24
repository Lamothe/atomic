#!/usr/bin/env bash
# Test the C# updater on a local fixture, without changing the active suite.
set -euo pipefail
app="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export XDG_CACHE_HOME="$work/cache"
export XDG_DATA_HOME="$work/data with spaces"
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
source="$work/source"
targets=Applications/Updater/targets.tsv
mkdir -p "$source/scripts" "$source/${targets%/*}" "$work/assets"
printf 'fixture\tATOMIC Fixture\tatomic-fixture\n' > "$source/$targets"
cp "$source/$targets" "$work/assets/targets.tsv"
cat > "$source/scripts/build-suite.sh" <<'BUILD'
#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" = --selective-targets-version ]]; then echo 2; exit; fi
[[ "$2" = fixture ]]
mkdir -p "$1/release/bin" "$1/system/applications"
install -m755 /dev/null "$1/release/bin/atomic-fixture"
cat > "$1/system/applications/atomic-fixture.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=ATOMIC Fixture
Exec=/usr/local/lib/atomic-suite/current/bin/atomic-fixture
TryExec=/usr/local/lib/atomic-suite/current/bin/atomic-fixture
ENTRY
BUILD
chmod +x "$source/scripts/build-suite.sh"
git -C "$source" init -q -b main
git -C "$source" add .
commit() { git -C "$source" -c user.name=Test -c user.email=test@localhost commit -qam "$1"; }
commit 'Initial fixture'
initial="$(git -C "$source" rev-parse HEAD)"
project="$app/src/Atomic.Updater"
dotnet build "$project" --nologo
cli() { dotnet run --no-build --project "$project" -- "$work/assets" --remote "$source" "$@"; }
root="$XDG_DATA_HOME/atomic/updater"
cli update --all --revision "$initial"
first="$(readlink "$root/current")"
[[ $(cat "$root/current/fixture/.revision") = "$initial" ]]
desktop-file-validate "$XDG_DATA_HOME/applications/atomic-fixture.desktop"
grep -F "Exec=\"$root/current/fixture/bin/atomic-fixture\"" "$XDG_DATA_HOME/applications/atomic-fixture.desktop"
printf '\n# Test an updated recipe.\n' >> "$source/scripts/build-suite.sh"
commit 'Updated fixture'
next="$(git -C "$source" rev-parse HEAD)"
cli check --json > "$work/status.json"
grep -F '"state":"available"' "$work/status.json"
grep -F '"subject":"Updated fixture"' "$work/status.json"
if cli update fixture --revision "$initial"; then echo 'Stale revision unexpectedly accepted' >&2; exit 1; fi
[[ $(readlink "$root/current") = "$first" ]]
cli update fixture --revision "$next"
second="$(readlink "$root/current")"
[[ "$first" != "$second" && -d "$first" && $(cat "$root/current/fixture/.revision") = "$next" ]]
sed -i '/^\[\[ "\$2"/a exit 42' "$source/scripts/build-suite.sh"
commit 'Broken recipe'
if cli update fixture; then echo 'Broken recipe unexpectedly accepted' >&2; exit 1; fi
[[ $(readlink "$root/current") = "$second" ]]
git -C "$source" checkout "$next" -- scripts/build-suite.sh
commit 'Fixed recipe'
cli update fixture
[[ ! -e "$first" && -d "$second" ]]
echo 'PASS: updater checks, publishes, rejects stale or broken builds, and prunes superseded releases'
