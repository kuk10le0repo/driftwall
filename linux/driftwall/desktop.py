"""Linux desktop integration: displays, placing windows behind everything, pause signals,
autostart and the tray icon."""
from __future__ import annotations

import os
from pathlib import Path

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("Gdk", "3.0")
from gi.repository import Gdk, Gio, GLib, Gtk  # noqa: E402

from . import store  # noqa: E402

try:
    gi.require_version("GtkLayerShell", "0.1")
    from gi.repository import GtkLayerShell  # type: ignore
except (ValueError, ImportError):
    GtkLayerShell = None

try:
    gi.require_version("Wnck", "3.0")
    from gi.repository import Wnck  # type: ignore
except (ValueError, ImportError):
    Wnck = None

AppIndicator = None
for _ns in ("AyatanaAppIndicator3", "AppIndicator3"):
    try:
        gi.require_version(_ns, "0.1")
        AppIndicator = __import__("gi.repository." + _ns, fromlist=[_ns])
        break
    except (ValueError, ImportError):
        continue


def is_wayland() -> bool:
    display = Gdk.Display.get_default()
    return display is not None and type(display).__name__ == "WaylandDisplay"


def layer_shell_ok() -> bool:
    return bool(GtkLayerShell and is_wayland() and GtkLayerShell.is_supported())


def session_summary() -> str:
    if not is_wayland():
        return "X11"
    return "Wayland (layer-shell)" if layer_shell_ok() else "Wayland (no layer-shell)"


# ---------------------------------------------------------------- displays


def displays() -> list[dict]:
    """Connected monitors with a stable-ish id (make + model, de-duplicated by position)."""
    display = Gdk.Display.get_default()
    out, seen = [], {}
    for i in range(display.get_n_monitors()):
        m = display.get_monitor(i)
        g = m.get_geometry()
        name = " ".join(x for x in (m.get_manufacturer(), m.get_model()) if x).strip() or "Display"
        seen[name] = seen.get(name, 0) + 1
        out.append({"monitor": m, "name": name, "geometry": (g.x, g.y, g.width, g.height),
                    "scale": m.get_scale_factor(), "primary": m.is_primary()})
    for i, d in enumerate(out):
        suffix = f"@{d['geometry'][0]},{d['geometry'][1]}" if seen[d["name"]] > 1 else ""
        d["id"] = f"{d['name']}{suffix}"
        d["label"] = f"Display {i + 1}"
        w, h = d["geometry"][2] * d["scale"], d["geometry"][3] * d["scale"]
        d["detail"] = f"{w}×{h}"
    return out


# ---------------------------------------------------------------- wallpaper window placement


def make_desktop_window(window: Gtk.Window, display: dict) -> None:
    """Configures a window to sit behind everything on one monitor."""
    x, y, w, h = display["geometry"]
    window.set_decorated(False)
    window.set_skip_taskbar_hint(True)
    window.set_skip_pager_hint(True)
    window.set_accept_focus(False)
    window.set_focus_on_map(False)
    window.set_resizable(False)

    if layer_shell_ok():
        GtkLayerShell.init_for_window(window)
        GtkLayerShell.set_namespace(window, "driftwall")
        GtkLayerShell.set_layer(window, GtkLayerShell.Layer.BACKGROUND)
        GtkLayerShell.set_monitor(window, display["monitor"])
        for edge in (GtkLayerShell.Edge.TOP, GtkLayerShell.Edge.BOTTOM,
                     GtkLayerShell.Edge.LEFT, GtkLayerShell.Edge.RIGHT):
            GtkLayerShell.set_anchor(window, edge, True)
        GtkLayerShell.set_exclusive_zone(window, -1)
        GtkLayerShell.set_keyboard_mode(window, GtkLayerShell.KeyboardMode.NONE)
        window.set_default_size(w, h)
        return

    # X11 (and XWayland): a desktop-type window is kept below all normal windows.
    window.set_type_hint(Gdk.WindowTypeHint.DESKTOP)
    window.set_keep_below(True)
    window.stick()
    window.set_default_size(w, h)
    window.move(x, y)


def place(window: Gtk.Window, display: dict) -> None:
    x, y, w, h = display["geometry"]
    if layer_shell_ok():
        GtkLayerShell.set_monitor(window, display["monitor"])
        return
    window.move(x, y)
    window.resize(w, h)


# ---------------------------------------------------------------- pointer (parallax)


def pointer_position() -> tuple[int, int] | None:
    """Global mouse position in logical pixels. Only available on X11."""
    if is_wayland():
        return None
    seat = Gdk.Display.get_default().get_default_seat()
    pointer = seat.get_pointer() if seat else None
    if not pointer:
        return None
    _, x, y = pointer.get_position()
    return x, y


# ---------------------------------------------------------------- pause signals


def covered_displays(fullscreen: bool, maximized: bool, all_displays: list[dict]) -> set[str]:
    """Displays covered by a fullscreen (or maximized) window. X11 only (uses libwnck)."""
    covered: set[str] = set()
    if not (fullscreen or maximized) or Wnck is None or is_wayland():
        return covered
    screen = Wnck.Screen.get_default()
    if screen is None:
        return covered
    screen.force_update()
    workspace = screen.get_active_workspace()
    my_pid = os.getpid()
    for win in screen.get_windows():
        try:
            if win.get_pid() == my_pid or win.is_minimized():
                continue
            if win.get_window_type() not in (Wnck.WindowType.NORMAL, Wnck.WindowType.DIALOG):
                continue
            if workspace is not None and not win.is_visible_on_workspace(workspace):
                continue
            if not ((fullscreen and win.is_fullscreen()) or (maximized and win.is_maximized())):
                continue
            gx, gy, gw, gh = win.get_geometry()
            cx, cy = gx + gw // 2, gy + gh // 2
            for d in all_displays:
                x, y, w, h = d["geometry"]
                s = d["scale"]
                if x * s <= cx < (x + w) * s and y * s <= cy < (y + h) * s:
                    covered.add(d["id"])
        except Exception:  # windows can vanish mid-scan
            continue
    return covered


def on_battery() -> bool:
    supplies = Path("/sys/class/power_supply")
    mains = []
    try:
        for p in supplies.iterdir():
            if (p / "type").read_text().strip() == "Mains":
                mains.append((p / "online").read_text().strip() == "1")
    except OSError:
        return False
    return bool(mains) and not any(mains)


def watch_screen_lock(callback) -> None:
    """Calls callback(locked: bool) when the screensaver/lock screen turns on or off."""
    try:
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    except GLib.Error:
        return
    for iface in ("org.freedesktop.ScreenSaver", "org.gnome.ScreenSaver", "org.cinnamon.ScreenSaver",
                  "org.mate.ScreenSaver", "org.xfce.ScreenSaver"):
        bus.signal_subscribe(None, iface, "ActiveChanged", None, None, Gio.DBusSignalFlags.NONE,
                             lambda *a: callback(bool(a[5].unpack()[0])))


# ---------------------------------------------------------------- autostart

AUTOSTART = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config") / "autostart" / "driftwall.desktop"


def launch_command() -> str:
    exe = os.environ.get("DRIFTWALL_EXEC")
    if exe:
        return exe
    if Path("/usr/bin/driftwall").exists():
        return "/usr/bin/driftwall"
    launcher = Path(__file__).resolve().parent.parent / "driftwall.sh"
    return str(launcher) if launcher.exists() else "driftwall"


def set_autostart(enabled: bool) -> None:
    try:
        if enabled:
            AUTOSTART.parent.mkdir(parents=True, exist_ok=True)
            AUTOSTART.write_text(
                "[Desktop Entry]\nType=Application\nName=Driftwall\n"
                f"Exec={launch_command()} --tray\nIcon=driftwall\nX-GNOME-Autostart-enabled=true\n"
                "Comment=Animated desktop wallpapers\n", encoding="utf-8")
        else:
            AUTOSTART.unlink(missing_ok=True)
    except OSError as e:
        store.log("ERROR", f"Autostart: {e}")


# ---------------------------------------------------------------- tray


class Tray:
    """Tray icon via AppIndicator (works on KDE, XFCE, Cinnamon, MATE, and GNOME with the
    AppIndicator extension). Without it, run `driftwall` again to reopen the window."""

    def __init__(self, icon_path: Path, on_open, on_pause, on_mute, on_exit):
        self.available = AppIndicator is not None
        if not self.available:
            return
        menu = Gtk.Menu()
        item = Gtk.MenuItem(label="Open Driftwall")
        item.connect("activate", lambda *_: on_open())
        menu.append(item)
        self.pause_item = Gtk.CheckMenuItem(label="Pause wallpapers")
        self._pause_handler = self.pause_item.connect("toggled", lambda *_: on_pause())
        menu.append(self.pause_item)
        self.mute_item = Gtk.CheckMenuItem(label="Mute audio")
        self._mute_handler = self.mute_item.connect("toggled", lambda *_: on_mute())
        menu.append(self.mute_item)
        menu.append(Gtk.SeparatorMenuItem())
        item = Gtk.MenuItem(label="Exit")
        item.connect("activate", lambda *_: on_exit())
        menu.append(item)
        menu.show_all()

        self.indicator = AppIndicator.Indicator.new(
            "driftwall", str(icon_path), AppIndicator.IndicatorCategory.APPLICATION_STATUS)
        self.indicator.set_status(AppIndicator.IndicatorStatus.ACTIVE)
        self.indicator.set_title("Driftwall")
        self.indicator.set_menu(menu)

    def update(self, paused: bool, muted: bool) -> None:
        if not self.available:
            return
        for item, handler, value in ((self.pause_item, self._pause_handler, paused),
                                     (self.mute_item, self._mute_handler, muted)):
            item.handler_block(handler)
            item.set_active(value)
            item.handler_unblock(handler)

    def hide(self) -> None:
        if self.available:
            self.indicator.set_status(AppIndicator.IndicatorStatus.PASSIVE)
