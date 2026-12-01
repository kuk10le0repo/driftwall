"""Library, layered scenes, settings and schedules.

Same on-disk formats as the Windows app (camelCase JSON), kept under
$XDG_DATA_HOME/driftwall (usually ~/.local/share/driftwall).
"""
from __future__ import annotations

import json
import math
import os
import re
import shutil
import threading
import time
import uuid
from datetime import datetime
from pathlib import Path
from urllib.parse import quote

# ---------------------------------------------------------------- paths & log


def _xdg(var: str, fallback: str) -> Path:
    value = os.environ.get(var)
    return Path(value) if value else Path.home() / fallback


ROOT = _xdg("XDG_DATA_HOME", ".local/share") / "driftwall"
LIBRARY = ROOT / "library"
LIBRARY_INDEX = ROOT / "library.json"
SETTINGS = ROOT / "settings.json"
CACHE = ROOT / "cache"
LOG_FILE = ROOT / "driftwall.log"


def find_web_dir() -> Path:
    """The shared web assets (UI, players, samples)."""
    here = Path(__file__).resolve().parent
    candidates = [
        os.environ.get("DRIFTWALL_WEB"),
        here.parent.parent / "web",        # source checkout: repo/linux/driftwall -> repo/web
        here.parent / "web",               # tarball: driftwall/web next to the package
        Path("/usr/share/driftwall/web"),  # .deb install
    ]
    for c in candidates:
        if c and (Path(c) / "ui" / "index.html").exists():
            return Path(c)
    raise FileNotFoundError("Can't find Driftwall's web folder. Set DRIFTWALL_WEB to its path.")


WEB = None  # set by ensure()


def ensure() -> None:
    global WEB
    for d in (ROOT, LIBRARY, CACHE):
        d.mkdir(parents=True, exist_ok=True)
    WEB = find_web_dir()


_log_lock = threading.Lock()


def log(level: str, message: str) -> None:
    try:
        with _log_lock:
            if LOG_FILE.exists() and LOG_FILE.stat().st_size > 1_000_000:
                LOG_FILE.unlink()
            with LOG_FILE.open("a", encoding="utf-8") as f:
                f.write(f"{time.strftime('%Y-%m-%d %H:%M:%S')} [{level}] {message}\n")
    except OSError:
        pass
    if os.environ.get("DRIFTWALL_DEBUG"):
        print(f"[{level}] {message}", flush=True)


def read_json(path: Path, default):
    try:
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        log("ERROR", f"Could not read {path}: {e}")
    return default


def write_json(path: Path, value) -> None:
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(json.dumps(value, indent=2), encoding="utf-8")
    os.replace(tmp, path)


def new_id(n: int = 12) -> str:
    return uuid.uuid4().hex[:n]


def prettify(name: str) -> str:
    s = name.replace("_", " ").replace("-", " ").strip()
    return s[:1].upper() + s[1:] if s else "Untitled"


# ---------------------------------------------------------------- media server URLs (set by the app)

BASE_URL = ""  # e.g. http://127.0.0.1:PORT/<token>


def app_url(path: str) -> str:
    return f"{BASE_URL}/app/{path}"


def media_base(item_id: str) -> str:
    return f"{BASE_URL}/media/{quote(item_id)}/"


def cache_url(name: str) -> str:
    return f"{BASE_URL}/cache/{quote(name)}"


# ---------------------------------------------------------------- library

VIDEO_EXT = {".mp4", ".webm", ".mov", ".m4v", ".mkv", ".ogv"}
IMAGE_EXT = {".jpg", ".jpeg", ".png", ".webp", ".bmp", ".avif"}
WEB_EXT = {".html", ".htm"}
MAX_WEB_FILES = 3000
MAX_WEB_BYTES = 1 << 30

FILE_FILTER_PATTERNS = sorted("*" + e for e in VIDEO_EXT | IMAGE_EXT | WEB_EXT | {".gif"})


def classify(path: str | Path) -> str | None:
    ext = Path(path).suffix.lower()
    if ext in VIDEO_EXT:
        return "video"
    if ext == ".gif":
        return "gif"
    if ext in IMAGE_EXT:
        return "image"
    if ext in WEB_EXT:
        return "web"
    return None


def is_broad_folder(folder: Path) -> bool:
    folder = folder.resolve()
    if folder == Path(folder.anchor):
        return True
    home = Path.home().resolve()
    broad = {home} | {(home / d).resolve() for d in ("Desktop", "Documents", "Downloads", "Videos", "Pictures")}
    return folder in broad


def check_folder_size(folder: Path) -> None:
    count, total = 0, 0
    for root, _, files in os.walk(folder):
        for name in files:
            count += 1
            try:
                total += (Path(root) / name).stat().st_size
            except OSError:
                pass
            if count > MAX_WEB_FILES or total > MAX_WEB_BYTES:
                raise ValueError("That HTML wallpaper's folder is too large to import. "
                                 "Put the page and its assets in their own folder.")


def copy_tree(src: Path, dest: Path) -> None:
    shutil.copytree(src, dest, symlinks=False, dirs_exist_ok=True,
                    ignore=lambda d, names: [n for n in names if (Path(d) / n).is_symlink()])


def media_url(item: dict) -> str:
    if item["type"] == "url":
        return item["source"]
    path = "/".join(quote(p) for p in item["source"].split("/"))
    return media_base(item["id"]) + path


class Library:
    def __init__(self) -> None:
        self.items: list[dict] = []

    def load(self) -> bool:
        """Returns True on first run (no index yet)."""
        first = not LIBRARY_INDEX.exists()
        self.items = read_json(LIBRARY_INDEX, [])
        return first

    def save(self) -> None:
        write_json(LIBRARY_INDEX, self.items)

    def get(self, item_id: str | None) -> dict | None:
        return next((i for i in self.items if i["id"] == item_id), None) if item_id else None

    def add(self, item: dict) -> None:
        self.items.append(item)
        self.save()

    def rename(self, item_id: str, title: str) -> None:
        item = self.get(item_id)
        if item and title.strip():
            item["title"] = title.strip()
            self.save()

    def remove(self, item_id: str) -> None:
        item = self.get(item_id)
        if not item:
            return
        self.items.remove(item)
        self.save()
        if item["type"] != "url":
            shutil.rmtree(LIBRARY / item_id, ignore_errors=True)

    @staticmethod
    def import_file(path: str) -> dict:
        """Copies a file (or an HTML wallpaper's folder) into the library. Safe off the main thread."""
        src = Path(path)
        if not src.is_file():
            raise ValueError(f"{src.name} was not found.")
        kind = classify(src)
        if not kind:
            raise ValueError(f"{src.name} isn't a supported wallpaper type.")
        item_id = new_id()
        dest = LIBRARY / item_id
        dest.mkdir(parents=True)
        try:
            title = src.stem
            if kind == "web":
                if is_broad_folder(src.parent):
                    shutil.copy2(src, dest / src.name)
                else:
                    check_folder_size(src.parent)
                    copy_tree(src.parent, dest)
                    if title.lower() == "index":
                        title = src.parent.name
            else:
                shutil.copy2(src, dest / src.name)
            return {"id": item_id, "title": prettify(title), "type": kind, "source": src.name,
                    "added": datetime.utcnow().isoformat() + "Z", "builtIn": False}
        except Exception:
            shutil.rmtree(dest, ignore_errors=True)
            raise

    def add_url(self, url: str) -> dict:
        url = url.strip()
        if not re.match(r"^https?://[^\s/]+", url, re.I):
            raise ValueError("Enter a full web address starting with https://")
        host = re.sub(r"^https?://", "", url, flags=re.I).split("/")[0]
        item = {"id": new_id(), "title": host, "type": "url", "source": url,
                "added": datetime.utcnow().isoformat() + "Z", "builtIn": False}
        self.add(item)
        return item

    def seed_samples(self, already: list[str]) -> list[str]:
        found = []
        samples = WEB / "samples"
        if not samples.is_dir():
            return found
        for d in sorted(p for p in samples.iterdir() if p.is_dir()):
            layered = (d / Scenes.FILE).exists()
            if not layered and not (d / "index.html").exists():
                continue
            item_id = "sample-" + d.name
            found.append(item_id)
            if item_id in already or self.get(item_id):
                continue
            copy_tree(d, LIBRARY / item_id)
            self.items.append({"id": item_id, "title": prettify(d.name),
                               "type": "layered" if layered else "web",
                               "source": Scenes.FILE if layered else "index.html",
                               "added": datetime.utcnow().isoformat() + "Z", "builtIn": True})
        self.save()
        return found


# ---------------------------------------------------------------- layered scenes

BLENDS = {"normal", "screen", "multiply", "overlay", "lighten", "darken", "soft-light", "hard-light",
          "color-dodge", "color-burn", "difference", "exclusion", "plus-lighter"}


def _clamp(v, lo, hi, fallback):
    try:
        v = float(v)
    except (TypeError, ValueError):
        return fallback
    return fallback if not math.isfinite(v) else max(lo, min(hi, v))


class Scenes:
    FILE = "scene.json"

    @staticmethod
    def folder(item_id: str) -> Path:
        return LIBRARY / item_id

    @staticmethod
    def read(item_id: str) -> dict:
        doc = read_json(Scenes.folder(item_id) / Scenes.FILE, None)
        if not isinstance(doc, dict):
            doc = {}
        doc.setdefault("parallax", 0.5)
        doc.setdefault("layers", [])
        return doc

    @staticmethod
    def create(title: str) -> dict:
        item_id = new_id()
        (Scenes.folder(item_id) / "layers").mkdir(parents=True)
        write_json(Scenes.folder(item_id) / Scenes.FILE, {"parallax": 0.5, "layers": []})
        return {"id": item_id, "title": title.strip() or "Layered wallpaper", "type": "layered",
                "source": Scenes.FILE, "added": datetime.utcnow().isoformat() + "Z", "builtIn": False}

    @staticmethod
    def import_layer(item_id: str, path: str) -> dict:
        src = Path(path)
        if not src.is_file():
            raise ValueError(f"{src.name} was not found.")
        kind = classify(src)
        if not kind:
            raise ValueError(f"{src.name} can't be used as a layer.")
        layer_id = new_id(8)
        layers = Scenes.folder(item_id) / "layers"
        layers.mkdir(parents=True, exist_ok=True)
        title = src.stem
        if kind == "web":
            dest = layers / layer_id
            if is_broad_folder(src.parent):
                dest.mkdir()
                shutil.copy2(src, dest / src.name)
            else:
                check_folder_size(src.parent)
                copy_tree(src.parent, dest)
                if title.lower() == "index":
                    title = src.parent.name
            rel = f"layers/{layer_id}/{src.name}"
        else:
            name = layer_id + src.suffix.lower()
            shutil.copy2(src, layers / name)
            rel = "layers/" + name
        return {"id": layer_id, "name": prettify(title),
                "kind": {"video": "video", "web": "web"}.get(kind, "image"), "file": rel}

    @staticmethod
    def sanitize(item_id: str, doc: dict) -> dict:
        root = Scenes.folder(item_id).resolve()
        ids: set[str] = set()
        clean = {"parallax": _clamp(doc.get("parallax"), 0, 1, 0.5), "layers": []}
        for l in (doc.get("layers") or [])[:32]:
            if not isinstance(l, dict) or not l.get("file"):
                continue
            full = (root / str(l["file"])).resolve()
            if root not in full.parents or not full.is_file():
                continue
            lid = str(l.get("id") or "")
            if not lid or lid in ids:
                lid = new_id(8)
            ids.add(lid)
            name = str(l.get("name") or "").strip()[:80] or "Layer"
            clean["layers"].append({
                "id": lid, "name": name,
                "kind": l.get("kind") if l.get("kind") in ("image", "video", "web") else "image",
                "file": str(l["file"]).replace("\\", "/"),
                "visible": l.get("visible") is not False,
                "opacity": _clamp(l.get("opacity"), 0, 1, 1),
                "blend": l.get("blend") if l.get("blend") in BLENDS else "normal",
                "depth": _clamp(l.get("depth"), 0, 1, 0),
                "drift": _clamp(l.get("drift"), 0, 1, 0),
                "scale": _clamp(l.get("scale"), 0.1, 4, 1),
                "x": _clamp(l.get("x"), -100, 100, 0),
                "y": _clamp(l.get("y"), -100, 100, 0),
                "fit": "contain" if l.get("fit") == "contain" else "cover",
            })
        return clean

    @staticmethod
    def save(item_id: str, doc: dict) -> None:
        write_json(Scenes.folder(item_id) / Scenes.FILE, doc)
        Scenes.collect_garbage(item_id, doc)

    @staticmethod
    def collect_garbage(item_id: str, doc: dict | None = None) -> None:
        doc = doc or Scenes.read(item_id)
        layers = Scenes.folder(item_id) / "layers"
        if not layers.is_dir():
            return
        used = set()
        for l in doc["layers"]:
            parts = l["file"].split("/")
            if len(parts) >= 2 and parts[0] == "layers":
                used.add(parts[1])
        for entry in layers.iterdir():
            if entry.name in used:
                continue
            if entry.is_dir():
                shutil.rmtree(entry, ignore_errors=True)
            else:
                entry.unlink(missing_ok=True)

    @staticmethod
    def player_url(item_id: str) -> str:
        doc = json.dumps(Scenes.read(item_id), separators=(",", ":"))
        return app_url(f"player/scene.html?base={quote(media_base(item_id), safe='')}#{quote(doc, safe='')}")

    @staticmethod
    def thumb_url(item_id: str) -> str | None:
        if (Scenes.folder(item_id) / "thumb.jpg").exists():
            return media_base(item_id) + "thumb.jpg"
        layer = next((l for l in Scenes.read(item_id)["layers"]
                      if l.get("visible", True) and l.get("kind") == "image"), None)
        if not layer:
            return None
        return media_base(item_id) + "/".join(quote(p) for p in layer["file"].split("/"))


# ---------------------------------------------------------------- settings & schedules

DEFAULTS = {
    "sameOnAll": True, "allId": None, "assignments": {},
    "pauseOnFullscreen": True, "pauseOnMaximized": False, "pauseOnBattery": True, "pauseOnLock": True,
    "muted": True, "volume": 50, "fit": "cover", "startWithWindows": False,
    "transitionSeconds": 2.5, "schedules": {}, "seededSamples": None,
}


def slot_minutes(t: str) -> int:
    m = re.fullmatch(r"(\d{2}):(\d{2})", t or "")
    if not m:
        return -1
    h, mi = int(m.group(1)), int(m.group(2))
    return h * 60 + mi if h < 24 and mi < 60 else -1


class Settings(dict):
    @classmethod
    def load(cls) -> "Settings":
        s = cls(DEFAULTS)
        data = read_json(SETTINGS, {})
        if isinstance(data, dict):
            s.update(data)
        s["assignments"] = dict(s.get("assignments") or {})
        s["schedules"] = dict(s.get("schedules") or {})
        return s

    def save(self) -> None:
        try:
            write_json(SETTINGS, dict(self))
        except OSError as e:
            log("ERROR", f"Save settings: {e}")

    def item_for(self, display: str) -> str | None:
        return self["allId"] if self["sameOnAll"] else self["assignments"].get(display)

    @staticmethod
    def _active(s) -> bool:
        return bool(s and s.get("enabled") and s.get("slots"))

    def schedule_for(self, display: str):
        own = self["schedules"].get(display)
        if self._active(own):
            return own
        shared = self["schedules"].get("all")
        return shared if self._active(shared) else None

    def resolve(self, display: str, now: datetime, exists) -> str | None:
        sched = self.schedule_for(display)
        if sched:
            slots = sorted((s for s in sched["slots"] if slot_minutes(s.get("time")) >= 0 and exists(s.get("itemId"))),
                           key=lambda s: slot_minutes(s["time"]))
            if slots:
                minute = now.hour * 60 + now.minute
                started = [s for s in slots if slot_minutes(s["time"]) <= minute]
                return (started[-1] if started else slots[-1])["itemId"]
        return self.item_for(display)

    def split_per_display(self, displays) -> None:
        if not self["sameOnAll"]:
            return
        self["assignments"] = {d: self["allId"] for d in displays} if self["allId"] else {}
        self["sameOnAll"] = False

    def assign(self, target: str, item_id: str | None, displays) -> None:
        if target == "all":
            self["sameOnAll"] = True
            self["allId"] = item_id
        else:
            self.split_per_display(displays)
            if item_id is None:
                self["assignments"].pop(target, None)
            else:
                self["assignments"][target] = item_id
        self.save()

    def stop_schedules(self, target: str, displays) -> bool:
        """Turns off schedules that would override a manual pick. Returns True if any were on."""
        scheds = self["schedules"]
        changed = False
        if target == "all":
            for s in scheds.values():
                if self._active(s):
                    s["enabled"] = False
                    changed = True
        elif self._active(scheds.get(target)):
            scheds[target]["enabled"] = False
            changed = True
        elif self._active(scheds.get("all")):
            shared = scheds["all"]
            for d in displays:
                if d != target and not self._active(scheds.get(d)):
                    scheds[d] = {"enabled": True, "slots": [dict(x) for x in shared["slots"]]}
            shared["enabled"] = False
            changed = True
        if changed:
            self.save()
        return changed

    def uses(self, item_id: str) -> bool:
        return (self["allId"] == item_id or item_id in self["assignments"].values()
                or any(x.get("itemId") == item_id for s in self["schedules"].values() for x in s.get("slots", [])))

    def forget(self, item_id: str) -> None:
        if self["allId"] == item_id:
            self["allId"] = None
        self["assignments"] = {k: v for k, v in self["assignments"].items() if v != item_id}
        for s in self["schedules"].values():
            s["slots"] = [x for x in s.get("slots", []) if x.get("itemId") != item_id]
