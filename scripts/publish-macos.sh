#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output="${LECTOR_OUTPUT_DIR:-$root/artifacts/publish}"
dotnet="${LECTOR_DOTNET:-dotnet}"
version=0.2.0
host="$(uname -s)"
archs=()
case "${1:-all}" in
    all) archs=(osx-arm64 osx-x64) ;;
    osx-arm64|osx-x64) archs=("$1") ;;
    *) echo "Usage: $0 [all|osx-arm64|osx-x64]" >&2; exit 2 ;;
esac

if [[ "$host" == Linux ]]; then
    : "${LECTOR_RCODESIGN:?Set LECTOR_RCODESIGN to the rcodesign executable}"
    : "${LECTOR_MKFS_HFSPLUS:?Set LECTOR_MKFS_HFSPLUS to the mkfs.hfsplus executable}"
    : "${LECTOR_FSCK_HFSPLUS:?Set LECTOR_FSCK_HFSPLUS to the fsck.hfsplus executable}"
    : "${LECTOR_HFSPLUS:?Set LECTOR_HFSPLUS to the libdmg-hfsplus hfsplus executable}"
    : "${LECTOR_DMG:?Set LECTOR_DMG to the libdmg-hfsplus dmg executable}"
elif [[ "$host" != Darwin ]]; then
    echo "Build on macOS or Linux." >&2
    exit 2
fi

mkdir -p "$output"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
for rid in "${archs[@]}"; do
    source="$scratch/$rid"
    app="$source/LECTOR.app"
    macos="$app/Contents/MacOS"
    resources="$app/Contents/Resources"
    destination="$output/LECTOR-$version-$rid.dmg"
    mkdir -p "$macos" "$resources"
    "$dotnet" publish "$root/src/LECTOR.Mac/LECTOR.Mac.csproj" -c Release -r "$rid" \
        --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
        -p:DebugType=None -p:DebugSymbols=false -o "$macos"
    cp "$root/src/LECTOR.Mac/Packaging/Info.plist" "$app/Contents/"
    cp "$root/src/LECTOR.Mac/Packaging/LECTOR.icns" "$resources/"
    chmod 755 "$macos/LECTOR"

    if [[ "$host" == Darwin ]]; then
        while IFS= read -r -d '' library; do
            codesign --force --sign - "$library"
        done < <(find "$macos" -type f -name '*.dylib' -print0)
        if [[ -f "$macos/createdump" ]]; then codesign --force --sign - "$macos/createdump"; fi
        codesign --force --sign - "$app"
        codesign --verify --deep --strict "$app"
        if [[ "$rid" == "osx-$(uname -m | sed 's/x86_64/x64/')" ]]; then
            "$macos/LECTOR" --self-test "$root/tests/Fixtures/SentenceStudio/Proust-short.json"
        fi
        ln -s /Applications "$source/Applications"
        hdiutil create -ov -volname "LECTOR" -srcfolder "$source" -format UDZO "$scratch/$rid.dmg"
        hdiutil verify "$scratch/$rid.dmg"
    else
        "$LECTOR_RCODESIGN" sign "$app"
        if ! "$LECTOR_RCODESIGN" verify "$macos/LECTOR" > "$scratch/$rid.verify" 2>&1; then
            # rcodesign 0.29 tries to parse an empty CMS blob even for an ad-hoc signature.
            if [[ "$(cat "$scratch/$rid.verify")" != $'CMS error: missing further values (at position 0)\nError: problems reported during verification' ]]; then
                cat "$scratch/$rid.verify" >&2
                exit 1
            fi
        fi
        truncate -s "$(( $(du -sm "$source" | cut -f1) + 40 ))M" "$scratch/$rid.hfs"
        "$LECTOR_MKFS_HFSPLUS" -s -v LECTOR "$scratch/$rid.hfs"
        "$LECTOR_HFSPLUS" "$scratch/$rid.hfs" addall "$source"
        "$LECTOR_HFSPLUS" "$scratch/$rid.hfs" chmod 755 /LECTOR.app/Contents/MacOS/LECTOR
        if [[ -f "$macos/createdump" ]]; then
            "$LECTOR_HFSPLUS" "$scratch/$rid.hfs" chmod 755 /LECTOR.app/Contents/MacOS/createdump
        fi
        "$LECTOR_HFSPLUS" "$scratch/$rid.hfs" symlink /Applications /Applications
        # The catalog writer does not set the HFSX root folder-count flag.
        "$LECTOR_FSCK_HFSPLUS" -fy "$scratch/$rid.hfs"
        "$LECTOR_FSCK_HFSPLUS" -fn "$scratch/$rid.hfs"
        "$LECTOR_DMG" build "$scratch/$rid.hfs" "$scratch/$rid.dmg"
    fi
    mv -f "$scratch/$rid.dmg" "$destination"
    if [[ "$host" == Darwin ]]; then
        (cd "$output" && shasum -a 256 "$(basename "$destination")")
    else
        (cd "$output" && sha256sum "$(basename "$destination")")
    fi
done
