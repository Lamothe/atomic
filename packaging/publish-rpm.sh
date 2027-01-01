#!/usr/bin/env bash
# Build, sign and publish the split ATOMIC RPM set. Leave the monolithic
# repository and release assets intact until existing machines opt in.
#
# --only <target|package> publishes one application RPM (for example Files
# as --only files or --only atomic-files): only that target is staged,
# built, signed and released, and its metadata entries are merged into the
# published repository so every other package keeps pointing at its
# existing release assets. Without --only the full suite is published.
set -euo pipefail
umask 022

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
dry_run=0
stage=""
only=""
while (( $# )); do
    case "$1" in
        --dry-run) dry_run=1; shift ;;
        --only)
            [[ $# -ge 2 ]] || { printf 'Pass a target after --only (for example: --only files).\n' >&2; exit 2; }
            only="$2"; shift 2 ;;
        --only=*) only="${1#--only=}"; shift ;;
        -*) printf 'Unknown option: %s\n' "$1" >&2; exit 2 ;;
        *)
            [[ -z "$stage" ]] || { printf 'Pass at most one stage directory.\n' >&2; exit 2; }
            stage="$1"; shift ;;
    esac
done

export ATOMIC_REPO_GPG_KEY_ID="${ATOMIC_REPO_GPG_KEY_ID:-3193BD3AEF0BFB8C}"
if [[ -t 0 ]]; then export GPG_TTY="$(tty)"; fi
if [[ "$dry_run" == 0 ]]; then
    command -v gh >/dev/null || { printf 'gh is required.\n' >&2; exit 1; }
    gh auth status >/dev/null 2>&1 || { printf 'Not logged in: run gh auth login first.\n' >&2; exit 1; }
fi

# resolve --only through the Manager target manifest, which owns the
# target-to-package mapping. only_target selects the staged build;
# only_package is the RPM that gets built and published.
only_target=""
only_package=""
if [[ -n "$only" ]]; then
    if [[ "$only" == desktop || "$only" == atomic-desktop ]]; then
        only_target=desktop
        only_package=atomic-desktop
    else
        targets_tsv="$repo/Applications/Manager/targets.tsv"
        only_package="$(awk -F '\t' -v x="$only" '$1 == x || $3 == x { print $3; exit }' "$targets_tsv")"
        only_target="$(awk -F '\t' -v x="$only" '$1 == x { print $1; exit }' "$targets_tsv")"
        if [[ -z "$only_target" ]]; then
            only_target="$(awk -F '\t' -v x="$only" '$3 == x { print $1; exit }' "$targets_tsv")"
        fi
    fi
    if [[ -z "$only_package" || "$only_package" == "-" || -z "$only_target" ]]; then
        printf 'Unknown application for --only: %s (expected a target such as files or atomic-files)\n' "$only" >&2
        exit 2
    fi
    command -v xmllint >/dev/null || { printf 'xmllint is required for --only publishing (dnf install libxml2)\n' >&2; exit 1; }
    printf 'Single-package publish: %s (%s)\n' "$only_target" "$only_package"
fi

work="$(mktemp -d "${TMPDIR:-/var/tmp}/atomic-publish-XXXXXXXX")"
trap 'rm -rf -- "$work"' EXIT
stage="${stage:-$work/stage}"
out_dir="$work/rpms"
if [[ ! -d "$stage/release" ]]; then
    printf 'Building suite into %s\n' "$stage"
    if [[ -n "$only" ]]; then
        "$repo/scripts/build-suite.sh" "$stage" "$only_target"
    else
        "$repo/scripts/build-suite.sh" "$stage"
    fi
fi

if [[ -n "$only" ]]; then
    "$repo/packaging/build-rpm.sh" "$stage" "$out_dir" --only "$only_package"
else
    "$repo/packaging/build-rpm.sh" "$stage" "$out_dir"
fi
rpms=("$out_dir"/atomic-*.rpm)
if [[ -n "$only" ]]; then
    anchor_rpm="${rpms[0]}"
else
    desktop=("$out_dir"/atomic-desktop-[0-9]*.x86_64.rpm)
    anchor_rpm="${desktop[0]}"
fi
version_release="$(rpm -qp --queryformat '%{VERSION}-%{RELEASE}' "$anchor_rpm")"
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
if [[ -n "$only" ]]; then
    gh release create "$tag" "${rpms[@]}" --target "$source_commit" -R Lamothe/atomic \
        --title "ATOMIC $only_package $version_release" \
        --notes "ATOMIC $only_package update built from $revision. Repository metadata: https://lamothe.github.io/atomic/atomic-rpms/"
else
    gh release create "$tag" "${rpms[@]}" --target "$source_commit" -R Lamothe/atomic \
        --title "ATOMIC RPMs $version_release" \
        --notes "ATOMIC Desktop and optional app RPMs built from $revision. Repository metadata: https://lamothe.github.io/atomic/atomic-rpms/"
fi

printf 'Publishing signed metadata to gh-pages\n'
pages="$work/pages"
git clone --quiet --branch gh-pages "${ATOMIC_PAGES_REMOTE:-git@github.com:Lamothe/atomic.git}" "$pages"
if [[ -n "$only" ]]; then
    # Generate single-package metadata under this release's tag directory
    # (so locations read .../download/<tag>/<rpm>), take update notes since
    # this package's previous published source revision, then merge its
    # entries into a copy of the published repodata. Other packages keep
    # their existing locations and stay untouched.
    prev_revision=""
    primary_href="$(xmllint --xpath "string(//*[local-name()='data' and @type='primary']/*[local-name()='location']/@href)" "$pages/atomic-rpms/repodata/repomd.xml")"
    case "$primary_href" in
        *.zst) zstdcat -- "$pages/atomic-rpms/$primary_href" > "$work/old-primary.xml" ;;
        *.gz) gzip -dc -- "$pages/atomic-rpms/$primary_href" > "$work/old-primary.xml" ;;
        *.bz2) bunzip2 -c -- "$pages/atomic-rpms/$primary_href" > "$work/old-primary.xml" ;;
        *.xz) xz -dc -- "$pages/atomic-rpms/$primary_href" > "$work/old-primary.xml" ;;
        *) cp -- "$pages/atomic-rpms/$primary_href" "$work/old-primary.xml" ;;
    esac
    prev_version="$(xmllint --xpath "string(//*[local-name()='package' and *[local-name()='name' and text()='${only_package}']]/*[local-name()='version']/@ver)" "$work/old-primary.xml")"
    if [[ -n "$prev_version" ]]; then
        candidate="${prev_version##*.}"
        if [[ "$candidate" =~ ^[0-9a-f]{7,40}$ ]]; then prev_revision="$candidate"; fi
    fi
    printf 'Merging %s %s into published metadata (previous source revision: %s)\n' \
        "$only_package" "$version_release" "${prev_revision:-unknown}"
    meta_dir="$work/meta"
    mkdir -p "$meta_dir/$tag"
    cp "${rpms[@]}" "$meta_dir/$tag/"
    createrepo_c --location-prefix="https://github.com/Lamothe/atomic/releases/download/" "$meta_dir"
    ATOMIC_UPDATEINFO_SINCE="$prev_revision" \
        "$repo/packaging/add-desktop-updateinfo.sh" "$anchor_rpm" "$meta_dir/repodata" "${rpms[@]}"
    merged_repodata="$work/merged-repodata"
    cp -a "$pages/atomic-rpms/repodata" "$merged_repodata"
    "$repo/packaging/merge-repodata.sh" "$merged_repodata" "$meta_dir/repodata" "$only_package"
    rm -rf "$pages/atomic-rpms/repodata"
    mkdir -p "$pages/atomic-rpms"
    cp -a "$merged_repodata" "$pages/atomic-rpms/repodata"
    commit_message="Publish ATOMIC $only_package metadata $version_release"
else
    meta_dir="$work/meta"
    mkdir -p "$meta_dir"
    cp "${rpms[@]}" "$meta_dir/"
    createrepo_c --location-prefix="$asset_base/" "$meta_dir"
    "$repo/packaging/add-desktop-updateinfo.sh" "$anchor_rpm" "$meta_dir/repodata" "${rpms[@]}"
    rm -rf "$pages/atomic-rpms/repodata"
    mkdir -p "$pages/atomic-rpms"
    cp -a "$meta_dir/repodata" "$pages/atomic-rpms/"
    commit_message="Publish ATOMIC RPM metadata from $revision"
fi
cp "$repo/packaging/RPM-GPG-KEY-atomic" "$repo"/packaging/RPM-GPG-KEY-rpmfusion-*-fedora-* "$repo/packaging/atomic.repo" "$pages/"
# shellcheck source=signing.sh
source "$repo/packaging/signing.sh"
atomic_sign_metadata "$pages/atomic-rpms/repodata/repomd.xml.asc" "$pages/atomic-rpms/repodata/repomd.xml"
cd "$pages"
git config user.name "${ATOMIC_PUBLISH_NAME:-Michael Lamothe}"
git config user.email "${ATOMIC_PUBLISH_EMAIL:-freehand@local.invalid}"
git add -A
git commit -qm "$commit_message"
git push origin gh-pages
printf 'Published %s\n' "$tag"
