#!/usr/bin/env bash
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
out_dir="${1:-$repo/build/atomic-repo}"

command -v rpmbuild >/dev/null || { printf 'rpmbuild is required (dnf install rpm-build)\n' >&2; exit 1; }
command -v createrepo_c >/dev/null || { printf 'createrepo_c is required (dnf install createrepo_c)\n' >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

printf 'Building atomic-fedora-dependencies\n'
mkdir -p -- "$work/rpmbuild"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
rpmbuild -bb \
    --define "_topdir $work/rpmbuild" \
    "$repo/packaging/atomic-fedora-dependencies.spec"

mkdir -p -- "$out_dir"
cp -v "$work"/rpmbuild/RPMS/noarch/atomic-fedora-dependencies-*.noarch.rpm "$out_dir/"

# Vendored RPM Fusion release packages (see packaging/vendor/ and
# packaging/README.md). Publishing them here lets dnf resolve
# rpmfusion-*-release from the ATOMIC repository even on machines
# whose atomic.repo predates its RPM Fusion sections, or where RPM
# Fusion was removed. They are re-signed with the ATOMIC key below
# (in addition to their RPM Fusion signature) so the ATOMIC
# repository's gpgcheck accepts them; payloads are unchanged.
cp -v "$repo"/packaging/vendor/rpmfusion-*-release-*.noarch.rpm "$out_dir/"

# shellcheck source=signing.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/signing.sh"

atomic_sign_rpms "$out_dir"/atomic-fedora-dependencies-*.noarch.rpm
atomic_resign_rpms "$out_dir"/rpmfusion-*-release-*.noarch.rpm

printf 'Updating repository metadata in %s\n' "$out_dir"
createrepo_c "$out_dir"

atomic_sign_metadata "$out_dir/repodata/repomd.xml.asc" "$out_dir/repodata/repomd.xml"

printf '\nRepository contents:\n'
ls -lh "$out_dir"
printf '\nPublish: push the contents of %s to the gh-pages branch (see packaging/README.md).\n' "$out_dir"
