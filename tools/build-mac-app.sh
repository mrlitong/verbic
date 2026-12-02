#!/bin/bash
# Builds and signs "Verbic.app" (琢言, bundle id com.verbic.mac) from desktop/Verbic.Mac.
# It only builds and signs: it never launches the app or requests a permission.
#
# Usage: tools/build-mac-app.sh [output directory]
#   VERBIC_CODESIGN_IDENTITY  explicit signing identity override (name or SHA-1).
#                             Default: the sole valid Developer ID Application identity, or ad hoc if none.
# Keep the same signing identity between builds: changing identity makes macOS revoke the
# Accessibility and Input Monitoring grants.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$root/build/mac-app}"
mkdir -p "$output"
output="$(cd "$output" && pwd)"
app="$output/Verbic.app"
executable="Verbic.Mac"
version="${VERBIC_VERSION:-$(dotnet msbuild "$root/desktop/Verbic.Mac/Verbic.Mac.csproj" -getProperty:Version)}"
channel="${VERBIC_CHANNEL:-dev}"
revision="${VERBIC_SOURCE_REVISION:-$(git -C "$root" rev-parse HEAD 2>/dev/null || echo source)}"

identity="${VERBIC_CODESIGN_IDENTITY:-}"
if [ -z "$identity" ]; then
    identity="$(security find-identity -v -p codesigning | awk -F'"' '
        $2 ~ /^Developer ID Application:/ { split($1, fields, " "); print fields[2] }
    ')"
    case "$identity" in
        "") identity=- ;;
        *$'\n'*) echo "Multiple Developer ID Application identities found. Set VERBIC_CODESIGN_IDENTITY to a certificate SHA-1." >&2; exit 1 ;;
    esac
fi

name=""
if [[ "$identity" != "-" ]]; then
    name="$(security find-identity -v -p codesigning | awk -F'"' -v id="$identity" 'index($0, id) { print $2; exit }')"
fi
timestamp=--timestamp=none
if [[ "$name" == "Developer ID Application:"* ]]; then
    timestamp=--timestamp
fi

publish="$output/publish"
rm -rf "$publish" "$app"
dotnet publish "$root/desktop/Verbic.Mac/Verbic.Mac.csproj" \
    -c Release -r osx-arm64 --self-contained true -p:DebugType=none "-p:Version=$version" "-p:VerbicChannel=$channel" "-p:InformationalVersion=$version+$channel.$revision" -p:IncludeSourceRevisionInInformationalVersion=false \
    --artifacts-path "$output/artifacts" -o "$publish"
for required in "$executable" libVerbicNative.dylib libAvaloniaNative.dylib; do
    if [ ! -f "$publish/$required" ]; then
        echo "Publish output is missing $required." >&2
        exit 1
    fi
done

resources="$app/Contents/Resources"
mkdir -p "$app/Contents/MacOS" "$resources"
cp -R "$publish/" "$app/Contents/MacOS/"
cp -R "$root/LICENSE" "$root/THIRD_PARTY_NOTICES.md" "$root/licenses" "$resources/"

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleIdentifier</key><string>com.verbic.mac</string>
    <key>CFBundleName</key><string>琢言</string>
    <key>CFBundleDisplayName</key><string>琢言</string>
    <key>CFBundleExecutable</key><string>$executable</string>
    <key>CFBundleIconFile</key><string>verbic.icns</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$version</string>
    <key>CFBundleVersion</key><string>$version</string>
    <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
    <key>LSMinimumSystemVersion</key><string>13.0</string>
    <key>LSUIElement</key><true/>
    <key>NSHighResolutionCapable</key><true/>
    <key>CFBundleDevelopmentRegion</key><string>en</string>
</dict>
</plist>
PLIST

mkdir -p "$app/Contents/Resources"
cp "$root/desktop/Verbic.Mac/Assets/verbic.icns" "$app/Contents/Resources/verbic.icns"

# The microphone prompt follows the system language: one InfoPlist.strings per language pack,
# with the text of the packs' Mac.MicrophoneUsageDescription key (a new pack adds a language).
# Info.plist keeps the English text for any other system language.
packs="$root/desktop/Verbic.Core/Localization"
usage_key='messages.Mac\.MicrophoneUsageDescription.text'
# Assigned before use, so a pack without the key stops the build (errexit).
text="$(plutil -extract "$usage_key" raw -o - "$packs/en.json")"
plutil -insert NSMicrophoneUsageDescription -string "$text" "$app/Contents/Info.plist"
for pack in "$packs"/*.json; do
    culture="$(basename "$pack" .json)"
    text="$(plutil -extract "$usage_key" raw -o - "$pack")"
    strings="$app/Contents/Resources/$culture.lproj/InfoPlist.strings"
    mkdir -p "$(dirname "$strings")"
    # A property-list strings file; plutil does the escaping.
    plutil -create xml1 "$strings"
    plutil -insert NSMicrophoneUsageDescription -string "$text" "$strings"
done
plutil -lint -s "$app/Contents/Info.plist" "$app"/Contents/Resources/*.lproj/InfoPlist.strings

entitlements="$output/verbic.entitlements"
cat > "$entitlements" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>com.apple.security.cs.allow-jit</key><true/>
    <key>com.apple.security.cs.allow-unsigned-executable-memory</key><true/>
    <key>com.apple.security.cs.disable-library-validation</key><true/>
    <key>com.apple.security.device.audio-input</key><true/>
</dict>
</plist>
PLIST

# Fails the build on any codesign error; only the "replacing existing signature" notice is hidden.
sign() {
    local output
    if ! output="$(codesign --force "$timestamp" --options runtime --sign "$identity" "$@" 2>&1)"; then
        printf '%s\n' "$output" >&2
        echo "codesign failed: ${*: -1}" >&2
        exit 1
    fi
    output="$(printf '%s\n' "$output" | grep -v 'replacing existing signature' || true)"
    if [[ -n "$output" ]]; then printf '%s\n' "$output"; fi
}
# Inside out: every nested file first, then the bundle, whose signature covers the main
# executable. codesign treats everything in Contents/MacOS as nested code, so the managed
# assemblies and JSON files need their own signatures as well as the Mach-O files. The loop
# runs in a subshell, so its failure stops the script through pipefail and errexit.
if [ "$channel" = stable ]; then
    [ "$identity" != "-" ] || { echo "Stable build requires Developer ID." >&2; exit 1; }
    "$root/tools/release/mac/embed-sparkle.sh" "$app" "$identity" "${VERBIC_SPARKLE_CACHE:-$output/sparkle-cache}"
fi
find "$app/Contents/MacOS" -type f ! -name "$executable" -print0 | while IFS= read -r -d '' file; do
    sign "$file"
done
sign --entitlements "$entitlements" "$app"
codesign --verify --strict --deep "$app"

echo
echo "Signed with: ${name:-$identity} ($identity)"
echo "App: $app"
