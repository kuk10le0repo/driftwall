# Driftwall

Animated desktop wallpapers for Windows 10 and 11. Set a video, GIF, image, HTML page or website as
your wallpaper. It plays behind your desktop icons, on one display or all of them, and pauses itself
when you don't need it. Build layered scenes that move with your mouse, and schedule different
wallpapers for morning, day, evening and night with smooth crossfades.

![Peaks, the layered parallax sample](docs/peaks.png)

| Library | Layer editor | Schedule |
| --- | --- | --- |
| ![Library](docs/library.png) | ![Layer editor](docs/layer-editor.png) | ![Schedule](docs/schedule.png) |

> Screenshots of the library screens were taken from its browser preview mode (open
> `web/ui/index.html` in a browser to try the UI without the app).

## Run it

Download the latest `Driftwall-*-win-x64.zip` from **Releases** (or build it yourself, below).

1. Unzip it, open the `Driftwall` folder and double-click **Driftwall.exe**. Keep the `web` folder next to it.
2. Windows SmartScreen may warn that the app is unrecognised, because it isn't code-signed.
   Click **More info → Run anyway**.
3. The library window opens and the **Peaks** sample starts playing behind your icons.

Closing the window keeps wallpapers running. Click the tray icon (near the clock) to reopen it,
pause, mute or exit.

Needs the Microsoft Edge WebView2 Runtime, which Windows 10 and 11 already include. If it's missing,
Driftwall tells you where to get it.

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
- **Start with Windows:** starts quietly in the tray.
- **Survives Explorer restarts** and display changes (plugging in a monitor, changing resolution).

Your library and settings live in `%LocalAppData%\Driftwall` (the **Open data folder** link goes
there). `driftwall.log` in that folder records errors.

## Making your own HTML wallpaper

Any page works. Put `index.html` and its assets in their own folder and add the `index.html`. The
page fills the display; keep animations on `requestAnimationFrame` so pausing stops them. The three
samples in `web/samples` are small, readable starting points.

## Build from source

Requires the .NET 8 SDK.

```
dotnet run                    # debug run
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -o publish
```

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

## Known limits

- Wallpapers can't be clicked (they sit behind the icons). Layered wallpapers follow the mouse
  position for parallax, but nothing receives clicks.
- No wallpaper workshop or sharing; it plays your own files and pages.
- Not code-signed, so SmartScreen warns on first run.
