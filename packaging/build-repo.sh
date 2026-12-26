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

signing_args=()
if [[ -n "${ATOMIC_REPO_GPG_KEY_ID:-}" ]]; then
    printf 'Signing packages with key %s\n' "$ATOMIC_REPO_GPG_KEY_ID"
    if [[ -n "${ATOMIC_REPO_GPG_PASSPHRASE_FILE:-}" ]]; then
        signing_args=(--pinentry-mode loopback --passphrase-file "$ATOMIC_REPO_GPG_PASSPHRASE_FILE")
        # Let rpmsign (which drives gpg-agent) reuse the passphrase.
        keygrip="$(gpg --batch --with-colons --with-keygrip --list-secret-keys "$ATOMIC_REPO_GPG_KEY_ID" | awk -F: '$1 == "grp" {print $10; exit}')"
        preset_passphrase=""
        for candidate in "$(command -v gpg-preset-passphrase || true)" \
            /usr/bin/gpg-preset-passphrase \
            /usr/libexec/gpg-preset-passphrase \
            /usr/lib/gnupg/gpg-preset-passphrase; do
            if [[ -x "$candidate" ]]; then
                preset_passphrase="$candidate"
                break
            fi
        done
        [[ -n "$preset_passphrase" ]] || { printf 'gpg-preset-passphrase not found on this system\n' >&2; exit 1; }
        "$preset_passphrase" --preset --passphrase "$(<"$ATOMIC_REPO_GPG_PASSPHRASE_FILE")" "$keygrip"
    fi
    rpmsign --addsign --key-id "$ATOMIC_REPO_GPG_KEY_ID" "$out_dir"/atomic-fedora-dependencies-*.noarch.rpm
else
    printf 'WARNING: packages are unsigned. Set ATOMIC_REPO_GPG_KEY_ID to sign them.\n' >&2
fi

printf 'Updating repository metadata in %s\n' "$out_dir"
createrepo_c "$out_dir"

if [[ -n "${ATOMIC_REPO_GPG_KEY_ID:-}" ]]; then
    printf 'Signing repository metadata\n'
    gpg --batch --yes --detach-sign --armor "${signing_args[@]}" \
        --output "$out_dir/repodata/repomd.xml.asc" "$out_dir/repodata/repomd.xml"
fi

printf '\nRepository contents:\n'
ls -lh "$out_dir"
printf '\nPublish: push the contents of %s to the gh-pages branch (see packaging/README.md).\n' "$out_dir"
