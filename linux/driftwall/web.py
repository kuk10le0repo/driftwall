"""WebKitGTK views that speak the same messaging API as the Windows app's WebView2
(window.chrome.webview.postMessage / addEventListener('message')), so the shared web UI and
player pages run unchanged."""
from __future__ import annotations

import json

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
from gi.repository import Gtk, WebKit2  # noqa: E402

from . import store  # noqa: E402

SHIM = """
(() => {
  if (window.top !== window || (window.chrome && window.chrome.webview)) return;
  const handler = window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.driftwall;
  const listeners = [];
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    postMessage(message) { if (handler) handler.postMessage(JSON.stringify(message)); },
    addEventListener(type, cb) { if (type === 'message') listeners.push(cb); },
    removeEventListener(type, cb) { const i = listeners.indexOf(cb); if (i >= 0) listeners.splice(i, 1); },
    // Dropped files arrive as file:// URIs on Linux (see app.js).
    postPaths(message, paths) { if (handler) handler.postMessage(JSON.stringify({ ...message, paths })); },
  };
  window.__driftwallDispatch = (data) => {
    for (const cb of listeners.slice()) { try { cb({ data }); } catch (e) { console.error(e); } }
  };
})();
"""

BRIDGE = """
(() => {
  if (window.top !== window) return;
  const media = () => document.querySelectorAll('video,audio');
  window.__driftwall = {
    pause() { media().forEach(m => { if (!m.paused) { m.dataset.dwWasPlaying = '1'; m.pause(); } }); },
    resume() { media().forEach(m => { if (m.dataset.dwWasPlaying) { delete m.dataset.dwWasPlaying; m.play().catch(() => {}); } }); },
  };
})();
"""

def create_view(on_message, wallpaper: bool) -> WebKit2.WebView:
    manager = WebKit2.UserContentManager()
    manager.add_script(WebKit2.UserScript(SHIM, WebKit2.UserContentInjectedFrames.TOP_FRAME,
                                          WebKit2.UserScriptInjectionTime.START, None, None))
    if wallpaper:
        manager.add_script(WebKit2.UserScript(BRIDGE, WebKit2.UserContentInjectedFrames.TOP_FRAME,
                                              WebKit2.UserScriptInjectionTime.START, None, None))
    manager.register_script_message_handler("driftwall")

    def received(_manager, result):
        try:
            raw = result.get_js_value().to_string()
            on_message(json.loads(raw))
        except Exception as e:  # noqa: BLE001
            store.log("ERROR", f"Message from page: {e}")

    manager.connect("script-message-received::driftwall", received)

    view = WebKit2.WebView.new_with_user_content_manager(manager)
    s = view.get_settings()
    s.set_enable_developer_extras(bool(__import__("os").environ.get("DRIFTWALL_DEBUG")))
    s.set_media_playback_requires_user_gesture(False)
    s.set_enable_webgl(True)
    s.set_enable_media(True)
    s.set_enable_mediasource(True)
    s.set_javascript_can_open_windows_automatically(False)
    s.set_enable_back_forward_navigation_gestures(False)
    s.set_hardware_acceleration_policy(WebKit2.HardwareAccelerationPolicy.ALWAYS)
    s.set_enable_write_console_messages_to_stdout(bool(__import__("os").environ.get("DRIFTWALL_DEBUG")))

    view.connect("context-menu", lambda *_: True)        # no right-click menu
    view.connect("create", lambda *_: None)              # no pop-up windows
    view.connect("script-dialog", lambda *_: True)       # swallow alert()/confirm()
    return view


def send(view: WebKit2.WebView, payload) -> None:
    """Delivers a message to the page's chrome.webview 'message' listeners."""
    if view is None:
        return
    view.run_javascript(f"window.__driftwallDispatch && window.__driftwallDispatch({json.dumps(payload)})",
                        None, None, None)


def run(view: WebKit2.WebView, script: str) -> None:
    if view is not None:
        view.run_javascript(script, None, None, None)


def file_chooser(parent: Gtk.Window, title: str) -> list[str]:
    dialog = Gtk.FileChooserNative.new(title, parent, Gtk.FileChooserAction.OPEN, "_Add", "_Cancel")
    dialog.set_select_multiple(True)
    f = Gtk.FileFilter()
    f.set_name("Wallpapers")
    for pattern in store.FILE_FILTER_PATTERNS:
        f.add_pattern(pattern)
        f.add_pattern(pattern.upper())
    dialog.add_filter(f)
    every = Gtk.FileFilter()
    every.set_name("All files")
    every.add_pattern("*")
    dialog.add_filter(every)
    paths = dialog.get_filenames() if dialog.run() == Gtk.ResponseType.ACCEPT else []
    dialog.destroy()
    return list(paths)
