#!/usr/bin/env bash
set -euo pipefail

target="$1"
engine="$(rpm -q --qf '%{VERSION}' CuraEngine)"
resources=/usr/share/cura/resources
scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT

definitions=(creality_ender5 creality_base fdmprinter fdmextruder)
if [[ "$(rpm -q --qf '%{VERSION}' cura 2>/dev/null || true)" != "$engine" ]]; then
    # Fetch just the profile data. Keeping CuraEngine explicit in DNF means
    # the GUI package is unrelated to the installed Slicer.
    dnf download --destdir "$scratch" --arch noarch "cura-$engine"
    packages=("$scratch"/cura-*.noarch.rpm)
    [[ -f "${packages[0]}" && ${#packages[@]} == 1 ]]
    paths=(./usr/share/cura/resources/extruders/creality_base_extruder_0.def.json ./usr/share/licenses/cura/LICENSE)
    for definition in "${definitions[@]}"; do
        paths+=("./usr/share/cura/resources/definitions/$definition.def.json")
    done
    (
        cd "$scratch"
        # cpio stops at the archive trailer. Drain any remaining padding so
        # rpm2cpio can finish and pipefail still reports real extraction errors.
        rpm2cpio "${packages[0]}" | { cpio -idm --quiet "${paths[@]}" && cat >/dev/null; }
    )
    resources="$scratch/usr/share/cura/resources"
fi
mkdir -p "$target/definitions" "$target/extruders"
for definition in "${definitions[@]}"; do
    install -m 644 "$resources/definitions/$definition.def.json" "$target/definitions/"
done
install -m 644 "$resources/extruders/creality_base_extruder_0.def.json" "$target/extruders/"
install -m 644 "${resources%/share/cura/resources}/share/licenses/cura/LICENSE" "$target/LICENSE"
