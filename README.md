# Driftwall

Animated desktop wallpapers for Windows 10 and 11, and Linux. Set a video, GIF, image, HTML page or website as
your wallpaper. It plays behind your desktop icons, on one display or all of them, and pauses itself
when you don't need it. Build layered scenes that move with your mouse, and schedule different
wallpapers for morning, day, evening and night with smooth crossfades.

![Peaks, the layered parallax sample](docs/peaks.png)

| Library | Layer editor | Schedule |
| --- | --- | --- |
| ![Library](docs/library.png) | ![Layer editor](docs/layer-editor.png) | ![Schedule](docs/schedule.png) |

> Screenshots of the library screens were taken from its browser preview mode (open
> `web/ui/index.html` in a browser to try the UI without the app).

## Run it on Windows

Download the latest `Driftwall-*-win-x64.zip` from **Releases** (or build it yourself, below).

1. Unzip it, open the `Driftwall` folder and double-click **Driftwall.exe**. Keep the `web` folder next to it.
2. Windows SmartScreen may warn that the app is unrecognised, because it isn't code-signed.
   Click **More info → Run anyway**.
3. The library window opens and the **Peaks** sample starts playing behind your icons.

Closing the window keeps wallpapers running. Click the tray icon (near the clock) to reopen it,
pause, mute or exit.

Needs the Microsoft Edge WebView2 Runtime, which Windows 10 and 11 already include. If it's missing,
Driftwall tells you where to get it.

## Run it on Linux

![Driftwall on Linux (X11)](docs/linux.png)

Driftwall for Linux uses GTK 3 and WebKitGTK and runs the same library UI, players and samples as
the Windows app. Download from **Releases**:

- **Debian, Ubuntu, Mint, Pop!_OS:** `driftwall_*_all.deb`, then
  `sudo apt install ./driftwall_0.2.1_all.deb` (apt pulls in the dependencies).
- **Any distro:** `driftwall-*-linux.tar.gz`. Unpack it and run `./install.sh`, which installs to
  `~/.local` without root and tells you which packages to install if any are missing:
  - Fedora: `sudo dnf install python3-gobject python3-cairo gtk3 webkit2gtk4.1 gstreamer1-plugins-good libappindicator-gtk3 libwnck3 gtk-layer-shell`
  - Arch: `sudo pacman -S python-gobject python-cairo gtk3 webkit2gtk-4.1 gst-plugins-good gst-libav libayatana-appindicator libwnck3 gtk-layer-shell`

  `./install.sh --remove` uninstalls it.
- **From a source checkout:** `linux/driftwall.sh`.

Start **Driftwall** from your app menu. `driftwall --tray` starts without opening the window, which
is what **Start when I log in** uses. Running `driftwall` again reopens the window.

How well it sits behind your desktop depends on the session:

| Session | Works? |
| --- | --- |
| X11 (any desktop) | Yes. Parallax follows the mouse, and pausing behind fullscreen or maximized windows works. |
| Wayland on KDE Plasma, Sway, Hyprland, river, Wayfire | Yes, through `gtk-layer-shell` (install it). Parallax uses idle motion only, because Wayland doesn't share the mouse position, and fullscreen detection isn't available. |
| Wayland on GNOME | GNOME has no layer-shell, so Driftwall runs through XWayland automatically. The wallpaper shows, but GNOME may place it above the desktop icons extension, or not keep it below other windows. An X11 session ("GNOME on Xorg" at the login screen) works best. |

Other notes:
- The tray icon needs AppIndicator support. KDE, XFCE, Cinnamon and MATE have it; on GNOME install
  the "AppIndicator and KStatusNotifierItem Support" extension. Without a tray, run `driftwall`
  again to reopen the window, and quit from there.
- Desktops that draw their own icons (XFCE's xfdesktop, Nautilus' or DING's icons) may draw over or
  under Driftwall depending on the window manager. If icons disappear, the wallpaper is above them.
- Videos play through GStreamer. If an MP4 won't play, install `gstreamer1.0-libav` (Debian/Ubuntu)
  or your distro's ffmpeg/libav GStreamer plugin.
- Your library and settings live in `~/.local/share/driftwall`, and errors go to `driftwall.log`
  there. Set `DRIFTWALL_BACKEND=x11` or `wayland` to override the automatic choice.

## What it does

- **Wallpaper types:** videos (MP4/H.264 and WebM work best; MOV and MKV if their codec is supported),
  GIFs, still images, HTML wallpapers (the page's whole folder is imported, so its scripts and
  assets come along) and any web address.
- **Layered wallpapers with parallax:** **Add wallpaper → Layered wallpaper** opens the layer editor.
  Stack images, GIFs, videos and HTML pages; set each layer's depth (how far it moves with the
  mouse), idle motion, opacity, blend mode, size and position, with a live preview. Transparent
  PNGs and WebM videos with transparency work best for upper layers. The **Peaks** sample shows how.
- **Schedule:** **Schedule** sets wallpapers by time of day (for example Aurora at 06:00, Peaks at
  18:00), for all displays or one display. Wallpapers crossfade when they change; set the fade
  length (or turn it off) under Picture.
- **Library:** click **Add wallpaper** or drop files onto the window. Click a card to apply it.
  Hover a card to preview, rename or remove it.
- **Multiple displays:** pick **All displays** or a single display above the grid, then click a
  wallpaper. Each display can show something different.
- **Saves power:** pauses when a fullscreen app or game is running (only on the display it covers),
  on battery, while the PC is locked, and optionally behind maximized windows. A paused wallpaper
  keeps its last frame on screen and its renderer is suspended, so it uses no CPU or GPU.
- **Audio:** muted by default; unmute and set volume in the side panel.
- **Sizing:** Fill (crop), Fit (letterbox) or Stretch for videos and images.
- **Start with Windows** (or **Start when I log in** on Linux): starts quietly in the tray.
- **Survives Explorer restarts** and display changes (plugging in a monitor, changing resolution).

On Windows, your library and settings live in `%LocalAppData%\Driftwall` (the **Open data folder** link goes
there). `driftwall.log` in that folder records errors.

## Making your own HTML wallpaper

Any page works. Put `index.html` and its assets in their own folder and add the `index.html`. The
page fills the display; keep animations on `requestAnimationFrame` so pausing stops them. The three
samples in `web/samples` are small, readable starting points.

## Build from source

**Windows** requires the .NET 8 SDK.

```
dotnet run                    # debug run
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -o publish
```

**Linux** is plain Python 3 with PyGObject, so there's nothing to compile. `linux/build.sh` makes the
`.deb` and the tarball in `linux/dist` (needs `dpkg-deb`).

## How it works

- `src/DesktopHost.cs` puts windows behind the icons. It sends Explorer's `Progman` window message
  `0x052C`, which creates a `WorkerW` window between the wallpaper and the icon layer, then parents
  each wallpaper window into it. Windows 11 24H2 moved that `WorkerW` inside `Progman`; that layout
  is detected and handled separately.
- `src/WallpaperWindow.cs` is one borderless window per display hosting WebView2 (Edge). Every
  wallpaper type renders through it: videos and images via `web/player/player.html`, HTML and
  websites directly. Local files are served from virtual hosts, never `file://`.
- `src/Scenes.cs` stores layered wallpapers (`scene.json` plus a `layers` folder);
  `web/player/scene.html` renders them, and the app sends it the mouse position for parallax.
- Schedules live in settings; `AppController` checks every second whether a display's wallpaper is
  due to change. Crossfades cover the new page with the old wallpaper's last frame and fade it out.
- `src/PauseRules.cs` checks once a second which displays are covered by fullscreen or maximized
  windows, plus Windows' own "fullscreen game / presentation" state.
- `src/AppController.cs` ties together the tray, settings, pause rules and the library window, whose
  UI is `web/ui` (HTML/CSS/JS talking to the app over `postMessage`).

On Linux (`linux/driftwall`):

- `desktop.py` places each window behind everything: a `gtk-layer-shell` background-layer surface on
  Wayland, or a `_NET_WM_WINDOW_TYPE_DESKTOP` window kept below others on X11. It also reads
  fullscreen/maximized windows through libwnck, battery state from `/sys/class/power_supply`, and
  screen lock from the session's ScreenSaver D-Bus signal.
- `server.py` serves the web folder, library and cache on `127.0.0.1` behind a random token (WebKitGTK
  streams video best over HTTP with byte ranges). `web.py` adds a small shim so pages see the same
  `window.chrome.webview` messaging API as on Windows, so `web/` runs unchanged on both.
- `wallpaper.py` and `app.py` mirror `WallpaperWindow.cs` and `AppController.cs`: snapshots for pause
  and crossfade, schedules, tray and the library window.

## Known limits

- Wallpapers can't be clicked (they sit behind the icons). Layered wallpapers follow the mouse
  position for parallax, but nothing receives clicks.
- No wallpaper workshop or sharing; it plays your own files and pages.
- Not code-signed, so SmartScreen warns on first run.
- Layered wallpapers composite every layer at full screen size, which is heavy without a working
  GPU (old or blocklisted graphics drivers, virtual machines, Remote Desktop). Driftwall notices a
  slow PC and switches layered wallpapers to a lighter mode: 15 fps, no idle motion, and HTML layers
  that listen for `{type: 'driftwall:lite'}` slow down too. Each layered wallpaper writes a line to
  `driftwall.log` with the graphics renderer it got and its frame times, which helps when reporting
  a slow or frozen wallpaper.
