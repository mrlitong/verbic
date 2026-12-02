#!/bin/bash
# Builds a Developer ID signed, notarized disk image for direct distribution.
#
# Usage: tools/build-mac-dmg.sh [output directory]
#   VERBIC_CODESIGN_IDENTITY  explicit Developer ID Application override (SHA-1 or name).
#                             Default: the sole valid Developer ID Application identity.
#   VERBIC_NOTARY_PROFILE     notarytool Keychain profile (default: verbic-notary).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$root/build/mac-dist}"
profile="${VERBIC_NOTARY_PROFILE:-verbic-notary}"
requested_identity="${VERBIC_CODESIGN_IDENTITY:-}"
identity="$(security find-identity -v -p codesigning | awk -F'"' -v requested="$requested_identity" '
    $2 ~ /^Developer ID Application:/ {
        split($1, fields, " ")
        hash = fields[2]
        if (requested == "" || tolower(requested) == tolower(hash) || requested == $2) {
            print hash
        }
    }
')"
if [[ ! "$identity" =~ ^[[:xdigit:]]{40}$ ]]; then
    echo "Expected one valid Developer ID Application identity. Set VERBIC_CODESIGN_IDENTITY to a valid Developer ID Application certificate SHA-1." >&2
    exit 1
fi

mkdir -p "$output"
output="$(cd "$output" && pwd)"
scratch="$(mktemp -d "$output/.verbic-dmg.XXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT

VERBIC_CODESIGN_IDENTITY="$identity" "$root/tools/build-mac-app.sh" "$scratch"
app="$scratch/Verbic.app"
version="$(plutil -extract CFBundleShortVersionString raw -o - "$app/Contents/Info.plist")"
mkdir "$scratch/image"
mv "$app" "$scratch/image/"
ln -s /Applications "$scratch/image/Applications"
dmg="$scratch/Verbic-$version-macOS-arm64.dmg"
hdiutil create -volname Verbic -format UDZO -srcfolder "$scratch/image" "$dmg"
codesign --sign "$identity" --timestamp --identifier com.verbic.mac.dmg "$dmg"
codesign --verify --strict "$dmg"

result="$scratch/notarization.json"
xcrun notarytool submit "$dmg" --keychain-profile "$profile" --wait --timeout 1h \
    --output-format json | tee "$result"
if [[ "$(plutil -extract status raw -o - "$result")" != Accepted ]]; then
    echo 'Apple did not accept notarization. Use the submission ID above to retrieve the notary log.' >&2
    exit 1
fi
xcrun stapler staple "$dmg"
xcrun stapler validate "$dmg"
mv -f "$dmg" "$output/"
printf '\nDMG: %s/%s\n' "$output" "$(basename "$dmg")"
