#!/bin/sh
# Installs Driftwall for the current user (no root needed) from an unpacked release tarball.
# Usage: ./install.sh          install to ~/.local
#        ./install.sh --remove  uninstall
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"
DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
DEST="$DATA/driftwall-app"
BIN="$HOME/.local/bin"

if [ "$1" = "--remove" ]; then
  rm -rf "$DEST" "$BIN/driftwall" "$DATA/applications/driftwall.desktop" \
         "$DATA/icons/hicolor/256x256/apps/driftwall.png"
  rm -f "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/driftwall.desktop"
  echo "Driftwall removed. Your wallpapers are still in $DATA/driftwall."
  exit 0
fi

/usr/bin/python3 - <<'PY' || MISSING=1
import gi
gi.require_version("Gtk", "3.0"); gi.require_version("WebKit2", "4.1")
from gi.repository import Gtk, WebKit2
import cairo
PY
if [ -n "$MISSING" ]; then
  echo
  echo "Driftwall needs GTK 3 and WebKitGTK for Python. Install them first:"
  echo "  Debian/Ubuntu/Mint: sudo apt install python3-gi python3-gi-cairo gir1.2-gtk-3.0 gir1.2-webkit2-4.1 gstreamer1.0-plugins-good gstreamer1.0-libav"
  echo "                      (optional) gir1.2-ayatanaappindicator3-0.1 gir1.2-wnck-3.0 gir1.2-gtklayershell-0.1"
  echo "  Fedora:             sudo dnf install python3-gobject python3-cairo gtk3 webkit2gtk4.1 gstreamer1-plugins-good libappindicator-gtk3 libwnck3 gtk-layer-shell"
  echo "  Arch:               sudo pacman -S python-gobject python-cairo gtk3 webkit2gtk-4.1 gst-plugins-good gst-libav libayatana-appindicator libwnck3 gtk-layer-shell"
  exit 1
fi

rm -rf "$DEST"
mkdir -p "$DEST" "$BIN" "$DATA/applications" "$DATA/icons/hicolor/256x256/apps"
cp -r "$HERE/driftwall" "$HERE/web" "$HERE/driftwall.sh" "$DEST/"
chmod +x "$DEST/driftwall.sh"
ln -sf "$DEST/driftwall.sh" "$BIN/driftwall"
cp "$HERE/driftwall.png" "$DATA/icons/hicolor/256x256/apps/driftwall.png"
sed "s|^Exec=.*|Exec=$BIN/driftwall|" "$HERE/driftwall.desktop" > "$DATA/applications/driftwall.desktop"
command -v update-desktop-database >/dev/null && update-desktop-database "$DATA/applications" 2>/dev/null || true
echo "Driftwall installed. Start it from your app menu, or run: $BIN/driftwall"
