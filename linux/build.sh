#!/bin/sh
# Builds dist/driftwall-<ver>-linux.tar.gz and dist/driftwall_<ver>_all.deb.
set -e
cd "$(dirname "$0")"
VER=$(sed -n 's/^__version__ = "\(.*\)"/\1/p' driftwall/__init__.py)
OUT="$PWD/dist"; rm -rf "$OUT"; mkdir -p "$OUT"
copy_pkg() { mkdir -p "$1/driftwall"; cp driftwall/*.py "$1/driftwall/"; cp -r ../web "$1/web"; }

# --- tarball
T="$OUT/driftwall-$VER-linux"
copy_pkg "$T"
cp driftwall.sh driftwall.desktop install.sh "$T/"
cp ../assets/driftwall.png "$T/driftwall.png"
tar -C "$OUT" -czf "$OUT/driftwall-$VER-linux.tar.gz" "driftwall-$VER-linux"

# --- .deb
D="$OUT/deb"
copy_pkg "$D/usr/share/driftwall"
cp driftwall.sh "$D/usr/share/driftwall/"
mkdir -p "$D/usr/bin" "$D/usr/share/applications" "$D/usr/share/icons/hicolor/256x256/apps" "$D/DEBIAN"
ln -s ../share/driftwall/driftwall.sh "$D/usr/bin/driftwall"
cp driftwall.desktop "$D/usr/share/applications/driftwall.desktop"
cp ../assets/driftwall.png "$D/usr/share/icons/hicolor/256x256/apps/driftwall.png"
SIZE=$(du -sk "$D/usr" | cut -f1)
cat > "$D/DEBIAN/control" <<CTRL
Package: driftwall
Version: $VER
Architecture: all
Maintainer: kuk10le0repo <kuk10le0repo@users.noreply.github.com>
Installed-Size: $SIZE
Depends: python3 (>= 3.9), python3-gi, python3-gi-cairo, gir1.2-gtk-3.0, gir1.2-webkit2-4.1, gstreamer1.0-plugins-good
Recommends: gstreamer1.0-libav, gir1.2-ayatanaappindicator3-0.1, gir1.2-wnck-3.0, gir1.2-gtklayershell-0.1
Section: graphics
Priority: optional
Homepage: https://github.com/kuk10le0repo/driftwall
Description: Animated desktop wallpapers
 Driftwall puts videos, GIFs, web pages and layered parallax scenes on your
 desktop, one per monitor, with time-of-day schedules and crossfades. It pauses
 behind fullscreen apps, on battery and when the screen is locked.
CTRL
find "$D" -type d -exec chmod 755 {} +
find "$D/usr" -type f -exec chmod 644 {} +
chmod 755 "$D/usr/share/driftwall/driftwall.sh"
dpkg-deb --root-owner-group --build "$D" "$OUT/driftwall_${VER}_all.deb" >/dev/null
rm -rf "$D"
ls -la "$OUT"
