#!/bin/sh
# Invoked before signing Contents/MacOS and the outer bundle.
set -eu
app=$1
identity=$2
cache=$3
root=$(CDPATH= cd -- "$(dirname "$0")/../../.." && pwd)
mkdir -p "$cache" "$app/Contents/Frameworks"
fetch() {
    if [ ! -f "$cache/$1" ]; then
        curl -fsSL --retry 2 "$2" -o "$cache/$1.partial"
        mv "$cache/$1.partial" "$cache/$1"
    fi
    echo "$3  $cache/$1" | shasum -a 256 -c -
}
fetch Sparkle.tar.xz https://github.com/sparkle-project/Sparkle/releases/download/2.10.1/Sparkle-2.10.1.tar.xz 1a856d2a9edb8e628de88121d7be04cf0e2167f8641650b78fca00b14244cf27
fetch source.tgz https://codeload.github.com/sparkle-project/Sparkle/tar.gz/ab7d71291238df6e0492143b120c9b696a35f603 d7e5599d56ddb917cddbb4a719fb534ad5d2d7e80a653446d0eea6a38920b302
tar -xf "$cache/Sparkle.tar.xz" -C "$app/Contents/Frameworks" ./Sparkle.framework
tar -xf "$cache/source.tgz" -C "$cache" --strip-components 1 Sparkle-ab7d71291238df6e0492143b120c9b696a35f603/sparkle-cli
framework="$app/Contents/Frameworks"
clang -arch arm64 -Os -fobjc-arc -mmacosx-version-min=13.0 -DSPU_OBJC_DIRECT= -DSPU_OBJC_DIRECT_MEMBERS= -F "$framework" -framework Cocoa -framework Sparkle -Wl,-rpath,@executable_path/../Frameworks "$cache"/sparkle-cli/*.m -o "$app/Contents/MacOS/sparkle-cli"
clang -arch arm64 -Os -fobjc-arc -mmacosx-version-min=13.0 -F "$framework" -framework Cocoa -framework Sparkle -Wl,-rpath,@executable_path/../Frameworks "$root/tools/release/mac/UpdateHost.m" -o "$app/Contents/MacOS/VerbicUpdate"
inside="$framework/Sparkle.framework/Versions/B"
for item in "$inside"/XPCServices/*.xpc "$inside/Autoupdate" "$inside/Updater.app" "$framework/Sparkle.framework"; do
    codesign --force --options runtime --timestamp --preserve-metadata=entitlements --sign "$identity" "$item"
done
plist="$app/Contents/Info.plist"
plutil -insert SUPublicEDKey -string "$(cat "$root/desktop/Verbic.Core/Data/UpdatePublicKey.txt")" "$plist"
plutil -insert SUEnableAutomaticChecks -bool false "$plist"
plutil -insert SUVerifyUpdateBeforeExtraction -bool true "$plist"
plutil -insert SURequireSignedFeed -bool true "$plist"
plutil -insert SUSendProfileInfo -bool false "$plist"
