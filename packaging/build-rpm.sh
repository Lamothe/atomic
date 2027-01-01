#!/usr/bin/env bash
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
stage_arg="${1:?Pass the staging tree path produced by scripts/build-suite.sh}"
stage="$(cd -- "$stage_arg" && pwd)"
shift

# Optional output directory and --only <target|package> for a
# single-package build (for example --only files or --only atomic-files).
out_dir="$repo/build/atomic-repo"
have_out=0
only="${ATOMIC_RPM_ONLY:-}"
while (( $# )); do
    case "$1" in
        --only)
            [[ $# -ge 2 ]] || { printf 'Pass a target after --only (for example: --only files).\n' >&2; exit 2; }
            only="$2"; shift 2 ;;
        --only=*) only="${1#--only=}"; shift ;;
        -*) printf 'Unknown option: %s\n' "$1" >&2; exit 2 ;;
        *)
            [[ "$have_out" == 0 ]] || { printf 'Pass at most one output directory.\n' >&2; exit 2; }
            out_dir="$1"; have_out=1; shift ;;
    esac
done

test -d "$stage/release" || { printf 'No release payload under %s\n' "$stage" >&2; exit 1; }
test -d "$stage/system" || { printf 'No system files under %s\n' "$stage" >&2; exit 1; }
command -v rpmbuild >/dev/null || { printf 'rpmbuild is required (dnf install rpm-build)\n' >&2; exit 1; }
command -v createrepo_c >/dev/null || { printf 'createrepo_c is required (dnf install createrepo_c)\n' >&2; exit 1; }

# Resolve a build target (files) or package name (atomic-files) through
# the Manager target manifest, which owns the target-to-package mapping.
if [[ -n "$only" ]]; then
    if [[ "$only" == desktop || "$only" == atomic-desktop ]]; then
        package_id=atomic-desktop
    else
        targets_tsv="$repo/Applications/Manager/targets.tsv"
        package_id="$(awk -F '\t' -v x="$only" '$1 == x || $3 == x { print $3; exit }' "$targets_tsv")"
    fi
    if [[ -z "$package_id" || "$package_id" == "-" ]]; then
        printf 'Unknown application for --only: %s (expected a target such as files or atomic-files)\n' "$only" >&2
        exit 2
    fi
    only="$package_id"
fi

# A native single-package stage (such as Files) has no Electron payload to
# version; the selected package does not reference the Electron ABI.
if [[ -f "$stage/release/electron/version" ]]; then
    electron_version="$(<"$stage/release/electron/version")"
    [[ "$electron_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || {
        printf 'Unexpected staged Electron version: %s\n' "$electron_version" >&2; exit 1;
    }
elif [[ -z "$only" ]]; then
    printf 'No staged Electron version under %s\n' "$stage/release/electron" >&2; exit 1;
else
    electron_version="0.0.0"
fi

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

if [[ -n "$only" ]]; then
    printf 'Building %s RPM %s from %s\n' "$only" "$version" "$stage"
else
    printf 'Building ATOMIC RPMs %s from %s\n' "$version" "$stage"
fi
mkdir -p -- "$work/rpmbuild"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
rpm_defines=(
    --define "_topdir $work/rpmbuild"
    --define "atomic_stage $stage"
    --define "atomic_packaging $repo/packaging"
    --define "atomic_electron_version $electron_version"
    --define "atomic_boot_splash $repo/Desktop/BootSplash"
    --define "atomic_version $version"
)
if [[ -n "$only" ]]; then
    rpm_defines+=(--define "atomic_only $only")
fi
rpmbuild -bb "${rpm_defines[@]}" "$repo/packaging/atomic-desktop.spec"

built_rpms=("$work"/rpmbuild/RPMS/x86_64/atomic-*-[0-9]*.x86_64.rpm)
if [[ -n "$only" ]]; then
    expected=("$only")
else
    expected=(atomic-desktop atomic-electron)
    while IFS=$'\t' read -r target label id; do
        [[ "$id" == - ]] || expected+=("$id")
    done < "$repo/Applications/Manager/targets.tsv"
fi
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
if [[ -n "$only" ]]; then
    anchor_rpm="${rpms[0]}"
else
    desktop=("$out_dir"/atomic-desktop-[0-9]*.x86_64.rpm)
    anchor_rpm="${desktop[0]}"
fi

# shellcheck source=signing.sh
source "$repo/packaging/signing.sh"
atomic_sign_rpms "${rpms[@]}"

printf 'Updating repository metadata in %s\n' "$out_dir"
createrepo_c "$out_dir"
"$repo/packaging/add-desktop-updateinfo.sh" "$anchor_rpm" "$out_dir/repodata" "${rpms[@]}"
atomic_sign_metadata "$out_dir/repodata/repomd.xml.asc" "$out_dir/repodata/repomd.xml"
