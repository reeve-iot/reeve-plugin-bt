#!/bin/sh
set -eu

out="${1:?usage: os-packages.sh <output-file>}"
root="${OS_PACKAGES_ROOT:-/}"
root="${root%/}"
tab="$(printf '\t')"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

fail() {
    echo "os-packages: $*" >&2
    exit 1
}

fence_for() {
    awk 'BEGIN { longest = 2 }
    { rest = $0
      while (match(rest, /~+/)) {
          if (RLENGTH > longest) longest = RLENGTH
          rest = substr(rest, RSTART + RLENGTH)
      } }
    END { fence = ""; for (i = 0; i <= longest; i++) fence = fence "~"; print fence }' "$1"
}

print_text() {
    fence="$(fence_for "$1")"
    printf '%stext\n' "$fence"
    cat "$1"
    if [ -n "$(tail -c 1 "$1")" ]; then
        printf '\n'
    fi
    printf '%s\n' "$fence"
}

command -v dpkg-query > /dev/null 2>&1 || fail "dpkg-query is not available, so the installed packages cannot be listed"

dpkg-query -W -f='${Package}\t${Version}\t${source:Package}\t${source:Version}\n' \
    | awk -F'\t' 'BEGIN { OFS = "\t" } { print $1, $2, $3, $4, "/usr/share/doc/" $1 "/copyright" }' \
    | LC_ALL=C sort -u > "$work/packages"

if [ ! -s "$work/packages" ]; then
    fail "no installed package was listed, so there is nothing to document"
fi

cut -f1 "$work/packages" > "$work/names"
cut -f3,4 "$work/packages" | LC_ALL=C sort -u > "$work/sources"

: > "$work/missing"
while read -r package; do
    if [ ! -f "$root/usr/share/doc/$package/copyright" ]; then
        echo "$package" >> "$work/missing"
    fi
done < "$work/names"
if [ -s "$work/missing" ]; then
    fail "these packages have no /usr/share/doc/<package>/copyright file to reproduce: $(paste -sd' ' "$work/missing")"
fi
if ! ls "$root"/usr/share/common-licenses/* > /dev/null 2>&1; then
    fail "$root/usr/share/common-licenses is missing or empty"
fi
[ -f "$root/etc/os-release" ] || fail "$root/etc/os-release is missing, so the distribution of the sources is unknown"
distro_id="$(. "$root/etc/os-release" && echo "${ID:-}")"
case "$distro_id" in
    ubuntu) source_link='https://launchpad.net/ubuntu/+source/%s/%s' ;;
    debian) source_link='https://snapshot.debian.org/package/%s/%s/' ;;
    *) fail "the distribution '$distro_id' in $root/etc/os-release is neither ubuntu nor debian, so the source links are unknown" ;;
esac
distribution="$(. "$root/etc/os-release" && echo "${PRETTY_NAME:-$distro_id}")"

{
    printf '## Operating system packages\n\n'
    printf 'The image contains the whole userland of %s: every package below is installed in it, the base image'"'"'s\n' "$distribution"
    printf 'packages included. Each is a separate program or library that runs alongside the application; none is linked\n'
    printf 'into Reeve'"'"'s code. The tables give the binary and source package of each with its exact versions and the licence\n'
    printf 'it declares; the licence texts follow them.\n\n'
    printf '| Package | Version | Source package | Source version | Licence |\n| --- | --- | --- | --- | --- |\n'
    awk -F'\t' '{ print "| " $1 " | " $2 " | " $3 " | " $4 " | " $5 " |" }' "$work/packages"

    printf '\n### Written offer for the source code\n\n'
    printf 'Written offer for source code. Some of the packages listed above are licensed under the GNU GPL or LGPL. For at least three years after the last distribution of this image version, the Reeve project will provide the complete corresponding source code of those packages, at the exact source versions listed above, to anyone who asks, for no more than the cost of physically performing the distribution. Ask by opening an issue at https://github.com/reeve-iot/reeve-plugin-bt/issues. For convenience the sources are also published by the distribution:'
    printf '\n\n'
    while IFS="$tab" read -r source version; do
        link="$(printf "$source_link" "$source" "$version")"
        printf -- '- `%s` %s: %s\n' "$source" "$version" "$link"
    done < "$work/sources"

    printf '\n### Copyright files\n'
    while read -r package; do
        printf '%s %s\n' "$(sha256sum "$root/usr/share/doc/$package/copyright" | cut -d' ' -f1)" "$package"
    done < "$work/names" > "$work/hashes"
    cut -d' ' -f1 "$work/hashes" | awk '!seen[$0]++' | while read -r hash; do
        packages="$(awk -v h="$hash" '$1 == h { print $2 }' "$work/hashes")"
        first="$(echo "$packages" | head -n 1)"
        printf '\n#### %s\n\nApplies to: %s\n\n' "$first" "$(echo "$packages" | paste -sd, - | sed 's/,/, /g')"
        print_text "$root/usr/share/doc/$first/copyright"
    done

    printf '\n### Common licence texts\n'
    for licence in "$root"/usr/share/common-licenses/*; do
        printf '%s %s\n' "$(readlink -f "$licence")" "$(basename "$licence")"
    done | LC_ALL=C sort > "$work/common"
    cut -d' ' -f1 "$work/common" | awk '!seen[$0]++' | while read -r licence; do
        names="$(awk -v l="$licence" '$1 == l { print $2 }' "$work/common" | paste -sd, - | sed 's/,/, /g')"
        printf '\n#### %s\n\n' "$names"
        print_text "$licence"
    done
} > "$work/out.md"

mkdir -p "$(dirname "$out")"
cp "$work/out.md" "$out"
