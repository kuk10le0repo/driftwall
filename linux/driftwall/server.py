"""A small local web server for the UI, players and wallpaper files.

WebKitGTK plays video most reliably over HTTP with byte ranges, so instead of custom URL schemes
the app serves three folders on 127.0.0.1 behind a random token:
  /<token>/app/...    the web folder (UI, players, samples)
  /<token>/media/...  the wallpaper library
  /<token>/cache/...  transition frames
"""
from __future__ import annotations

import mimetypes
import os
import re
import secrets
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import unquote, urlsplit

from . import store

mimetypes.add_type("video/webm", ".webm")
mimetypes.add_type("video/mp4", ".m4v")
mimetypes.add_type("video/x-matroska", ".mkv")
mimetypes.add_type("image/avif", ".avif")
mimetypes.add_type("image/webp", ".webp")
mimetypes.add_type("application/json", ".json")
mimetypes.add_type("text/javascript", ".js")

CHUNK = 256 * 1024


class _Handler(BaseHTTPRequestHandler):
    server_version = "Driftwall"
    roots: dict[str, Path] = {}
    token = ""

    def log_message(self, fmt, *args):  # keep stdout quiet
        pass

    def _resolve(self) -> Path | None:
        path = unquote(urlsplit(self.path).path)
        parts = path.lstrip("/").split("/", 2)
        if len(parts) < 3 or parts[0] != self.token or parts[1] not in self.roots:
            return None
        root = self.roots[parts[1]].resolve()
        target = (root / parts[2]).resolve()
        if target != root and root not in target.parents:
            return None
        if target.is_dir():
            target = target / "index.html"
        return target if target.is_file() else None

    def do_HEAD(self):
        self._serve(head=True)

    def do_GET(self):
        self._serve(head=False)

    def _serve(self, head: bool):
        target = self._resolve()
        if target is None:
            self.send_error(404)
            return
        size = target.stat().st_size
        ctype = mimetypes.guess_type(target.name)[0] or "application/octet-stream"
        start, end = 0, size - 1
        status = 200

        rng = self.headers.get("Range")
        m = re.fullmatch(r"bytes=(\d*)-(\d*)", rng.strip()) if rng else None
        if m and size > 0:
            if m.group(1):
                start = int(m.group(1))
                if m.group(2):
                    end = min(int(m.group(2)), size - 1)
            elif m.group(2):
                start = max(0, size - int(m.group(2)))
            if start > end or start >= size:
                self.send_response(416)
                self.send_header("Content-Range", f"bytes */{size}")
                self.end_headers()
                return
            status = 206

        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Content-Length", str(end - start + 1))
        if status == 206:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()
        if head:
            return
        try:
            with target.open("rb") as f:
                f.seek(start)
                remaining = end - start + 1
                while remaining > 0:
                    chunk = f.read(min(CHUNK, remaining))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    remaining -= len(chunk)
        except (BrokenPipeError, ConnectionResetError):
            pass


def start() -> str:
    """Starts the server on a free localhost port and returns its base URL."""
    token = secrets.token_hex(12)
    handler = type("Handler", (_Handler,), {
        "roots": {"app": store.WEB, "media": store.LIBRARY, "cache": store.CACHE},
        "token": token,
    })
    httpd = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    httpd.daemon_threads = True
    threading.Thread(target=httpd.serve_forever, name="driftwall-http", daemon=True).start()
    return f"http://127.0.0.1:{httpd.server_address[1]}/{token}"
