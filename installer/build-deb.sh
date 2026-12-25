#!/usr/bin/env bash
# Builds a Debian/Ubuntu package of the Avalonia app: artifacts/yaparr_<version>_<arch>.deb
# Usage: installer/build-deb.sh <version> [amd64|arm64]
# Needs the .NET SDK and dpkg-deb (any Debian/Ubuntu machine, including a GitHub Actions ubuntu runner).
set -euo pipefail

version="${1:?usage: build-deb.sh <version> [amd64|arm64]}"
arch="${2:-amd64}"
case "$arch" in
  amd64) rid=linux-x64 ;;
  arm64) rid=linux-arm64 ;;
  *) echo "unknown architecture: $arch" >&2; exit 1 ;;
esac

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$root/artifacts"
stage="$out/deb-$arch"
repo="${GITHUB_REPOSITORY:-}"

rm -rf "$stage"
mkdir -p "$stage/opt/yaparr" "$stage/usr/bin" "$stage/usr/share/applications" "$stage/usr/share/icons/hicolor/256x256/apps" "$stage/usr/share/icons/hicolor/48x48/apps" "$stage/usr/share/doc/yaparr" "$stage/DEBIAN"

echo "Building Yaparr $version ($rid)"
# Invariant globalization removes the dependency on libicu, whose package name differs between releases.
dotnet publish "$root/apps/Yaparr.Desktop/Yaparr.Desktop.csproj" -c Release -r "$rid" --self-contained true \
  -p:Version="$version" -p:UpdateRepository="$repo" -p:InvariantGlobalization=true -p:DebugType=None \
  -o "$stage/opt/yaparr"

chmod 755 "$stage/opt/yaparr/Yaparr.Desktop"
cp "$root/LICENSE.txt" "$stage/usr/share/doc/yaparr/copyright"
cp "$root/COPYING" "$stage/usr/share/doc/yaparr/"
cp "$root/THIRD-PARTY-NOTICES.txt" "$root/THIRD-PARTY-NOTICES-SkiaSharp.txt" "$root/THIRD-PARTY-NOTICES-DeepFilterNet.txt" "$stage/usr/share/doc/yaparr/"
ln -s /opt/yaparr/Yaparr.Desktop "$stage/usr/bin/yaparr"
cp "$root/assets/logo/png/yaparr-256.png" "$stage/usr/share/icons/hicolor/256x256/apps/yaparr.png"
cp "$root/assets/logo/png/yaparr-48.png" "$stage/usr/share/icons/hicolor/48x48/apps/yaparr.png"

cat > "$stage/usr/share/applications/yaparr.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Yaparr
Comment=Serverless peer-to-peer chat
Exec=/opt/yaparr/Yaparr.Desktop %u
Icon=yaparr
Terminal=false
Categories=Network;Chat;InstantMessaging;
MimeType=x-scheme-handler/yaparr;
EOF

size_kb=$(du -sk "$stage/opt" | cut -f1)
cat > "$stage/DEBIAN/control" <<EOF
Package: yaparr
Version: $version
Section: net
Priority: optional
Architecture: $arch
Installed-Size: $size_kb
Maintainer: Yaparr <noreply@yaparr.invalid>
Depends: libc6, libfontconfig1, libx11-6, libice6, libsm6, libssl3 | libssl3t64
Recommends: libwayland-client0, libwayland-cursor0, libwayland-egl1, libxkbcommon0, libsecret-1-0, libstdc++6 (>= 13.2), libva2, libva-drm2, x11-xserver-utils, x11-utils, pulseaudio-utils, gstreamer1.0-tools, gstreamer1.0-pipewire
Description: Serverless peer-to-peer chat
 Chat with friends over the BitTorrent DHT without any server. Messages are
 signed by their senders and rooms need an invite to join.
EOF

# Refuses to replace the files of a Yaparr that is running (a program whose files change under it can fail in odd ways). The app's own updater closes
# it first; installing by hand with dpkg, apt or the software centre gets this message instead of a half-replaced program.
cat > "$stage/DEBIAN/preinst" <<'PREINST'
#!/bin/sh
set -e
case "$1" in
  install|upgrade)
    if command -v pgrep >/dev/null 2>&1 && pgrep -f '^/opt/yaparr/Yaparr\.Desktop' >/dev/null 2>&1; then
      echo "Yaparr is still running. Close it first (use Exit from its icon in the notification area, or from the menu), then install again." >&2
      exit 1
    fi
    ;;
esac
exit 0
PREINST
chmod 755 "$stage/DEBIAN/preinst"

deb="$out/yaparr_${version}_${arch}.deb"
dpkg-deb --root-owner-group --build "$stage" "$deb"
rm -rf "$stage"
echo "Created $deb"
