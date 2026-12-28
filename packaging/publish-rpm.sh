#!/usr/bin/env bash
# Build the ATOMIC suite locally, sign the RPM, upload it as a GitHub
# Release asset, and publish signed repository metadata to gh-pages.
# Fast local alternative to the GitHub Actions workflow (same outputs).
#
# Usage: packaging/publish-rpm.sh [--dry-run] [stage-dir]
# Signing defaults to the key and passphrase file in ~/Google Drive/ATOMIC;
# override with ATOMIC_REPO_GPG_KEY_ID / ATOMIC_REPO_GPG_PASSPHRASE_FILE.
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
dry_run=0
stage=""
for arg in "$@"; do
    case "$arg" in
        --dry-run) dry_run=1 ;;
        *) stage="$arg" ;;
    esac
done
[[ -n "$stage" ]] || stage="$(mktemp -d /tmp/atomic-stage-XXXXXXXX)"
built_stage=0
[[ -d "$stage" ]] || built_stage=1

export ATOMIC_REPO_GPG_KEY_ID="${ATOMIC_REPO_GPG_KEY_ID:-3193BD3AEF0BFB8C}"
passphrase_default="$HOME/Google Drive/ATOMIC/atomic-signing-passphrase.txt"
if [[ -z "${ATOMIC_REPO_GPG_PASSPHRASE_FILE:-}" && -f "$passphrase_default" ]]; then
    export ATOMIC_REPO_GPG_PASSPHRASE_FILE="$passphrase_default"
fi
command -v gh >/dev/null || { printf 'gh is required (already authenticated: gh auth status)\n' >&2; exit 1; }
gh auth status >/dev/null 2>&1 || { printf 'not logged in: run gh auth login first\n' >&2; exit 1; }

if [[ $built_stage == 1 || ! -d "$stage/release" ]]; then
    printf 'Building suite into %s\n' "$stage"
    "$repo/scripts/build-suite.sh" "$stage"
fi

out_dir="$(mktemp -d /tmp/atomic-rpm-XXXXXXXX)"
pages_dir="$(mktemp -d /tmp/atomic-pages-XXXXXXXX)"
meta_dir="$(mktemp -d /tmp/atomic-meta-XXXXXXXX)"
cleanup() { rm -rf -- "$out_dir" "$pages_dir" "$meta_dir"; }
trap cleanup EXIT

printf 'Building signed RPM\n'
"$repo/packaging/build-rpm.sh" "$stage" "$out_dir"
rpm_file="$(echo "$out_dir"/atomic-desktop-*.x86_64.rpm)"
version_release="$(rpm -qp --queryformat '%{VERSION}-%{RELEASE}' "$rpm_file")"
revision="$(git -c safe.directory="$repo" -C "$repo" rev-parse --short HEAD)"
tag="atomic-desktop-$version_release-$revision"
asset_base="https://github.com/Lamothe/atomic/releases/download/$tag"
printf 'RPM %s\nRelease tag %s\n' "$rpm_file" "$tag"
rpm -qpi "$rpm_file" 2>/dev/null | grep -i signature || true

if [[ $dry_run == 1 ]]; then
    printf 'Dry run: skipping release upload and gh-pages publish.\n'
    exit 0
fi

printf 'Publishing GitHub Release %s\n' "$tag"
if gh release view "$tag" -R Lamothe/atomic >/dev/null 2>&1; then
    gh release delete "$tag" -R Lamothe/atomic --yes --cleanup-tag
fi
gh release create "$tag" "$rpm_file" -R Lamothe/atomic \
    --title "ATOMIC Desktop $version_release" \
    --notes "ATOMIC Desktop suite RPM built locally on Mercury from $revision. Repository metadata: https://lamothe.github.io/atomic/atomic-desktop/"

printf 'Publishing signed metadata to gh-pages\n'
cp "$rpm_file" "$meta_dir/"
createrepo_c --location-prefix="$asset_base/" "$meta_dir"
"$repo/packaging/add-desktop-updateinfo.sh" "$rpm_file" "$meta_dir/repodata"
rm -f "$meta_dir"/*.rpm
git clone --quiet --branch gh-pages git@github.com:Lamothe/atomic.git "$pages_dir/pages"
rm -rf "$pages_dir/pages/atomic-desktop/repodata" \
       "$pages_dir/pages"/atomic-desktop-*.x86_64.rpm
mkdir -p "$pages_dir/pages/atomic-desktop"
cp -a "$meta_dir/repodata" "$pages_dir/pages/atomic-desktop/"
cp "$repo/packaging/RPM-GPG-KEY-atomic" "$repo"/packaging/RPM-GPG-KEY-rpmfusion-*-fedora-* "$repo/packaging/atomic.repo" "$pages_dir/pages/"
# shellcheck source=signing.sh
source "$repo/packaging/signing.sh"
atomic_sign_metadata "$pages_dir/pages/atomic-desktop/repodata/repomd.xml.asc" \
    "$pages_dir/pages/atomic-desktop/repodata/repomd.xml"
cd "$pages_dir/pages"
git config user.name "Michael Lamothe"
git config user.email "freehand@local.invalid"
git add -A
if git diff --cached --quiet; then
    printf 'No metadata changes to publish.\n'
else
    git commit -qm "Publish ATOMIC Desktop metadata from $revision (local build)"
    git push origin gh-pages
fi

printf 'Deleting superseded releases\n'
old_tags="$(gh release list -R Lamothe/atomic --limit 100 --json tagName --jq '.[].tagName' | \
    grep '^atomic-desktop-' | tail -n +3 | grep -v "^$tag$" || true)"
if [[ -n "$old_tags" ]]; then
    printf '%s\n' "$old_tags" | while read -r old_tag; do
        gh release delete "$old_tag" -R Lamothe/atomic --yes --cleanup-tag || true
    done
fi
printf 'Published %s\n' "$tag"
