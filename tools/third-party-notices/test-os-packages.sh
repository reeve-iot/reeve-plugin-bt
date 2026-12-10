#!/bin/sh
set -u

script="$(cd "$(dirname "$0")" && pwd)/os-packages.sh"
base="$(mktemp -d)"
trap 'rm -rf "$base"' EXIT
failures=0
glibc_copyright='glibc copyright'
cases=0

check() {
    cases=$((cases + 1))
    if ! "$@"; then
        failures=$((failures + 1))
        echo "FAILED: $*" >&2
    fi
}

contains() { grep -qF -- "$2" "$1"; }
lacks() { ! grep -qF -- "$2" "$1"; }

new_root() {
    root="$base/root-$cases-$1"
    mkdir -p "$root/shims" "$root/etc" "$root/usr/share/common-licenses"
    printf 'ID=ubuntu\nPRETTY_NAME="Test Linux 1"\n' > "$root/etc/os-release"
    printf 'GPL text\n' > "$root/usr/share/common-licenses/GPL-3"
    ln -s GPL-3 "$root/usr/share/common-licenses/GPL"
    echo "$root"
}

add_dpkg_package() {
    mkdir -p "$1/usr/share/doc/$2"
    printf '%s\n' "$5" > "$1/usr/share/doc/$2/copyright"
    printf '%s\t%s\t%s\t%s\n' "$2" "$3" "$4" "$6" >> "$1/shims/packages"
}

install_dpkg_shim() {
    : > "$1/shims/packages"
    cat > "$1/shims/dpkg-query" <<SHIM
#!/bin/sh
cat "$1/shims/packages"
SHIM
    chmod +x "$1/shims/dpkg-query"
}

run_dpkg() {
    OS_PACKAGES_ROOT="$1" PATH="$1/shims:$PATH" sh "$script" "$1/out/OS-PACKAGES.md" > "$1/stdout" 2> "$1/stderr"
}

dpkg_happy_path() {
    root="$(new_root happy)"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" bash 5.2-1 bash 'bash copyright' 5.2-1
    add_dpkg_package "$root" libc6 2.40-1 glibc "$glibc_copyright" 2.40-1
    add_dpkg_package "$root" libc-bin 2.40-1 glibc "$glibc_copyright" 2.40-1
    add_dpkg_package "$root" tzdata 1:2025b-1 tzdata 'tz copyright' 1:2025b-1
    out="$root/out/OS-PACKAGES.md"
    run_dpkg "$root" &&
        contains "$out" '| bash | 5.2-1 | bash | 5.2-1 |' &&
        contains "$out" '| libc-bin | 2.40-1 | glibc | 2.40-1 |' &&
        contains "$out" '| tzdata | 1:2025b-1 | tzdata | 1:2025b-1 |' &&
        contains "$out" 'Written offer for source code. Some of the packages listed above are licensed under the GNU GPL or LGPL.' &&
        contains "$out" 'Ask by opening an issue at https://github.com/reeve-iot/reeve-plugin-bt/issues.' &&
        contains "$out" 'https://launchpad.net/ubuntu/+source/glibc/2.40-1' &&
        contains "$out" 'https://launchpad.net/ubuntu/+source/tzdata/1:2025b-1' &&
        contains "$out" "$glibc_copyright" &&
        contains "$out" 'GPL text'
}

dpkg_debian_links_to_snapshot() {
    root="$(new_root debian)"
    printf 'ID=debian\nPRETTY_NAME="Debian GNU/Linux 13 (trixie)"\n' > "$root/etc/os-release"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" bash 5.2-1 bash 'bash copyright' 5.2-1
    add_dpkg_package "$root" libattr1 1:2.5.2-3 attr 'attr copyright' 1:2.5.2-3
    out="$root/out/OS-PACKAGES.md"
    run_dpkg "$root" &&
        contains "$out" 'Debian GNU/Linux 13 (trixie)' &&
        contains "$out" 'https://snapshot.debian.org/package/bash/5.2-1/' &&
        contains "$out" 'https://snapshot.debian.org/package/attr/1:2.5.2-3/' &&
        lacks "$out" 'launchpad.net'
}

dpkg_other_distribution_fails() {
    root="$(new_root other)"
    printf 'ID=mint\n' > "$root/etc/os-release"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" bash 5.2-1 bash 'bash copyright' 5.2-1
    ! run_dpkg "$root" && contains "$root/stderr" mint && [ ! -e "$root/out/OS-PACKAGES.md" ]
}

dpkg_prints_each_copyright_once() {
    root="$(new_root once)"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" libc6 2.40-1 glibc "$glibc_copyright" 2.40-1
    add_dpkg_package "$root" libc-bin 2.40-1 glibc "$glibc_copyright" 2.40-1
    run_dpkg "$root" &&
        [ "$(grep -cF "$glibc_copyright" "$root/out/OS-PACKAGES.md")" = 1 ] &&
        contains "$root/out/OS-PACKAGES.md" 'Applies to: libc-bin, libc6'
}

dpkg_missing_copyright_fails() {
    root="$(new_root nocopyright)"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" bash 5.2-1 bash 'bash copyright' 5.2-1
    add_dpkg_package "$root" ghost 1.0 ghost 'x' 1.0
    rm "$root/usr/share/doc/ghost/copyright"
    ! run_dpkg "$root" && contains "$root/stderr" ghost && [ ! -e "$root/out/OS-PACKAGES.md" ]
}

dpkg_no_packages_fails() {
    root="$(new_root empty)"
    install_dpkg_shim "$root"
    ! run_dpkg "$root" && contains "$root/stderr" 'nothing to document'
}

dpkg_fence_outgrows_the_text() {
    root="$(new_root fence)"
    install_dpkg_shim "$root"
    add_dpkg_package "$root" tilde 1.0 tilde '~~~~~~~~~~' 1.0
    run_dpkg "$root" && contains "$root/out/OS-PACKAGES.md" '~~~~~~~~~~~text'
}

missing_dpkg_fails() {
    root="$(new_root nodpkg)"
    mkdir -p "$root/bin"
    for tool in sh dirname mktemp rm; do
        ln -s "$(command -v $tool)" "$root/bin/$tool"
    done
    OS_PACKAGES_ROOT="$root" PATH="$root/bin" "$(command -v sh)" "$script" "$root/out.md" > /dev/null 2> "$root/stderr"
    [ $? -ne 0 ] && contains "$root/stderr" 'dpkg-query is not available'
}

check dpkg_happy_path
check dpkg_debian_links_to_snapshot
check dpkg_other_distribution_fails
check dpkg_prints_each_copyright_once
check dpkg_missing_copyright_fails
check dpkg_no_packages_fails
check dpkg_fence_outgrows_the_text
check missing_dpkg_fails

echo "$((cases - failures))/$cases passed"
[ "$failures" -eq 0 ]
