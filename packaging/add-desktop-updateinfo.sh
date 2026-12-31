#!/usr/bin/env bash
# Add the ATOMIC suite advisory before signing repomd.xml.
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
rpm_file="${1:?Pass the anchor RPM whose version names this advisory.}"
repodata="${2:?Pass the directory containing repomd.xml.}"
shift 2
rpms=("$@")
(( ${#rpms[@]} )) || rpms=("$rpm_file")
read -r name epoch version release arch build_time < <(
    rpm -qp --queryformat '%{NAME} %{EPOCHNUM} %{VERSION} %{RELEASE} %{ARCH} %{BUILDTIME}\n' "$rpm_file"
)
[[ -f "$repodata/repomd.xml" ]]
if [[ "$name" == atomic-desktop ]]; then
    advisory_id="ATOMIC-$version-$release"
    advisory_title="ATOMIC packages $version-$release"
else
    advisory_id="ATOMIC-$name-$version-$release"
    advisory_title="$name $version-$release"
fi
revision="${version##*.}"
# A single-package publish passes ATOMIC_UPDATEINFO_SINCE=<previous source
# revision for that package> so its notes cover only the changes since the
# last release of that package, not the last twenty suite commits.
since_range=""
if [[ -n "${ATOMIC_UPDATEINFO_SINCE:-}" ]] &&
    git -C "$repo" rev-parse --verify --quiet "${ATOMIC_UPDATEINFO_SINCE}^{commit}" >/dev/null; then
    since_range="${ATOMIC_UPDATEINFO_SINCE}.."
fi
if [[ "$revision" =~ ^[0-9a-f]{7,40}$ ]] &&
    until_revision="$(git -C "$repo" rev-parse --verify --quiet "$revision^{commit}")"; then
    notes="$(git -C "$repo" log --first-parent -20 --format='• %s (%h)' "${since_range}${until_revision}" --)"
    if [[ -z "$notes" ]]; then
        notes="• $name $version-$release"
    fi
    description='Changes in this update:'$'\n\n'"$notes"
else
    printf 'Could not find source history for %s; publishing an advisory without a change list.\n' "$version" >&2
    description='Source change list unavailable for this build. See https://github.com/Lamothe/atomic for the project history.'
fi
# Use plain text in the advisory, escaping XML syntax in commit subjects.
description="${description//&/\&amp;}"
description="${description//</\&lt;}"
description="${description//>/\&gt;}"
issued="$(date -u -d "@$build_time" '+%Y-%m-%d %H:%M:%S')"
xml="$(mktemp)"
trap 'rm -f -- "$xml"' EXIT
{
    cat <<ADVISORY
<?xml version="1.0" encoding="UTF-8"?>
<updates>
  <update from="ATOMIC" status="stable" type="enhancement" version="1">
    <id>$advisory_id</id>
    <title>$advisory_title</title>
    <issued date="$issued"/>
    <description>$description</description>
    <references/>
    <pkglist>
      <collection short="atomic-rpms">
        <name>ATOMIC packages</name>
ADVISORY
    for package in "${rpms[@]}"; do
        read -r package_name package_epoch package_version package_release package_arch <<< "$(
            rpm -qp --queryformat '%{NAME} %{EPOCHNUM} %{VERSION} %{RELEASE} %{ARCH}' "$package"
        )"
        cat <<PACKAGE
        <package name="$package_name" epoch="$package_epoch" version="$package_version" release="$package_release" arch="$package_arch">
          <filename>$(basename -- "$package")</filename>
        </package>
PACKAGE
    done
    cat <<ADVISORY
      </collection>
    </pkglist>
  </update>
</updates>
ADVISORY
} > "$xml"
modifyrepo_c --mdtype=updateinfo "$xml" "$repodata"
