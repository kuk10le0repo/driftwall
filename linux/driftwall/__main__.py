"""Entry point: python3 -m driftwall [--tray]"""
import os
import sys


def _pick_backend() -> None:
    # GNOME's Wayland compositor has no layer-shell, so a native Wayland window can't sit behind
    # the desktop there. Run through XWayland instead, where a desktop-type window works.
    if "GDK_BACKEND" in os.environ:
        return
    forced = os.environ.get("DRIFTWALL_BACKEND")
    if forced:
        os.environ["GDK_BACKEND"] = forced
        return
    desktop = os.environ.get("XDG_CURRENT_DESKTOP", "").lower()
    if os.environ.get("XDG_SESSION_TYPE") == "wayland" and ("gnome" in desktop or "unity" in desktop):
        os.environ["GDK_BACKEND"] = "x11"


def run() -> int:
    _pick_backend()
    try:
        from .app import main
    except (ImportError, ValueError) as e:
        sys.stderr.write(
            f"Driftwall needs GTK 3 and WebKitGTK (WebKit2 4.1) for Python: {e}\n"
            "Debian/Ubuntu: sudo apt install python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.1\n"
            "Fedora: sudo dnf install python3-gobject gtk3 webkit2gtk4.1\n"
            "Arch: sudo pacman -S python-gobject gtk3 webkit2gtk-4.1\n")
        return 1
    return main()


if __name__ == "__main__":
    sys.exit(run())
