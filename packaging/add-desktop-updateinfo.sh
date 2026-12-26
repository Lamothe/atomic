#!/usr/bin/env bash
# Add the ATOMIC suite advisory before signing repomd.xml.
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
rpm_file="${1:?Pass the atomic-desktop RPM.}"
repodata="${2:?Pass the directory containing repomd.xml.}"
read -r name epoch version release arch build_time < <(
    rpm -qp --queryformat '%{NAME} %{EPOCHNUM} %{VERSION} %{RELEASE} %{ARCH} %{BUILDTIME}\n' "$rpm_file"
)
[[ "$name" == atomic-desktop && -f "$repodata/repomd.xml" ]]
revision="${version##*.}"
if [[ "$revision" =~ ^[0-9a-f]{7,40}$ ]] &&
    until_revision="$(git -C "$repo" rev-parse --verify --quiet "$revision^{commit}")"; then
    notes="$(git -C "$repo" log --first-parent -20 --format='• %s (%h)' "$until_revision" --)"
    description=$'Recent ATOMIC changes (some may already be installed):\n\n'"$notes"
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
cat > "$xml" <<ADVISORY
<?xml version="1.0" encoding="UTF-8"?>
<updates>
  <update from="ATOMIC" status="stable" type="enhancement" version="1">
    <id>ATOMIC-$version-$release</id>
    <title>ATOMIC Desktop $version-$release</title>
    <issued date="$issued"/>
    <description>$description</description>
    <references/>
    <pkglist>
      <collection short="atomic-desktop">
        <name>ATOMIC Desktop</name>
        <package name="$name" epoch="$epoch" version="$version" release="$release" arch="$arch">
          <filename>$(basename -- "$rpm_file")</filename>
        </package>
      </collection>
    </pkglist>
  </update>
</updates>
ADVISORY
modifyrepo_c --mdtype=updateinfo "$xml" "$repodata"
