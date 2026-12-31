#!/usr/bin/env bash
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
stage="${1:?Pass the staging tree path produced by scripts/build-suite.sh}"
stage="$(cd -- "$stage" && pwd)"
out_dir="${2:-$repo/build/atomic-repo}"

test -d "$stage/release" || { printf 'No release payload under %s\n' "$stage" >&2; exit 1; }
test -d "$stage/system" || { printf 'No system files under %s\n' "$stage" >&2; exit 1; }
command -v rpmbuild >/dev/null || { printf 'rpmbuild is required (dnf install rpm-build)\n' >&2; exit 1; }
command -v createrepo_c >/dev/null || { printf 'createrepo_c is required (dnf install createrepo_c)\n' >&2; exit 1; }

electron_version="$(<"$stage/release/electron/version")"
[[ "$electron_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || {
    printf 'Unexpected staged Electron version: %s\n' "$electron_version" >&2; exit 1;
}

# Version: build timestamp first (so later builds always sort newer under
# RPM EVR rules, unlike a bare hex SHA suffix), plus short source revision.
version="$(date +%Y%m%d%H%M)"
if [[ -n "${ATOMIC_RPM_REVISION:-}" ]]; then
    version="$version.${ATOMIC_RPM_REVISION:0:7}"
elif [[ -f "$stage/release/.revision" ]]; then
    revision="$(tr -d '[:space:]' < "$stage/release/.revision")"
    version="$version.${revision:0:7}"
elif revision="$(git -c safe.directory="$repo" -C "$repo" rev-parse --short HEAD 2>/dev/null)"; then
    version="$version.$revision"
fi

# Every staged desktop entry must launch by absolute path: the compositor
# taskbar spawns pinned apps with its own minimal PATH (no ~/.local/bin),
# so a bare command name fails silently at click time (atomic-browser did).
for desktop in "$stage"/system/applications/*.desktop; do
    [[ -e "$desktop" ]] || continue
    exec_line="$(grep -m1 '^Exec=' "$desktop" | cut -d= -f2-)"
    token="${exec_line%% *}"
    case "$token" in
        /*) ;;
        *) printf 'Desktop file %s has a non-absolute Exec: %s\n' "$desktop" "$exec_line" >&2; exit 1 ;;
    esac
    for root in /usr/local/lib/atomic-suite/current /usr/lib/atomic-suite/current; do
        if [[ "$token" == "$root"/* ]]; then
            rel="${token#"$root"/}"
            [[ -x "$stage/release/$rel" ]] || { printf 'Desktop file %s Exec target missing from payload: %s\n' "$desktop" "$token" >&2; exit 1; }
        fi
    done
done

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

printf 'Building ATOMIC RPMs %s from %s\n' "$version" "$stage"
mkdir -p -- "$work/rpmbuild"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
rpmbuild -bb \
    --define "_topdir $work/rpmbuild" \
    --define "atomic_stage $stage" \
    --define "atomic_packaging $repo/packaging" \
    --define "atomic_electron_version $electron_version" \
    --define "atomic_boot_splash $repo/Desktop/BootSplash" \
    --define "atomic_version $version" \
    "$repo/packaging/atomic-desktop.spec"

built_rpms=("$work"/rpmbuild/RPMS/x86_64/atomic-*-[0-9]*.x86_64.rpm)
expected=(atomic-desktop atomic-electron)
while IFS=$'\t' read -r target label id; do
    [[ "$id" == - ]] || expected+=("$id")
done < "$repo/Applications/Updater/targets.tsv"
actual=()
for rpm_file in "${built_rpms[@]}"; do
    actual+=("$(rpm -qp --qf '%{NAME}' "$rpm_file")")
    if rpm -qp --provides "$rpm_file" | grep -E "^lib[^ ]+[.]so"; then
        printf "Private library leaked from %s\n" "$rpm_file" >&2
        exit 1
    fi
done
diff -u <(printf '%s\n' "${expected[@]}" | sort) <(printf '%s\n' "${actual[@]}" | sort)
mkdir -p -- "$out_dir"
if compgen -G "$out_dir/*.rpm" > /dev/null; then
    printf 'Choose an output directory without existing RPMs: %s\n' "$out_dir" >&2
    exit 1
fi
cp -v "${built_rpms[@]}" "$out_dir/"
rpms=("$out_dir"/atomic-*.rpm)
desktop=("$out_dir"/atomic-desktop-[0-9]*.x86_64.rpm)

# shellcheck source=signing.sh
source "$repo/packaging/signing.sh"
atomic_sign_rpms "${rpms[@]}"

printf 'Updating repository metadata in %s\n' "$out_dir"
createrepo_c "$out_dir"
"$repo/packaging/add-desktop-updateinfo.sh" "${desktop[0]}" "$out_dir/repodata" "${rpms[@]}"
atomic_sign_metadata "$out_dir/repodata/repomd.xml.asc" "$out_dir/repodata/repomd.xml"
