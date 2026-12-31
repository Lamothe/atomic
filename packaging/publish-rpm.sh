#!/usr/bin/env bash
# Build, sign and publish the split ATOMIC RPM set. Leave the monolithic
# repository and release assets intact until existing machines opt in.
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
dry_run=0
stage=""
for arg in "$@"; do
    case "$arg" in
        --dry-run) dry_run=1 ;;
        -*) printf 'Unknown option: %s\n' "$arg" >&2; exit 2 ;;
        *) [[ -z "$stage" ]] || { printf 'Pass at most one stage directory.\n' >&2; exit 2; }; stage="$arg" ;;
    esac
done

export ATOMIC_REPO_GPG_KEY_ID="${ATOMIC_REPO_GPG_KEY_ID:-3193BD3AEF0BFB8C}"
if [[ -t 0 ]]; then export GPG_TTY="$(tty)"; fi
if [[ "$dry_run" == 0 ]]; then
    command -v gh >/dev/null || { printf 'gh is required.\n' >&2; exit 1; }
    gh auth status >/dev/null 2>&1 || { printf 'Not logged in: run gh auth login first.\n' >&2; exit 1; }
fi

work="$(mktemp -d "${TMPDIR:-/var/tmp}/atomic-publish-XXXXXXXX")"
trap 'rm -rf -- "$work"' EXIT
stage="${stage:-$work/stage}"
out_dir="$work/rpms"
if [[ ! -d "$stage/release" ]]; then
    printf 'Building suite into %s\n' "$stage"
    "$repo/scripts/build-suite.sh" "$stage"
fi

"$repo/packaging/build-rpm.sh" "$stage" "$out_dir"
rpms=("$out_dir"/atomic-*.rpm)
desktop=("$out_dir"/atomic-desktop-[0-9]*.x86_64.rpm)
version_release="$(rpm -qp --queryformat '%{VERSION}-%{RELEASE}' "${desktop[0]}")"
version="${version_release%%-*}"
revision="${version##*.}"
tag="atomic-rpms-$version_release"
asset_base="https://github.com/Lamothe/atomic/releases/download/$tag"
printf 'Release tag: %s (%s RPMs)\n' "$tag" "${#rpms[@]}"

if [[ "$dry_run" == 1 ]]; then
    printf 'Dry run: skipping release upload and Pages publish.\n'
    exit 0
fi

# Never delete a release that published metadata might still reference.
# If a tag already exists, rerun the build with a fresh version instead.
source_commit="$(git -C "$repo" rev-parse --verify "$revision^{commit}")"
gh release create "$tag" "${rpms[@]}" --target "$source_commit" -R Lamothe/atomic \
    --title "ATOMIC RPMs $version_release" \
    --notes "ATOMIC Desktop and optional app RPMs built from $revision. Repository metadata: https://lamothe.github.io/atomic/atomic-rpms/"

printf 'Publishing signed metadata to gh-pages\n'
meta_dir="$work/meta"
mkdir -p "$meta_dir"
cp "${rpms[@]}" "$meta_dir/"
createrepo_c --location-prefix="$asset_base/" "$meta_dir"
"$repo/packaging/add-desktop-updateinfo.sh" "${desktop[0]}" "$meta_dir/repodata" "${rpms[@]}"
pages="$work/pages"
git clone --quiet --branch gh-pages "${ATOMIC_PAGES_REMOTE:-git@github.com:Lamothe/atomic.git}" "$pages"
rm -rf "$pages/atomic-rpms/repodata"
mkdir -p "$pages/atomic-rpms"
cp -a "$meta_dir/repodata" "$pages/atomic-rpms/"
cp "$repo/packaging/RPM-GPG-KEY-atomic" "$repo"/packaging/RPM-GPG-KEY-rpmfusion-*-fedora-* "$repo/packaging/atomic.repo" "$pages/"
# shellcheck source=signing.sh
source "$repo/packaging/signing.sh"
atomic_sign_metadata "$pages/atomic-rpms/repodata/repomd.xml.asc" "$pages/atomic-rpms/repodata/repomd.xml"
cd "$pages"
git config user.name "${ATOMIC_PUBLISH_NAME:-Michael Lamothe}"
git config user.email "${ATOMIC_PUBLISH_EMAIL:-freehand@local.invalid}"
git add -A
git commit -qm "Publish ATOMIC RPM metadata from $revision"
git push origin gh-pages
printf 'Published %s\n' "$tag"
