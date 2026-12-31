#!/usr/bin/env bash
# Replace one package's entries in published repository metadata with the
# entries from a newly generated single-package repository, preserving every
# other package (and its existing release-asset location).
#
# Usage: merge-repodata.sh <target-repodata> <source-repodata> <package>
#
# createrepo_c pretty-prints one top-level <package> block per package in
# primary, filelists and other metadata. This script splices the source
# block for <package> over the target block (or appends it for a new
# package), appends any source updateinfo advisories, and hands each result
# back to modifyrepo_c so repomd.xml checksums stay correct. Spliced
# documents are validated with xmllint before anything is replaced.
set -euo pipefail

target_repodata="${1:?Pass the repodata directory to update in place.}"
source_repodata="${2:?Pass the repodata directory holding the new package.}"
package="${3:?Pass the package name to replace, for example atomic-files.}"
[[ "$package" =~ ^[a-z0-9][a-z0-9-]*$ ]] || { printf 'Invalid package name: %s\n' "$package" >&2; exit 2; }

command -v modifyrepo_c >/dev/null || { printf 'modifyrepo_c is required (dnf install createrepo_c)\n' >&2; exit 1; }
command -v xmllint >/dev/null || { printf 'xmllint is required (dnf install libxml2)\n' >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

decompress() {
    local src="$1" dst="$2"
    case "$src" in
        *.zst) zstdcat -- "$src" > "$dst" ;;
        *.gz) gzip -dc -- "$src" > "$dst" ;;
        *.bz2) bunzip2 -c -- "$src" > "$dst" ;;
        *.xz) xz -dc -- "$src" > "$dst" ;;
        *) cp -- "$src" "$dst" ;;
    esac
}

# Print the on-disk path of metadata <type> in a repodata directory, or
# nothing when the repository has no such metadata.
md_file() {
    local repodata="$1" type="$2" loc path
    loc="$(xmllint --xpath "string(//*[local-name()='data' and @type='${type}']/*[local-name()='location']/@href)" "$repodata/repomd.xml" 2>/dev/null)" || loc=""
    [[ -n "$loc" ]] || return 0
    # Location hrefs are relative to the repository root ("repodata/..."
    # for createrepo output); drop that first component so a copied
    # repodata tree resolves wherever it was copied to.
    local rel="${loc#*/}"
    path="$repodata/$rel"
    [[ -f "$path" ]] || return 0
    printf '%s\n' "$path"
}

cat > "$work/splice.awk" <<'AWK'
function is_start(line) {
    return (mode == "primary" && line ~ /^<package type="rpm">/) || \
           (mode != "primary" && line ~ /^<package pkgid=/)
}
function is_end(line) { return line ~ /^<\/package>/ }
function is_target(buf, first) {
    if (mode == "primary") return index(buf, "<name>" pkg "</name>") > 0
    return index(first, "name=\"" pkg "\"") > 0
}
function root_close(line) {
    return (mode == "primary" && line ~ /^<\/metadata>$/) || \
           (mode == "filelists" && line ~ /^<\/filelists>$/) || \
           (mode == "other" && line ~ /^<\/otherdata>$/)
}
BEGIN {
    if (action == "splice") {
        while ((getline line < newfile) > 0) newblock = newblock line "\n"
        close(newfile)
    }
}
{
    if (inblock) {
        buf = buf $0 "\n"
        if (is_end($0)) {
            if (action == "extract") {
                if (is_target(buf, first)) printf "%s", buf
            } else if (is_target(buf, first)) {
                if (!inserted) { printf "%s", newblock; inserted = 1 }
            } else {
                printf "%s", buf
            }
            buf = ""; first = ""; inblock = 0
        }
        next
    }
    if (is_start($0)) { inblock = 1; first = $0; buf = $0 "\n"; next }
    if (action == "splice" && root_close($0) && !inserted) { printf "%s", newblock; inserted = 1 }
    if (action == "splice") print
}
AWK

replace_md() {
    local type="$1" file="$2"
    if [[ -n "$(md_file "$target_repodata" "$type")" ]]; then
        modifyrepo_c --remove "$type" "$target_repodata" >/dev/null 2>&1 || \
            { printf 'Could not remove old %s metadata.\n' "$type" >&2; return 1; }
    fi
    modifyrepo_c --mdtype="$type" "$file" "$target_repodata"
}

# Prepare every merged document before replacing anything in the target.
for type in primary filelists other; do
    old_path="$(md_file "$target_repodata" "$type")"
    new_path="$(md_file "$source_repodata" "$type")"
    [[ -n "$old_path" ]] || { printf 'Published repository has no %s metadata.\n' "$type" >&2; exit 1; }
    [[ -n "$new_path" ]] || { printf 'New repository has no %s metadata.\n' "$type" >&2; exit 1; }
    decompress "$old_path" "$work/old-$type.xml"
    decompress "$new_path" "$work/new-$type.xml"
    awk -v mode="$type" -v action=extract -v pkg="$package" -f "$work/splice.awk" "$work/new-$type.xml" > "$work/newblock-$type.xml"
    [[ -s "$work/newblock-$type.xml" ]] || { printf 'New %s metadata has no entry for %s.\n' "$type" "$package" >&2; exit 1; }
    awk -v mode="$type" -v action=splice -v pkg="$package" -v newfile="$work/newblock-$type.xml" \
        -f "$work/splice.awk" "$work/old-$type.xml" > "$work/merged-$type.xml"
    xmllint --noout "$work/merged-$type.xml"
    if [[ "$type" == primary ]]; then
        count="$(grep -c '^<package type="rpm">' "$work/merged-$type.xml")"
    else
        count="$(grep -c '^<package pkgid=' "$work/merged-$type.xml")"
    fi
    sed -i -E "s/packages=\"[0-9]+\"/packages=\"$count\"/" "$work/merged-$type.xml"
done

# Append the new advisories, keeping the published history intact.
have_updateinfo=0
if [[ -n "$(md_file "$source_repodata" updateinfo)" ]]; then
    have_updateinfo=1
    if [[ -n "$(md_file "$target_repodata" updateinfo)" ]]; then
        decompress "$(md_file "$target_repodata" updateinfo)" "$work/old-updateinfo.xml"
    else
        printf '<updates>\n</updates>\n' > "$work/old-updateinfo.xml"
    fi
    decompress "$(md_file "$source_repodata" updateinfo)" "$work/new-updateinfo.xml"
    awk '/^[[:space:]]*<update[ >]/{f=1} f{print} /^[[:space:]]*<\/update>/{f=0}' "$work/new-updateinfo.xml" > "$work/blocks-updateinfo.xml"
    [[ -s "$work/blocks-updateinfo.xml" ]] || { printf 'New updateinfo has no advisories.\n' >&2; exit 1; }
    awk -v blocks="$work/blocks-updateinfo.xml" '
        BEGIN { while ((getline line < blocks) > 0) text = text line "\n"; close(blocks) }
        /^[[:space:]]*<\/updates>[[:space:]]*$/ { printf "%s", text }
        { print }
    ' "$work/old-updateinfo.xml" > "$work/merged-updateinfo.xml"
    xmllint --noout "$work/merged-updateinfo.xml"
fi

for type in primary filelists other; do
    replace_md "$type" "$work/merged-$type.xml"
done
if [[ "$have_updateinfo" == 1 ]]; then
    replace_md updateinfo "$work/merged-updateinfo.xml"
fi
xmllint --noout "$target_repodata/repomd.xml"
printf 'Merged %s into %s\n' "$package" "$target_repodata"
