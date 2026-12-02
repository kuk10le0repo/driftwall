using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Driftwall;

/// <summary>Owns the tray icon, the wallpaper windows, pause rules and the library window.</summary>
internal sealed class AppController : ApplicationContext
{
    readonly AppSettings _settings;
    readonly LibraryStore _library = new();
    readonly Dictionary<string, WallpaperWindow> _windows = new(StringComparer.OrdinalIgnoreCase);

    readonly Control _invoker = new();
    readonly Icon _icon = AppIcon.Create(32);
    readonly NotifyIcon _tray;
    readonly ToolStripMenuItem _pauseItem;
    readonly ToolStripMenuItem _muteItem;

    readonly System.Windows.Forms.Timer _pauseTimer = new() { Interval = 1000 };
    readonly System.Windows.Forms.Timer _rebuildTimer = new() { Interval = 1500 };
    readonly System.Windows.Forms.Timer _pointerTimer = new() { Interval = 33 };
    readonly HashSet<string> _forceReload = new();
    Point _lastCursor = new(int.MinValue, int.MinValue);
    readonly ShellWatcher _shellWatcher;
    readonly EventWaitHandle _showEvent;
    readonly RegisteredWaitHandle _showWait;

    CoreWebView2Environment? _env;   // wallpapers
    CoreWebView2Environment? _uiEnv; // library window: its own browser and GPU process
    LibraryWindow? _libraryWindow;

    bool _userPaused;
    bool _locked;
    bool _exiting;
    bool _rebuilding;
    bool _rebuildQueued;
    bool _pendingFullRebuild;
    string _status = "Starting";

    public AppController(bool startHidden)
    {
        AppPaths.Ensure();
        _ = _invoker.Handle; // create the marshalling handle on the UI thread

        _settings = AppSettings.Load();
        bool firstRun = _library.Load();
        // Installs from v0.1 had the three HTML samples; treat those as seeded so deleted ones stay gone.
        var seeded = _settings.SeededSamples ?? (firstRun
            ? new List<string>()
            : new List<string> { "sample-aurora", "sample-fireflies", "sample-tides" });
        var samples = _library.SeedSamples(seeded);
        _settings.SeededSamples = seeded.Union(samples).ToList();
        if (firstRun) _settings.AllId ??= (_library.Get("sample-peaks") ?? _library.Items.FirstOrDefault())?.Id;
        _settings.Save();
        if (_settings.StartWithWindows) StartupRegistration.Apply(true); // refresh the path if the app moved

        _pauseItem = new ToolStripMenuItem("Pause wallpapers", null, (_, _) => TogglePause());
        _muteItem = new ToolStripMenuItem("Mute audio", null, (_, _) => ToggleMute());
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open Driftwall", null, (_, _) => ShowLibrary()) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_muteItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => Exit()));

        _tray = new NotifyIcon { Icon = _icon, Text = "Driftwall", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowLibrary(); };
        UpdateTray();

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _shellWatcher = new ShellWatcher(() => ScheduleRebuild(full: true));

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => _invoker.BeginInvoke(ShowLibrary), null, Timeout.Infinite, executeOnlyOnce: false);

        _pauseTimer.Tick += (_, _) => Tick();
        _pointerTimer.Tick += (_, _) => FeedPointer();
        _rebuildTimer.Tick += async (_, _) =>
        {
            _rebuildTimer.Stop();
            var full = _pendingFullRebuild;
            _pendingFullRebuild = false;
            await RebuildAsync(full);
        };

        _invoker.BeginInvoke(new Action(async () => await StartAsync(startHidden)));
    }

    async Task StartAsync(bool startHidden)
    {
        try
        {
            var options = new CoreWebView2EnvironmentOptions(
                "--autoplay-policy=no-user-gesture-required --disable-features=HardwareMediaKeyHandling");
            _env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData, options);
            _uiEnv = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewUiData,
                new CoreWebView2EnvironmentOptions("--disable-features=HardwareMediaKeyHandling"));
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(
                "Driftwall needs the Microsoft Edge WebView2 Runtime, which is missing on this PC.\n\n" +
                "Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and start Driftwall again.",
                "Driftwall", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Exit();
            return;
        }

        await RebuildAsync(full: true);
        _pauseTimer.Start();
        _pointerTimer.Start();
        if (!startHidden) ShowLibrary();
    }

    // ---------- wallpaper windows ----------

    void ScheduleRebuild(bool full)
    {
        _pendingFullRebuild |= full;
        _rebuildTimer.Stop();
        _rebuildTimer.Start();
    }

    async Task RebuildAsync(bool full)
    {
        if (_env is null || _exiting) return;
        if (_rebuilding)
        {
            _rebuildQueued = true;
            _pendingFullRebuild |= full;
            return;
        }

        _rebuilding = true;
        try
        {
            do
            {
                _rebuildQueued = false;
                if (full)
                {
                    CloseAllWindows();
                    if (!DesktopHost.Prepare())
                    {
                        _status = "Can't reach the desktop (is Explorer running?)";
                        break;
                    }
                }

                var screens = Screen.AllScreens;
                foreach (var gone in _windows.Keys.Except(screens.Select(s => s.DeviceName), StringComparer.OrdinalIgnoreCase).ToList())
                    CloseWindow(gone);

                foreach (var screen in screens)
                {
                    var item = _library.Get(ResolveItem(screen.DeviceName));
                    _windows.TryGetValue(screen.DeviceName, out var window);

                    if (item is null)
                    {
                        if (window is not null) CloseWindow(screen.DeviceName);
                        continue;
                    }

                    if (window is null)
                    {
                        window = new WallpaperWindow(screen, _env);
                        window.BrowserExited += () => ScheduleRebuild(full: true);
                        _windows[screen.DeviceName] = window;
                        window.Show();
                        window.AttachToDesktop();
                        await window.InitAsync();
                        if (window.IsDisposed || _exiting) continue;
                    }
                    else
                    {
                        window.Reposition(screen.Bounds);
                    }

                    if (window.ItemId != item.Id || _forceReload.Contains(item.Id))
                        await window.LoadItemAsync(item, _settings, transition: true);
                }
                _forceReload.Clear();

                full = _pendingFullRebuild;
                _pendingFullRebuild = false;
            } while (_rebuildQueued && !_exiting);
        }
        catch (Exception ex)
        {
            Log.Error("Rebuild wallpapers", ex);
        }
        finally
        {
            _rebuilding = false;
        }

        Tick();
        PushState();
    }

    void CloseWindow(string deviceName)
    {
        if (_windows.Remove(deviceName, out var w))
        {
            w.Close();
            w.Dispose();
        }
    }

    void CloseAllWindows()
    {
        foreach (var key in _windows.Keys.ToList()) CloseWindow(key);
    }

    // ---------- pause rules ----------

    void Tick()
    {
        if (_exiting || _rebuilding) return;

        // Explorer can recreate the desktop windows (e.g. after changing the Windows wallpaper).
        if (_windows.Count > 0 && (!DesktopHost.IsHealthy || _windows.Values.Any(w => !w.IsAttached)))
        {
            ScheduleRebuild(full: true);
            return;
        }

        // Time-of-day schedules: switch any display whose wallpaper is due to change.
        if (ScheduleChangeDue())
        {
            _ = RebuildAsync(full: false);
            return;
        }

        string? reason = null;
        if (_userPaused) reason = "Paused";
        else if (_settings.PauseOnLock && _locked) reason = "Paused while locked";
        else if (_settings.PauseOnBattery && PauseRules.OnBattery) reason = "Paused on battery";

        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (reason is null)
        {
            covered = PauseRules.CoveredDisplays(_settings.PauseOnFullscreen, _settings.PauseOnMaximized, out bool everything);
            if (everything) reason = "Paused for a fullscreen app";
        }

        foreach (var (device, window) in _windows)
            _ = window.SetPausedAsync(reason is not null || covered.Contains(device));

        string status;
        if (_windows.Count == 0) status = "No wallpaper set";
        else if (reason is not null) status = reason;
        else if (covered.Count > 0 && covered.Count >= _windows.Count) status = "Paused for a fullscreen app";
        else if (covered.Count > 0) status = "Playing (paused behind an app)";
        else status = "Playing";

        if (status != _status)
        {
            _status = status;
            UpdateTray();
            PushState();
        }
    }

    string? ResolveItem(string deviceName) =>
        _settings.ResolveItem(deviceName, DateTime.Now, id => _library.Get(id) is not null);

    bool ScheduleChangeDue()
    {
        if (!_settings.Schedules.Values.Any(s => s.IsActive)) return false;
        foreach (var screen in Screen.AllScreens)
        {
            var want = ResolveItem(screen.DeviceName);
            var have = _windows.TryGetValue(screen.DeviceName, out var w) ? w.ItemId : null;
            if (want != have) return true;
        }
        return false;
    }

    /// <summary>Sends the mouse position to layered wallpapers so their layers can shift (parallax).</summary>
    void FeedPointer()
    {
        if (_exiting || _windows.Count == 0) return;
        var p = Cursor.Position;
        if (p == _lastCursor) return;
        _lastCursor = p;

        foreach (var w in _windows.Values)
        {
            if (!w.IsLayered || w.IsPaused) continue;
            var b = w.ScreenBounds;
            double x = 0, y = 0; // ease back to centre while the mouse is on another display
            if (b.Contains(p) && b.Width > 0 && b.Height > 0)
            {
                x = (p.X - b.Left) / (double)b.Width * 2 - 1;
                y = (p.Y - b.Top) / (double)b.Height * 2 - 1;
            }
            w.PostPointer(x, y);
        }
    }

    void TogglePause()
    {
        _userPaused = !_userPaused;
        UpdateTray();
        Tick();
        PushState();
    }

    void ToggleMute()
    {
        _settings.Muted = !_settings.Muted;
        _settings.Save();
        foreach (var w in _windows.Values) w.ApplySettings(_settings);
        UpdateTray();
        PushState();
    }

    void UpdateTray()
    {
        _pauseItem.Checked = _userPaused;
        _muteItem.Checked = _settings.Muted;
        var text = $"Driftwall · {_status}";
        _tray.Text = text.Length > 63 ? text[..63] : text;
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e) => _invoker.BeginInvoke(() => ScheduleRebuild(full: false));

    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            _locked = true;
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            _locked = false;
        _invoker.BeginInvoke(Tick);
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _invoker.BeginInvoke(() => ScheduleRebuild(full: false));
        else _invoker.BeginInvoke(Tick);
    }

    // ---------- library window ----------

    public void ShowLibrary()
    {
        if (_uiEnv is null || _exiting) return;
        if (_libraryWindow is null || _libraryWindow.IsDisposed)
        {
            _libraryWindow = new LibraryWindow(this, _uiEnv, _icon);
            _libraryWindow.FormClosed += (_, _) =>
            {
                var w = _libraryWindow;
                _libraryWindow = null;
                w?.Dispose(); // free the UI's browser process while it isn't shown
            };
            _libraryWindow.Show();
        }
        if (_libraryWindow.WindowState == FormWindowState.Minimized) _libraryWindow.WindowState = FormWindowState.Normal;
        _libraryWindow.Activate();
    }

    void PushState() => _libraryWindow?.PostState(BuildState());

    object BuildState()
    {
        var screens = Screen.AllScreens;
        return new
        {
            items = _library.Items.Select(i => new
            {
                i.Id, i.Title, i.Type, i.BuiltIn, i.Source,
                url = i.Type == WallpaperType.Layered ? Scenes.PlayerUrl(i.Id) : LibraryStore.Url(i),
                thumb = i.Type == WallpaperType.Layered ? Scenes.ThumbUrl(i.Id) : null,
            }),
            current = screens.ToDictionary(s => s.DeviceName, s => ResolveItem(s.DeviceName)),
            schedules = _settings.Schedules,
            displays = screens.Select((s, index) => new
            {
                id = s.DeviceName,
                label = $"Display {index + 1}",
                detail = $"{s.Bounds.Width}×{s.Bounds.Height}",
                primary = s.Primary,
            }),
            sameOnAll = _settings.SameOnAll,
            allId = _settings.AllId,
            assignments = _settings.Assignments,
            settings = new
            {
                _settings.PauseOnFullscreen, _settings.PauseOnMaximized, _settings.PauseOnBattery, _settings.PauseOnLock,
                _settings.Muted, _settings.Volume, _settings.Fit, _settings.StartWithWindows, _settings.TransitionSeconds,
            },
            paused = _userPaused,
            status = _status,
        };
    }

    public async Task HandleUiCommandAsync(LibraryWindow ui, string cmd, JsonElement msg, List<string> files)
    {
        string? Str(string name) => msg.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        switch (cmd)
        {
            case "ready":
                break;

            case "addFiles":
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Add wallpapers",
                    Filter = LibraryStore.FileDialogFilter,
                    Multiselect = true,
                };
                if (dialog.ShowDialog(ui) != DialogResult.OK) return;
                await ImportAsync(ui, dialog.FileNames);
                return;
            }

            case "addDropped":
                await ImportAsync(ui, files);
                return;

            case "addUrl":
            {
                var item = _library.AddUrl(Str("url") ?? "");
                ui.Toast($"Added {item.Title}");
                break;
            }

            case "apply":
            {
                var id = Str("id");
                if (_library.Get(id) is null) return;
                var target = Str("target") ?? "all";
                if (StopSchedules(target)) ui.Toast("Schedule turned off so your pick stays on");
                AssignTo(target, id);
                await RebuildAsync(full: false);
                return;
            }

            case "clear":
            {
                var target = Str("target") ?? "all";
                if (StopSchedules(target)) ui.Toast("Schedule turned off");
                AssignTo(target, null);
                await RebuildAsync(full: false);
                return;
            }

            case "setSchedule":
                SetSchedule(Str("target") ?? "all", msg);
                await RebuildAsync(full: false);
                return;

            case "createLayered":
            {
                var item = Scenes.Create(Str("title") ?? "");
                _library.Add(item);
                PushState();
                OpenEditor(ui, item);
                return;
            }

            case "editLayered":
            {
                var item = _library.Get(Str("id"));
                if (item?.Type == WallpaperType.Layered) OpenEditor(ui, item);
                return;
            }

            case "addLayers":
            {
                using var dialog = new OpenFileDialog
                {
                    Title = "Add layers",
                    Filter = LibraryStore.FileDialogFilter,
                    Multiselect = true,
                };
                if (dialog.ShowDialog(ui) != DialogResult.OK) return;
                await AddLayersAsync(ui, Str("id") ?? "", dialog.FileNames);
                return;
            }

            case "addLayersDropped":
                await AddLayersAsync(ui, Str("id") ?? "", files);
                return;

            case "saveScene":
            {
                var item = _library.Get(Str("id"));
                if (item?.Type != WallpaperType.Layered || !msg.TryGetProperty("scene", out var sceneJson)) return;
                var doc = Scenes.Sanitize(item.Id, JsonSerializer.Deserialize<SceneDoc>(sceneJson.GetRawText(), Json.Options) ?? new());
                Scenes.Save(item.Id, doc);
                if (!string.IsNullOrWhiteSpace(Str("title"))) _library.Rename(item.Id, Str("title")!);
                _forceReload.Add(item.Id);

                bool apply = msg.TryGetProperty("apply", out var a) && a.ValueKind == JsonValueKind.True;
                if (apply)
                {
                    var target = Str("target") ?? "all";
                    StopSchedules(target);
                    AssignTo(target, item.Id);
                }
                await RebuildAsync(full: false);
                ui.Send(new { type = "sceneSaved", id = item.Id, scene = doc });
                ui.Toast(apply ? "Saved and set as wallpaper" : "Saved");
                break;
            }

            case "editorClosed":
            {
                var item = _library.Get(Str("id"));
                if (item?.Type == WallpaperType.Layered) Scenes.CollectGarbage(item.Id);
                return;
            }

            case "rename":
                _library.Rename(Str("id") ?? "", Str("title") ?? "");
                break;

            case "remove":
            {
                var id = Str("id") ?? "";
                if (_settings.Uses(id))
                {
                    _settings.Forget(id);
                    _settings.Save();
                    await RebuildAsync(full: false); // close windows that hold the files open
                }
                _library.Remove(id);
                break;
            }

            case "setting":
                ApplySetting(Str("key") ?? "", msg.TryGetProperty("value", out var value) ? value : default);
                break;

            case "togglePause":
                TogglePause();
                return;

            case "openFolder":
                System.Diagnostics.Process.Start("explorer.exe", $"\"{AppPaths.Root}\"");
                return;
        }

        PushState();
    }

    void OpenEditor(LibraryWindow ui, WallpaperItem item) =>
        ui.Send(new { type = "openEditor", id = item.Id, title = item.Title, scene = Scenes.Read(item.Id), @base = Scenes.BaseUrl(item.Id) });

    async Task AddLayersAsync(LibraryWindow ui, string id, IEnumerable<string> paths)
    {
        if (_library.Get(id)?.Type != WallpaperType.Layered) return;
        var layers = new List<SceneLayer>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                layers.Add(await Task.Run(() => Scenes.ImportLayer(id, path)));
            }
            catch (Exception ex)
            {
                Log.Error($"Add layer {path}", ex);
                errors.Add(ex.Message);
            }
        }
        if (layers.Count > 0) ui.Send(new { type = "layersAdded", id, layers });
        if (errors.Count > 0) ui.Toast(errors[0] + (errors.Count > 1 ? $" (and {errors.Count - 1} more)" : ""), error: true);
    }

    /// <summary>Turns off schedules that would override a manual pick for this target. Returns true if any were on.</summary>
    bool StopSchedules(string target)
    {
        bool changed = false;
        if (target == "all")
        {
            foreach (var schedule in _settings.Schedules.Values.Where(x => x.IsActive))
            {
                schedule.Enabled = false;
                changed = true;
            }
        }
        else if (_settings.Schedules.TryGetValue(target, out var own) && own.IsActive)
        {
            own.Enabled = false;
            changed = true;
        }
        else if (_settings.Schedules.TryGetValue("all", out var shared) && shared.IsActive)
        {
            // The all-displays schedule controls this display. Keep it running on the other displays
            // by giving each its own copy, then switch the shared one off.
            foreach (var screen in Screen.AllScreens)
            {
                if (string.Equals(screen.DeviceName, target, StringComparison.OrdinalIgnoreCase)) continue;
                if (_settings.Schedules.TryGetValue(screen.DeviceName, out var o) && o.IsActive) continue;
                _settings.Schedules[screen.DeviceName] = new Schedule
                {
                    Enabled = true,
                    Slots = shared.Slots.Select(x => new ScheduleSlot { Time = x.Time, ItemId = x.ItemId }).ToList(),
                };
            }
            shared.Enabled = false;
            changed = true;
        }
        if (changed) _settings.Save();
        return changed;
    }

    void SetSchedule(string target, JsonElement msg)
    {
        var schedule = new Schedule { Enabled = msg.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True };
        if (msg.TryGetProperty("slots", out var slots) && slots.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in slots.EnumerateArray().Take(48))
            {
                var slot = new ScheduleSlot
                {
                    Time = el.TryGetProperty("time", out var t) ? t.GetString() ?? "" : "",
                    ItemId = el.TryGetProperty("itemId", out var i) ? i.GetString() ?? "" : "",
                };
                if (slot.Minutes < 0 || _library.Get(slot.ItemId) is null) continue;
                schedule.Slots.RemoveAll(x => x.Minutes == slot.Minutes);
                schedule.Slots.Add(slot);
            }
        }
        schedule.Slots.Sort((x, y) => x.Minutes.CompareTo(y.Minutes));
        _settings.Schedules[target] = schedule;
        _settings.Save();
    }

    void AssignTo(string target, string? id)
    {
        if (target == "all")
        {
            _settings.SameOnAll = true;
            _settings.AllId = id;
        }
        else
        {
            _settings.SplitPerDisplay(Screen.AllScreens.Select(s => s.DeviceName));
            if (id is null) _settings.Assignments.Remove(target);
            else _settings.Assignments[target] = id;
        }
        _settings.Save();
    }

    async Task ImportAsync(LibraryWindow ui, IEnumerable<string> paths)
    {
        int added = 0;
        var errors = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var item = await Task.Run(() => LibraryStore.ImportFile(path));
                _library.Add(item);
                added++;
                PushState();
            }
            catch (Exception ex)
            {
                Log.Error($"Import {path}", ex);
                errors.Add(ex.Message);
            }
        }

        if (errors.Count > 0) ui.Toast(errors[0] + (errors.Count > 1 ? $" (and {errors.Count - 1} more)" : ""), error: true);
        else if (added > 0) ui.Toast(added == 1 ? "Wallpaper added" : $"{added} wallpapers added");
        PushState();
    }

    void ApplySetting(string key, JsonElement value)
    {
        bool B() => value.ValueKind == JsonValueKind.True;
        switch (key)
        {
            case "pauseOnFullscreen": _settings.PauseOnFullscreen = B(); break;
            case "pauseOnMaximized": _settings.PauseOnMaximized = B(); break;
            case "pauseOnBattery": _settings.PauseOnBattery = B(); break;
            case "pauseOnLock": _settings.PauseOnLock = B(); break;
            case "muted": _settings.Muted = B(); break;
            case "transitionSeconds" when value.ValueKind == JsonValueKind.Number:
                _settings.TransitionSeconds = Math.Round(Math.Clamp(value.GetDouble(), 0, 30), 1);
                break;
            case "volume" when value.ValueKind == JsonValueKind.Number:
                _settings.Volume = Math.Clamp(value.GetInt32(), 0, 100);
                break;
            case "fit" when value.GetString() is "cover" or "contain" or "fill":
                _settings.Fit = value.GetString()!;
                break;
            case "startWithWindows":
                _settings.StartWithWindows = B();
                StartupRegistration.Apply(_settings.StartWithWindows);
                break;
            default:
                return;
        }
        _settings.Save();
        foreach (var w in _windows.Values) w.ApplySettings(_settings);
        UpdateTray();
        Tick();
    }

    // ---------- shutdown ----------

    void Exit()
    {
        if (_exiting) return;
        _exiting = true;

        _pauseTimer.Stop();
        _rebuildTimer.Stop();
        _pointerTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        _libraryWindow?.Close();
        CloseAllWindows();
        DesktopHost.RepaintSystemWallpaper();

        _tray.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showWait.Unregister(null);
            _showEvent.Dispose();
            _shellWatcher.Dispose();
            _tray.Dispose();
            _icon.Dispose();
            _pauseTimer.Dispose();
            _pointerTimer.Dispose();
            _rebuildTimer.Dispose();
            _invoker.Dispose();
        }
        base.Dispose(disposing);
    }
}
