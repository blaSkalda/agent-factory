#!/bin/bash
# Builds "Agent Factory.app" and AgentFactory-<version>-macos-<arch>.dmg. Runs on a Mac only (hdiutil, codesign,
# sips, iconutil): the GitHub Actions workflow .github/workflows/macos.yml calls it for arm64 and x64.
#
#   installer/macos/build.sh osx-arm64|osx-x64 [output folder]
#
# Signing: without MACOS_SIGN_IDENTITY the bundle is signed ad hoc ("-"), which Apple Silicon needs to run anything
# at all; Gatekeeper then asks the user to allow it once (System Settings -> Privacy & Security -> Open Anyway).
# With MACOS_SIGN_IDENTITY ("Developer ID Application: ...", already in the keychain) it is signed with the hardened
# runtime, and with MACOS_NOTARY_PROFILE (a `xcrun notarytool store-credentials` profile) the DMG is notarized and
# stapled. Neither exists yet (owner, 2026-12-10: unsigned for now).
set -euo pipefail

rid="${1:?usage: build.sh osx-arm64|osx-x64 [output folder]}"
case "$rid" in osx-arm64) arch=arm64 ;; osx-x64) arch=x64 ;; *) echo "unknown runtime: $rid" >&2; exit 2 ;; esac

root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${2:-$root/artifacts}"
project="$root/src/AgentFactory.App/AgentFactory.App.csproj"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$project" | head -1)"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "no version in $project" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
app="$work/Agent Factory.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$out"

echo "Publishing $version for $rid ..."
dotnet publish "$project" -c Release -r "$rid" --self-contained true -p:DebugType=None -o "$app/Contents/MacOS"
# Debug symbols some packages ship: not needed to run.
rm -f "$app/Contents/MacOS/"*.pdb

# Icon: an .icns from the 256 px PNG (the largest the owner's icon has).
png="$root/src/AgentFactory.App/Assets/agent-factory-icon.png"
set_dir="$work/AppIcon.iconset"
mkdir -p "$set_dir"
for size in 16 32 128 256; do
  sips -z "$size" "$size" "$png" --out "$set_dir/icon_${size}x${size}.png" >/dev/null
done
sips -z 64 64 "$png" --out "$set_dir/icon_32x32@2x.png" >/dev/null
sips -z 32 32 "$png" --out "$set_dir/icon_16x16@2x.png" >/dev/null
cp "$set_dir/icon_256x256.png" "$set_dir/icon_128x128@2x.png"
iconutil -c icns "$set_dir" -o "$app/Contents/Resources/AppIcon.icns"

sed -e "s/@VERSION@/$version/g" "$root/installer/macos/Info.plist" > "$app/Contents/Info.plist"
printf 'APPL????' > "$app/Contents/PkgInfo"
chmod +x "$app/Contents/MacOS/AgentFactory"

if [[ -n "${MACOS_SIGN_IDENTITY:-}" ]]; then
  echo "Signing with $MACOS_SIGN_IDENTITY ..."
  # Inside out: every native library and the executable first, then the bundle.
  find "$app/Contents/MacOS" -type f \( -name '*.dylib' -o -name 'AgentFactory' \) -print0 |
    xargs -0 codesign --force --timestamp --options runtime \
      --entitlements "$root/installer/macos/entitlements.plist" --sign "$MACOS_SIGN_IDENTITY"
  codesign --force --timestamp --options runtime \
    --entitlements "$root/installer/macos/entitlements.plist" --sign "$MACOS_SIGN_IDENTITY" "$app"
else
  echo "UNSIGNED: ad-hoc signature only (no MACOS_SIGN_IDENTITY). Gatekeeper will ask the user to allow the app once."
  codesign --force --deep --sign - "$app"
fi
codesign --verify --deep --strict "$app"

dmg="$out/AgentFactory-$version-macos-$arch.dmg"
stage="$work/dmg"
mkdir -p "$stage"
cp -R "$app" "$stage/"
ln -s /Applications "$stage/Applications"
rm -f "$dmg"
hdiutil create -volname "Agent Factory $version" -srcfolder "$stage" -fs HFS+ -format UDZO -ov "$dmg" >/dev/null

if [[ -n "${MACOS_SIGN_IDENTITY:-}" ]]; then
  codesign --force --timestamp --sign "$MACOS_SIGN_IDENTITY" "$dmg"
  if [[ -n "${MACOS_NOTARY_PROFILE:-}" ]]; then
    xcrun notarytool submit "$dmg" --keychain-profile "$MACOS_NOTARY_PROFILE" --wait
    xcrun stapler staple "$dmg"
  fi
fi

echo "Done: $dmg"
