"""Driftwall for Linux: the application controller (tray, wallpapers, pause rules, schedules,
library window). Mirrors src/AppController.cs from the Windows app."""
from __future__ import annotations

import subprocess
import sys
import threading
from datetime import datetime

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("Gdk", "3.0")
from gi.repository import Gdk, Gio, GLib, Gtk  # noqa: E402

from . import desktop, server, store, web  # noqa: E402
from .wallpaper import WallpaperWindow  # noqa: E402

APP_ID = "io.github.kuk10le0repo.Driftwall"


class LibraryWindow(Gtk.Window):
    def __init__(self, app: "DriftwallApp"):
        super().__init__(title="Driftwall")
        self.app = app
        self.set_default_size(1180, 760)
        self.set_size_request(860, 580)
        self.set_icon_from_file(str(store.WEB / "ui" / "icon.png")) if (store.WEB / "ui" / "icon.png").exists() else None
        self.view = web.create_view(self._on_message, wallpaper=False)
        self.view.set_is_muted(True)
        self.dropped: tuple[float, list[str]] = (0.0, [])
        self.view.connect("drag-data-received", self._on_drag_data)
        self.add(self.view)
        self.view.load_uri(store.app_url("ui/index.html"))
        self.show_all()

    def _on_message(self, message):
        if isinstance(message, dict) and "cmd" in message:
            try:
                self.app.handle_command(self, message)
            except Exception as e:  # noqa: BLE001
                store.log("ERROR", f"UI command {message.get('cmd')}: {e}")
                self.toast(str(e), error=True)

    def _on_drag_data(self, _view, _ctx, _x, _y, data, _info, _time):
        # WebKit may hide file URIs from the page; remember them here as a fallback.
        try:
            uris = data.get_uris() or []
            paths = [GLib.filename_from_uri(u)[0] for u in uris if u.startswith("file://")]
            if paths:
                self.dropped = (GLib.get_monotonic_time() / 1e6, paths)
        except Exception:  # noqa: BLE001
            pass
        return False

    def take_dropped(self) -> list[str]:
        when, paths = self.dropped
        self.dropped = (0.0, [])
        return paths if GLib.get_monotonic_time() / 1e6 - when < 10 else []

    def send(self, payload) -> None:
        web.send(self.view, payload)

    def toast(self, message: str, error: bool = False) -> None:
        self.send({"type": "toast", "message": message, "error": error})


class DriftwallApp(Gtk.Application):
    def __init__(self):
        super().__init__(application_id=APP_ID, flags=Gio.ApplicationFlags.HANDLES_COMMAND_LINE)
        self.windows: dict[str, WallpaperWindow] = {}
        self.library = store.Library()
        self.settings: store.Settings | None = None
        self.library_window: LibraryWindow | None = None
        self.tray = None
        self.user_paused = False
        self.locked = False
        self.status = "Starting"
        self.force_reload: set[str] = set()
        self.last_pointer = None
        self.started = False
        self._rebuild_pending = 0

    # ------------------------------------------------------------ startup

    def do_command_line(self, command_line):
        args = command_line.get_arguments()[1:]
        if not self.started:
            self.started = True
            self.startup_app(show_library="--tray" not in args)
        else:
            self.show_library()  # launched again: bring up the window
        return 0

    def startup_app(self, show_library: bool) -> None:
        self.hold()  # keep running with no windows open
        store.ensure()
        store.BASE_URL = server.start()
        self.settings = store.Settings.load()
        first = self.library.load()
        seeded = self.settings.get("seededSamples")
        if seeded is None:
            seeded = [] if first else ["sample-aurora", "sample-fireflies", "sample-tides"]
        found = self.library.seed_samples(seeded)
        self.settings["seededSamples"] = sorted(set(seeded) | set(found))
        if first and not self.settings.get("allId"):
            peaks = self.library.get("sample-peaks") or (self.library.items[0] if self.library.items else None)
            self.settings["allId"] = peaks["id"] if peaks else None
        self.settings.save()
        if self.settings["startWithWindows"]:
            desktop.set_autostart(True)

        store.log("INFO", f"Starting on {desktop.session_summary()}")
        icon = store.WEB / "ui" / "icon.png"
        self.tray = desktop.Tray(icon, self.show_library, self.toggle_pause, self.toggle_mute, self.quit_app)
        if not self.tray.available:
            store.log("INFO", "No AppIndicator support; run driftwall again to reopen the window.")

        screen = Gdk.Screen.get_default()
        screen.connect("monitors-changed", lambda *_: self.schedule_rebuild())
        desktop.watch_screen_lock(self._on_lock)

        self.rebuild()
        GLib.timeout_add_seconds(1, self.tick)
        GLib.timeout_add(33, self.feed_pointer)
        if show_library:
            self.show_library()

    # ------------------------------------------------------------ wallpapers

    def exists(self, item_id) -> bool:
        return self.library.get(item_id) is not None

    def resolve(self, display_id: str) -> str | None:
        return self.settings.resolve(display_id, datetime.now(), self.exists)

    def schedule_rebuild(self) -> None:
        if self._rebuild_pending:
            GLib.source_remove(self._rebuild_pending)
        self._rebuild_pending = GLib.timeout_add(1200, self._do_scheduled_rebuild)

    def _do_scheduled_rebuild(self):
        self._rebuild_pending = 0
        self.rebuild()
        return False

    def rebuild(self) -> None:
        displays = desktop.displays()
        ids = {d["id"] for d in displays}
        for gone in [k for k in self.windows if k not in ids]:
            self.windows.pop(gone).close_window()

        for d in displays:
            item = self.library.get(self.resolve(d["id"]))
            window = self.windows.get(d["id"])
            if item is None:
                if window:
                    self.windows.pop(d["id"]).close_window()
                continue
            if window is None:
                window = WallpaperWindow(d)
                self.windows[d["id"]] = window
            else:
                window.reposition(d)
            if window.item_id != item["id"] or item["id"] in self.force_reload:
                window.load_item(item, self.settings, transition=True)
        self.force_reload.clear()
        self.update_status()
        self.push_state()

    # ------------------------------------------------------------ pause rules & schedule

    def tick(self):
        displays = desktop.displays()
        # Schedules: switch any display whose wallpaper is due to change.
        if any(store.Settings._active(s) for s in self.settings["schedules"].values()):
            for d in displays:
                w = self.windows.get(d["id"])
                if self.resolve(d["id"]) != (w.item_id if w else None):
                    self.rebuild()
                    break

        reason = None
        if self.user_paused:
            reason = "Paused"
        elif self.settings["pauseOnLock"] and self.locked:
            reason = "Paused while locked"
        elif self.settings["pauseOnBattery"] and desktop.on_battery():
            reason = "Paused on battery"
        covered = set() if reason else desktop.covered_displays(
            self.settings["pauseOnFullscreen"], self.settings["pauseOnMaximized"], displays)

        for display_id, w in self.windows.items():
            w.set_paused(reason is not None or display_id in covered)

        if not self.windows:
            status = "No wallpaper set"
        elif reason:
            status = reason
        elif covered and len(covered) >= len(self.windows):
            status = "Paused for a fullscreen app"
        elif covered:
            status = "Playing (paused behind an app)"
        else:
            status = "Playing"
        if status != self.status:
            self.status = status
            self.push_state()
        return True

    def update_status(self) -> None:
        if not self.windows:
            self.status = "No wallpaper set"
        if self.tray:
            self.tray.update(self.user_paused, self.settings["muted"])

    def feed_pointer(self):
        if not self.windows:
            return True
        pos = desktop.pointer_position()
        if pos is None or pos == self.last_pointer:
            return True
        self.last_pointer = pos
        px, py = pos
        for w in self.windows.values():
            if not w.is_layered:
                continue
            x, y, width, height = w.display["geometry"]
            nx = ny = 0.0
            if x <= px < x + width and y <= py < y + height and width and height:
                nx = (px - x) / width * 2 - 1
                ny = (py - y) / height * 2 - 1
            w.post_pointer(nx, ny)
        return True

    def _on_lock(self, locked: bool) -> None:
        self.locked = locked
        self.tick()

    def toggle_pause(self) -> None:
        self.user_paused = not self.user_paused
        self.update_status()
        self.tick()
        self.push_state()

    def toggle_mute(self) -> None:
        self.settings["muted"] = not self.settings["muted"]
        self.settings.save()
        for w in self.windows.values():
            w.apply_settings(self.settings)
        self.update_status()
        self.push_state()

    # ------------------------------------------------------------ library window

    def show_library(self) -> None:
        if self.library_window is None:
            self.library_window = LibraryWindow(self)
            self.library_window.connect("destroy", self._library_closed)
        self.library_window.present()

    def _library_closed(self, *_):
        self.library_window = None

    def push_state(self) -> None:
        if self.library_window:
            self.library_window.send({"type": "state", "state": self.build_state()})

    def build_state(self) -> dict:
        displays = desktop.displays()
        items = []
        for i in self.library.items:
            layered = i["type"] == "layered"
            items.append({**{k: i.get(k) for k in ("id", "title", "type", "builtIn", "source")},
                          "url": store.Scenes.player_url(i["id"]) if layered else store.media_url(i),
                          "thumb": store.Scenes.thumb_url(i["id"]) if layered else None})
        s = self.settings
        return {
            "items": items,
            "displays": [{k: d[k] for k in ("id", "label", "detail", "primary")} for d in displays],
            "current": {d["id"]: self.resolve(d["id"]) for d in displays},
            "schedules": s["schedules"],
            "sameOnAll": s["sameOnAll"], "allId": s["allId"], "assignments": s["assignments"],
            "settings": {k: s[k] for k in ("pauseOnFullscreen", "pauseOnMaximized", "pauseOnBattery", "pauseOnLock",
                                           "muted", "volume", "fit", "startWithWindows", "transitionSeconds")},
            "paused": self.user_paused,
            "status": self.status,
            "platform": "linux",
        }

    def display_ids(self) -> list[str]:
        return [d["id"] for d in desktop.displays()]

    def handle_command(self, ui: LibraryWindow, msg: dict) -> None:
        cmd = msg.get("cmd")
        s = self.settings

        if cmd == "ready":
            pass
        elif cmd == "addFiles":
            self.import_files(ui, web.file_chooser(ui, "Add wallpapers"))
            return
        elif cmd in ("addDropped", "addLayersDropped"):
            paths = [p for p in msg.get("paths", []) if isinstance(p, str)]
            recorded = ui.take_dropped()
            if not paths:
                paths = recorded
            if cmd == "addDropped":
                self.import_files(ui, paths)
            else:
                self.add_layers(ui, msg.get("id", ""), paths)
            return
        elif cmd == "addUrl":
            item = self.library.add_url(msg.get("url", ""))
            ui.toast(f"Added {item['title']}")
        elif cmd == "apply":
            if not self.library.get(msg.get("id")):
                return
            target = msg.get("target") or "all"
            if s.stop_schedules(target, self.display_ids()):
                ui.toast("Schedule turned off so your pick stays on")
            s.assign(target, msg["id"], self.display_ids())
            self.rebuild()
            return
        elif cmd == "clear":
            target = msg.get("target") or "all"
            if s.stop_schedules(target, self.display_ids()):
                ui.toast("Schedule turned off")
            s.assign(target, None, self.display_ids())
            self.rebuild()
            return
        elif cmd == "setSchedule":
            slots = []
            for x in (msg.get("slots") or [])[:48]:
                t, item_id = str(x.get("time", "")), str(x.get("itemId", ""))
                if store.slot_minutes(t) < 0 or not self.library.get(item_id):
                    continue
                slots = [y for y in slots if y["time"] != t] + [{"time": t, "itemId": item_id}]
            slots.sort(key=lambda y: store.slot_minutes(y["time"]))
            s["schedules"][msg.get("target") or "all"] = {"enabled": bool(msg.get("enabled")), "slots": slots}
            s.save()
            self.rebuild()
            return
        elif cmd == "rename":
            self.library.rename(msg.get("id", ""), msg.get("title", ""))
        elif cmd == "remove":
            item_id = msg.get("id", "")
            if s.uses(item_id):
                s.forget(item_id)
                s.save()
                self.rebuild()
            self.library.remove(item_id)
        elif cmd == "createLayered":
            item = store.Scenes.create(msg.get("title", ""))
            self.library.add(item)
            self.push_state()
            self.open_editor(ui, item)
            return
        elif cmd == "editLayered":
            item = self.library.get(msg.get("id"))
            if item and item["type"] == "layered":
                self.open_editor(ui, item)
            return
        elif cmd == "addLayers":
            self.add_layers(ui, msg.get("id", ""), web.file_chooser(ui, "Add layers"))
            return
        elif cmd == "saveScene":
            item = self.library.get(msg.get("id"))
            if not item or item["type"] != "layered" or not isinstance(msg.get("scene"), dict):
                return
            doc = store.Scenes.sanitize(item["id"], msg["scene"])
            store.Scenes.save(item["id"], doc)
            if (msg.get("title") or "").strip():
                self.library.rename(item["id"], msg["title"])
            self.force_reload.add(item["id"])
            if msg.get("apply"):
                target = msg.get("target") or "all"
                s.stop_schedules(target, self.display_ids())
                s.assign(target, item["id"], self.display_ids())
            self.rebuild()
            ui.send({"type": "sceneSaved", "id": item["id"], "scene": doc})
            ui.toast("Saved and set as wallpaper" if msg.get("apply") else "Saved")
        elif cmd == "editorClosed":
            item = self.library.get(msg.get("id"))
            if item and item["type"] == "layered":
                store.Scenes.collect_garbage(item["id"])
            return
        elif cmd == "setting":
            self.apply_setting(msg.get("key"), msg.get("value"))
        elif cmd == "togglePause":
            self.toggle_pause()
            return
        elif cmd == "openFolder":
            subprocess.Popen(["xdg-open", str(store.ROOT)])
            return
        self.push_state()

    def open_editor(self, ui: LibraryWindow, item: dict) -> None:
        ui.send({"type": "openEditor", "id": item["id"], "title": item["title"],
                 "scene": store.Scenes.read(item["id"]), "base": store.media_base(item["id"])})

    def _in_background(self, work, done) -> None:
        """Runs work() on a thread (file copies), then done(result) on the main loop."""
        def run():
            result = work()
            GLib.idle_add(lambda: done(result) or False)
        threading.Thread(target=run, daemon=True).start()

    def import_files(self, ui: LibraryWindow, paths: list[str]) -> None:
        if not paths:
            return

        def work():
            added, errors = [], []
            for p in paths:
                try:
                    added.append(store.Library.import_file(p))
                except Exception as e:  # noqa: BLE001
                    store.log("ERROR", f"Import {p}: {e}")
                    errors.append(str(e))
            return added, errors

        def done(result):
            added, errors = result
            for item in added:
                self.library.add(item)
            if errors:
                ui.toast(errors[0] + (f" (and {len(errors) - 1} more)" if len(errors) > 1 else ""), error=True)
            elif added:
                ui.toast("Wallpaper added" if len(added) == 1 else f"{len(added)} wallpapers added")
            self.push_state()

        self._in_background(work, done)

    def add_layers(self, ui: LibraryWindow, item_id: str, paths: list[str]) -> None:
        item = self.library.get(item_id)
        if not item or item["type"] != "layered" or not paths:
            return

        def work():
            layers, errors = [], []
            for p in paths:
                try:
                    layers.append(store.Scenes.import_layer(item_id, p))
                except Exception as e:  # noqa: BLE001
                    store.log("ERROR", f"Add layer {p}: {e}")
                    errors.append(str(e))
            return layers, errors

        def done(result):
            layers, errors = result
            if layers:
                ui.send({"type": "layersAdded", "id": item_id, "layers": layers})
            if errors:
                ui.toast(errors[0] + (f" (and {len(errors) - 1} more)" if len(errors) > 1 else ""), error=True)

        self._in_background(work, done)

    def apply_setting(self, key, value) -> None:
        s = self.settings
        if key in ("pauseOnFullscreen", "pauseOnMaximized", "pauseOnBattery", "pauseOnLock", "muted"):
            s[key] = value is True
        elif key == "volume" and isinstance(value, (int, float)):
            s[key] = int(max(0, min(100, value)))
        elif key == "transitionSeconds" and isinstance(value, (int, float)):
            s[key] = round(max(0.0, min(30.0, float(value))), 1)
        elif key == "fit" and value in ("cover", "contain", "fill"):
            s[key] = value
        elif key == "startWithWindows":
            s[key] = value is True
            desktop.set_autostart(s[key])
        else:
            return
        s.save()
        for w in self.windows.values():
            w.apply_settings(s)
        self.update_status()
        self.tick()

    # ------------------------------------------------------------ shutdown

    def quit_app(self) -> None:
        for w in list(self.windows.values()):
            w.close_window()
        self.windows.clear()
        if self.library_window:
            self.library_window.destroy()
        if self.tray:
            self.tray.hide()
        self.release()
        self.quit()


def main() -> int:
    app = DriftwallApp()
    return app.run(sys.argv)
