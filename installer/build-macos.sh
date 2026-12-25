#!/usr/bin/env bash
# Builds Yaparr.app for macOS and zips it: artifacts/Yaparr-<version>-macos-<arch>.zip
# Usage: installer/build-macos.sh <version> [arm64|x64]
# Run on a Mac (it needs sips, iconutil, codesign and ditto, which come with macOS and its command line tools, and the .NET SDK).
#
# The app is signed ad hoc (no Developer ID yet: docs/macos-parity.md, distribution). That is enough to run it on the Mac that built it and, once
# a person has opened it with right-click > Open (or removed the quarantine mark with xattr -dr com.apple.quarantine Yaparr.app), on another.
set -euo pipefail

version="${1:?usage: build-macos.sh <version> [arm64|x64]}"
arch="${2:-arm64}"
case "$arch" in
  arm64) rid=osx-arm64 ;;
  x64) rid=osx-x64 ;;
  *) echo "unknown architecture: $arch" >&2; exit 1 ;;
esac

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$root/artifacts"
stage="$out/macos-$arch"
app="$stage/Yaparr.app"
repo="${GITHUB_REPOSITORY:-}"

rm -rf "${stage:?}"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"

echo "Building Yaparr $version ($rid)"
# Invariant globalization removes the dependency on ICU, as on Linux.
dotnet publish "$root/apps/Yaparr.Desktop/Yaparr.Desktop.csproj" -c Release -r "$rid" --self-contained true \
  -p:Version="$version" -p:UpdateRepository="$repo" -p:InvariantGlobalization=true -p:DebugType=None \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
  -o "$app/Contents/MacOS"
# One program with the managed libraries inside it: macOS signs only Mach-O files in Contents/MacOS, and a loose .dll there makes the bundle unsignable.
mkdir -p "$app/Contents/Resources"
for f in "$app/Contents/MacOS/"*; do
  if [[ "$(file -b "$f")" != *Mach-O* ]]; then mv "$f" "$app/Contents/Resources/"; fi
done
ls -1 "$app/Contents/MacOS"
chmod 755 "$app/Contents/MacOS/Yaparr.Desktop"
# The program is built for $rid whatever the Mac it is built on (an Apple chip app is built on an Intel runner, which is cross-compiling, and is never run
# here), so say what it was built for: a build for the wrong chip would only show when someone ran it.
case "$arch" in arm64) want=arm64 ;; x64) want=x86_64 ;; esac
have="$(lipo -archs "$app/Contents/MacOS/Yaparr.Desktop")"
if [[ "$have" != "$want" ]]; then echo "Yaparr.Desktop is built for \"$have\", not \"$want\"" >&2; exit 1; fi
echo "Yaparr.Desktop is built for $have"

# The icon: the logo's PNGs as an iconset (each size once, and again at twice the size for Retina screens).
iconset="$stage/Yaparr.iconset"
mkdir -p "$iconset"
png="$root/assets/logo/png"
cp "$png/yaparr-16.png" "$iconset/icon_16x16.png"
cp "$png/yaparr-32.png" "$iconset/icon_16x16@2x.png"
cp "$png/yaparr-32.png" "$iconset/icon_32x32.png"
sips -z 64 64 "$png/yaparr-128.png" --out "$iconset/icon_32x32@2x.png" >/dev/null
cp "$png/yaparr-128.png" "$iconset/icon_128x128.png"
cp "$png/yaparr-256.png" "$iconset/icon_128x128@2x.png"
cp "$png/yaparr-256.png" "$iconset/icon_256x256.png"
cp "$png/yaparr-512.png" "$iconset/icon_256x256@2x.png"
cp "$png/yaparr-512.png" "$iconset/icon_512x512.png"
sips -z 1024 1024 "$png/yaparr-512.png" --out "$iconset/icon_512x512@2x.png" >/dev/null
iconutil -c icns "$iconset" -o "$app/Contents/Resources/Yaparr.icns"
rm -rf "${iconset:?}"

cp "$root/LICENSE.txt" "$root/COPYING" "$root/THIRD-PARTY-NOTICES.txt" "$root/THIRD-PARTY-NOTICES-SkiaSharp.txt" "$root/THIRD-PARTY-NOTICES-DeepFilterNet.txt" "$app/Contents/Resources/"

cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Yaparr</string>
  <key>CFBundleDisplayName</key><string>Yaparr</string>
  <key>CFBundleIdentifier</key><string>com.yaparr.Yaparr</string>
  <key>CFBundleExecutable</key><string>Yaparr.Desktop</string>
  <key>CFBundleIconFile</key><string>Yaparr</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.social-networking</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSMicrophoneUsageDescription</key><string>Yaparr uses the microphone for voice calls.</string>
  <key>NSCameraUsageDescription</key><string>Yaparr uses the camera for video calls.</string>
  <key>NSAudioCaptureUsageDescription</key><string>Yaparr records the sound of a window or screen you share, so the people watching can hear it.</string>
  <key>NSLocalNetworkUsageDescription</key><string>Yaparr finds friends on your local network.</string>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key><string>Yaparr link</string>
      <key>CFBundleURLSchemes</key><array><string>yaparr</string></array>
    </dict>
  </array>
</dict>
</plist>
EOF

# What the hardened runtime must allow: .NET compiles code as it runs, FFmpeg's libraries are loaded from the app's data folder (they are downloaded, so
# they are not signed with the app), and the microphone and camera are asked for.
cat > "$stage/Yaparr.entitlements" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>com.apple.security.cs.allow-jit</key><true/>
  <key>com.apple.security.cs.allow-unsigned-executable-memory</key><true/>
  <key>com.apple.security.cs.disable-library-validation</key><true/>
  <key>com.apple.security.device.audio-input</key><true/>
  <key>com.apple.security.device.camera</key><true/>
</dict>
</plist>
EOF

# Every library and the program, then the bundle.
identity="${CODESIGN_IDENTITY:--}"
# Signing the biggest libraries has failed on a runner whose clock jumped ("timestamps differ"), so each is tried a few times.
sign() {
  local try
  for try in 1 2 3; do
    codesign --force --sign "$identity" --options runtime --entitlements "$stage/Yaparr.entitlements" "$1" && return 0
    sleep 3
  done
  return 1
}
# Everything left in Contents/MacOS is a Mach-O file (the rest was moved to Resources above). A loop over the folder's files, not over the output of find:
# on an Intel runner two of the libraries were never visited that way and were left unsigned.
for file in "$app/Contents/MacOS/"*; do
  [[ "$file" == "$app/Contents/MacOS/Yaparr.Desktop" ]] && continue
  [[ "$(file -b "$file")" == *Mach-O* ]] && sign "$file"
done
sign "$app/Contents/MacOS/Yaparr.Desktop"
sign "$app"
if ! codesign --verify --deep --strict "$app"; then
  # Say which part is unsigned, since the message alone does not.
  file "$app/Contents/MacOS/"* || true
  exit 1
fi

zip="$out/Yaparr-$version-macos-$arch.zip"
rm -f "$zip"
ditto -c -k --keepParent "$app" "$zip"
echo "Built $zip"
