#!/usr/bin/env bash
set -euo pipefail

usage="usage: image-index.sh <reeve-plugin.json> <index-out> <amd64-image.tar> <arm64-image.tar>"
[[ "$#" -eq 4 ]] || { echo "$usage" >&2; exit 2; }
plugin_manifest="$1"
out="$2"
architectures=(amd64 arm64)
declare -A tarballs=([amd64]="$3" [arm64]="$4")

fail() {
    echo "image-index: $*" >&2
    exit 1
}

blob() {
    local path="$1/blobs/sha256/${2#sha256:}"
    [[ -f "$path" ]] || fail "the $3 layout has no blob $2"
    echo "$path"
}

expected_platforms="$(printf 'linux/%s\n' "${architectures[@]}" | jq -cRs 'split("\n") | map(select(. != ""))')"
jq -e --argjson expected "$expected_platforms" '.deployment.workloads[0].image.platforms == $expected' \
    "$plugin_manifest" > /dev/null || fail "image.platforms in $plugin_manifest is not $expected_platforms"

annotation_keys='["org.opencontainers.image.title","org.opencontainers.image.description","org.opencontainers.image.source","org.opencontainers.image.version","org.opencontainers.image.licenses"]'

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

manifests=()
labels=()
for arch in "${architectures[@]}"; do
    tarball="${tarballs[$arch]}"
    [[ -f "$tarball" ]] || fail "the $arch image was not built: $tarball is missing"
    layout="$work/$arch"
    mkdir -p "$layout"
    tar -xf "$tarball" -C "$layout"
    jq -e '.manifests | length == 1 and .[0].mediaType == "application/vnd.oci.image.manifest.v1+json"' \
        "$layout/index.json" > /dev/null || fail "the $arch layout does not hold exactly one image manifest"
    descriptor="$(jq -c '.manifests[0] | {mediaType, digest, size}' "$layout/index.json")"
    manifest_blob="$(blob "$layout" "$(jq -r '.digest' <<< "$descriptor")" "$arch")"
    config_blob="$(blob "$layout" "$(jq -r '.config.digest' "$manifest_blob")" "$arch")"
    platform="$(jq -c '{architecture, os} + (if (.variant // "") != "" then {variant} else {} end)' "$config_blob")"
    jq -e --arg arch "$arch" '.os == "linux" and .architecture == $arch' <<< "$platform" > /dev/null ||
        fail "the $arch build holds an image for $platform"
    manifest="$(jq -c --argjson platform "$platform" '. + {platform: $platform}' <<< "$descriptor")"
    manifests+=("$manifest")
    label="$(jq -cS --argjson keys "$annotation_keys" '.config.Labels // {} | with_entries(select(.key | IN($keys[])))' "$config_blob")"
    labels+=("$label")
done

for label in "${labels[@]}"; do
    [[ "$label" = "${labels[0]}" ]] || fail "the images carry different org.opencontainers.image labels: ${labels[*]}"
done

printf '%s\n' "${manifests[@]}" |
    jq -cjs --argjson annotations "${labels[0]}" \
        '{schemaVersion: 2, mediaType: "application/vnd.oci.image.index.v1+json", manifests: .}
         + (if $annotations == {} then {} else {annotations: $annotations} end)' > "$out"
echo "sha256:$(sha256sum "$out" | cut -d' ' -f1)"
