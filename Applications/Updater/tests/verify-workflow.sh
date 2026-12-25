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
printf 'fixture\tATOMIC Fixture\tatomic-fixture\nupdater\tATOMIC Updater\tatomic-updater\n' > "$source/$targets"
cp "$source/$targets" "$work/assets/targets.tsv"
cat > "$source/scripts/build-suite.sh" <<'BUILD'
#!/usr/bin/env bash
set -euo pipefail
repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ "$1" = --selective-targets-version ]]; then
    if [[ -f "$repo/workflow-version" ]]; then cat "$repo/workflow-version"; else echo 2; fi
    exit
fi
mkdir -p "$1/release/bin" "$1/system/applications"
for target in "${@:2}"; do
    [[ $target = fixture || $target = updater ]]
    case $target in
        fixture) label='ATOMIC Fixture' ;;
        updater) label='ATOMIC Updater' ;;
    esac
    install -m755 /dev/null "$1/release/bin/atomic-$target"
    if [[ $target = updater ]]; then
        # Stand in for the staged launcher: run the real CLI with the fixture assets.
        printf '#!/usr/bin/env bash\nexec dotnet %q %q "$@"\n' "$FIXTURE_UPDATER_DLL" "$FIXTURE_ASSETS" > "$1/release/bin/atomic-updater"
        chmod 755 "$1/release/bin/atomic-updater"
    fi
    cat > "$1/system/applications/atomic-$target.desktop" <<ENTRY
[Desktop Entry]
Type=Application
Name=$label
Exec=/usr/local/lib/atomic-suite/current/bin/atomic-$target
TryExec=/usr/local/lib/atomic-suite/current/bin/atomic-$target
ENTRY
done
BUILD
chmod +x "$source/scripts/build-suite.sh"
git -C "$source" init -q -b main
git -C "$source" add .
commit() { git -C "$source" -c user.name=Test -c user.email=test@localhost commit -qam "$1"; }
commit 'Initial fixture'
initial="$(git -C "$source" rev-parse HEAD)"
project="$app/src/Atomic.Updater"
dotnet build "$project" --nologo
export FIXTURE_UPDATER_DLL="$project/bin/Debug/net10.0/Atomic.Updater.dll"
export FIXTURE_ASSETS="$work/assets"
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
sed -i '/^mkdir -p/a exit 42' "$source/scripts/build-suite.sh"
commit 'Broken recipe'
if cli update fixture; then echo 'Broken recipe unexpectedly accepted' >&2; exit 1; fi
[[ $(readlink "$root/current") = "$second" ]]
git -C "$source" checkout "$next" -- scripts/build-suite.sh
commit 'Fixed recipe'
cli update fixture
[[ ! -e "$first" && -d "$second" ]]
# A future workflow version must not lock the user out: the old Updater
# bootstraps the fetched Updater and hands over to it.
printf '999\n' > "$source/workflow-version"
git -C "$source" add workflow-version
commit 'Future workflow version'
future="$(git -C "$source" rev-parse HEAD)"
cli update --all --revision "$future" > "$work/bootstrap.log" 2>&1 || { cat "$work/bootstrap.log" >&2; exit 1; }
grep -F "Restarting the update with the newer ATOMIC Updater." "$work/bootstrap.log"
[[ $(cat "$root/current/fixture/.revision") = "$future" ]]
[[ -x "$root/current/updater/bin/atomic-updater" ]]
echo 'PASS: updater checks, publishes, rejects stale or broken builds, prunes superseded releases, and bootstraps across workflow versions' 
