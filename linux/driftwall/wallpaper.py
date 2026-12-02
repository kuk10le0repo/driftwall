"""One wallpaper window per monitor, kept behind everything else."""
from __future__ import annotations

import json
import re

import gi

try:
    import cairo  # noqa: F401  (needed so snapshots can be converted; package python3-gi-cairo)
except ImportError:
    cairo = None

gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
from gi.repository import GLib, Gtk, WebKit2  # noqa: E402

from . import desktop, store, web  # noqa: E402

FADE_SCRIPT = """
(() => {
  const url = __URL__, ms = __MS__;
  const ready = () => window.chrome.webview.postMessage('driftwall:fade-ready');
  const img = new Image();
  img.onload = () => {
    const d = document.createElement('div');
    d.style.cssText = 'position:fixed;inset:0;z-index:2147483647;pointer-events:none;background:#000 center/100% 100% no-repeat;opacity:1;transition:opacity ' + ms + 'ms ease-in-out';
    d.style.backgroundImage = 'url("' + url + '")';
    document.documentElement.appendChild(d);
    window.__driftwallFade = () => {
      window.__driftwallFade = null;
      requestAnimationFrame(() => requestAnimationFrame(() => { d.style.opacity = '0'; }));
      setTimeout(() => d.remove(), ms + 400);
    };
    ready();
  };
  img.onerror = ready;
  img.src = url;
})();
"""


def player_url(item: dict, settings: dict) -> str:
    from urllib.parse import quote
    url = store.media_url(item)
    if item["type"] in ("video", "gif", "image"):
        kind = "video" if item["type"] == "video" else "image"
        return store.app_url(f"player/player.html?type={kind}&src={quote(url, safe='')}"
                             f"&fit={quote(settings['fit'])}&volume={int(settings['volume'])}")
    if item["type"] == "layered":
        return store.Scenes.player_url(item["id"])
    return url


class WallpaperWindow(Gtk.Window):
    def __init__(self, display: dict):
        super().__init__(title="Driftwall wallpaper")
        self.display = display
        self.item_id: str | None = None
        self.is_layered = False
        self._paused = False
        self._want_paused = False
        self._busy = False
        self._waiting_fade = False
        self._fade_script: WebKit2.UserScript | None = None
        self._fade_timer = 0
        self._frame = None  # cairo surface of the frozen frame

        desktop.make_desktop_window(self, display)

        self.view = web.create_view(self._on_message, wallpaper=True)
        self.view.set_background_color(_black())
        self.view.connect("load-changed", self._on_load_changed)

        self.canvas = Gtk.DrawingArea()
        self.canvas.connect("draw", self._draw_frame)

        self.stack = Gtk.Stack()
        self.stack.set_transition_type(Gtk.StackTransitionType.NONE)
        self.stack.add_named(self.view, "web")
        self.stack.add_named(self.canvas, "frame")
        self.add(self.stack)
        self.show_all()
        self.stack.set_visible_child_name("web")

    # ------------------------------------------------------------ helpers

    @property
    def is_paused(self) -> bool:
        return self._paused or self._want_paused

    def reposition(self, display: dict) -> None:
        self.display = display
        desktop.place(self, display)

    def _draw_frame(self, widget, cr):
        cr.set_source_rgb(0, 0, 0)
        cr.paint()
        if self._frame is not None:
            alloc = widget.get_allocation()
            fw, fh = self._frame.get_width(), self._frame.get_height()
            if fw and fh:
                cr.scale(alloc.width / fw, alloc.height / fh)
                cr.set_source_surface(self._frame, 0, 0)
                cr.paint()
        return True

    def _snapshot(self, then) -> None:
        """Captures what's on screen into self._frame, then calls then()."""
        def done(view, result):
            try:
                self._frame = view.get_snapshot_finish(result)
            except Exception as e:  # noqa: BLE001
                self._frame = None
                store.log("ERROR", f"Snapshot: {getattr(e, 'message', e)}")
            then()
        self.view.get_snapshot(WebKit2.SnapshotRegion.VISIBLE, WebKit2.SnapshotOptions.NONE, None, done)

    def _show_frame(self) -> None:
        self.canvas.queue_draw()
        self.stack.set_visible_child_name("frame")

    def _show_web(self) -> None:
        self.stack.set_visible_child_name("web")
        self._frame = None

    # ------------------------------------------------------------ loading & crossfade

    def load_item(self, item: dict, settings: dict, transition: bool) -> None:
        fade = transition and self.item_id is not None and settings.get("transitionSeconds", 0) > 0.05
        self.item_id = item["id"]
        self.is_layered = item["type"] == "layered"
        self.view.set_is_muted(bool(settings["muted"]))
        url = player_url(item, settings)

        def navigate(frame_url: str | None):
            self._paused = False
            if frame_url:
                ms = int(round(settings["transitionSeconds"] * 1000))
                self._set_fade_script(FADE_SCRIPT.replace("__URL__", json.dumps(frame_url))
                                      .replace("__MS__", str(ms)))
                self._waiting_fade = True
                self._show_frame()
                if self._fade_timer:
                    GLib.source_remove(self._fade_timer)
                self._fade_timer = GLib.timeout_add(4000, self._fade_timeout)
            else:
                self._set_fade_script(None)
                self._waiting_fade = False
                self._show_web()
            self.view.load_uri(url)

        if not fade:
            navigate(None)
        elif self._paused and self._frame is not None:
            navigate(self._save_frame())
        else:
            self._snapshot(lambda: navigate(self._save_frame()))

    def _save_frame(self) -> str | None:
        if self._frame is None:
            return None
        try:
            name = "fade-" + re.sub(r"[^A-Za-z0-9]", "", self.display["id"]) + ".png"
            self._frame.write_to_png(str(store.CACHE / name))
            return store.cache_url(name) + f"?v={GLib.get_monotonic_time()}"
        except Exception as e:  # noqa: BLE001
            store.log("ERROR", f"Save transition frame: {e}")
            return None

    def _set_fade_script(self, source: str | None) -> None:
        manager = self.view.get_user_content_manager()
        if self._fade_script is not None:
            manager.remove_script(self._fade_script)
            self._fade_script = None
        if source:
            self._fade_script = WebKit2.UserScript(source, WebKit2.UserContentInjectedFrames.TOP_FRAME,
                                                   WebKit2.UserScriptInjectionTime.END, None, None)
            manager.add_script(self._fade_script)

    def _on_load_changed(self, view, event):
        if event == WebKit2.LoadEvent.FINISHED and self._fade_script is not None:
            # The cover script ran for this page; don't inject it into later navigations.
            GLib.idle_add(lambda: self._set_fade_script(None) or False)

    def _on_message(self, message):
        if message == "driftwall:fade-ready":
            self._finish_fade()
        elif isinstance(message, str) and message.startswith("driftwall:perf "):
            store.log("INFO", f"Layered wallpaper on {self.display['id']}: {message[15:400]}")

    def _fade_timeout(self):
        self._fade_timer = 0
        self._finish_fade()
        return False

    def _finish_fade(self) -> None:
        if self._fade_timer:
            GLib.source_remove(self._fade_timer)
            self._fade_timer = 0
        if not self._waiting_fade:
            return
        self._waiting_fade = False
        if self._paused:
            return  # stays frozen; resume reveals the page
        self._show_web()
        web.run(self.view, "window.__driftwallFade && window.__driftwallFade()")

    # ------------------------------------------------------------ settings, parallax, pause

    def apply_settings(self, settings: dict) -> None:
        self.view.set_is_muted(bool(settings["muted"]))
        web.run(self.view,
                f"window.__driftwall && __driftwall.setVolume && __driftwall.setVolume({int(settings['volume'])});"
                f"window.__driftwall && __driftwall.setFit && __driftwall.setFit({json.dumps(settings['fit'])});")

    def post_pointer(self, x: float, y: float) -> None:
        if self.is_layered and not self.is_paused and not self._waiting_fade:
            web.send(self.view, {"type": "pointer", "x": round(x, 4), "y": round(y, 4)})

    def set_paused(self, paused: bool) -> None:
        """Pausing freezes the current frame, stops media and hides the page (which stops its
        animation timers). Resuming shows the page again."""
        self._want_paused = paused
        if self._busy or self._paused == paused:
            return
        if paused:
            self._busy = True

            def frozen():
                self._busy = False
                web.run(self.view, "window.__driftwall && __driftwall.pause()")
                if self._frame is not None or self._waiting_fade:
                    self._show_frame()  # without a frame, keep the (paused) page rather than black
                self._paused = True
                if not self._want_paused:
                    self.set_paused(False)

            if self._waiting_fade:
                frozen()  # the old frame is already showing
            else:
                self._snapshot(frozen)
        else:
            self._paused = False
            if self._waiting_fade:
                return
            self._show_web()
            web.run(self.view, "window.__driftwall && __driftwall.resume();"
                               "window.__driftwallFade && window.__driftwallFade()")
            if self._want_paused:
                self.set_paused(True)

    def close_window(self) -> None:
        if self._fade_timer:
            GLib.source_remove(self._fade_timer)
            self._fade_timer = 0
        self.view.stop_loading()
        self.destroy()


def _black():
    gi.require_version("Gdk", "3.0")
    from gi.repository import Gdk
    c = Gdk.RGBA()
    c.parse("#000")
    return c
