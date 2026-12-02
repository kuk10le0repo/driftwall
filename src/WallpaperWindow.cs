using System.Drawing.Imaging;
using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Driftwall;

/// <summary>
/// One borderless window per display, parented behind the desktop icons. Every wallpaper type is
/// rendered by WebView2: videos, GIFs and images through web\player\player.html, layered
/// wallpapers through web\player\scene.html, HTML wallpapers and web pages directly.
/// </summary>
internal sealed class WallpaperWindow : Form
{
    // Injected into every page so pause/resume works for any web wallpaper. The player pages replace it.
    const string BridgeScript = """
        (() => {
          if (window.top !== window) return;
          const media = () => document.querySelectorAll('video,audio');
          window.__driftwall = {
            pause() { media().forEach(m => { if (!m.paused) { m.dataset.dwWasPlaying = '1'; m.pause(); } }); },
            resume() { media().forEach(m => { if (m.dataset.dwWasPlaying) { delete m.dataset.dwWasPlaying; m.play().catch(() => {}); } }); },
          };
        })();
        """;

    // Covers the new page with the previous wallpaper's last frame, then fades that cover out.
    const string FadeScript = """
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
        """;

    const string FadeReadyMessage = "driftwall:fade-ready";

    readonly WebView2 _web;
    readonly CoreWebView2Environment _env;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly System.Windows.Forms.Timer _fadeFallback = new() { Interval = 4000 };
    bool _ready;
    bool _isPaused;
    bool _wantPaused;
    string? _pendingFadeScript;
    bool _waitingForFade;

    public string DeviceName { get; }
    public Rectangle ScreenBounds { get; private set; }
    public string? ItemId { get; private set; }
    public bool IsLayered { get; private set; }

    /// <summary>Raised when the wallpapers' browser process died; the controller recreates the windows.</summary>
    public event Action? BrowserExited;

    readonly Queue<DateTime> _recoveries = new();
    public bool IsPaused => _isPaused || _wantPaused;

    public WallpaperWindow(Screen screen, CoreWebView2Environment env)
    {
        DeviceName = screen.DeviceName;
        ScreenBounds = screen.Bounds;
        _env = env;

        Text = "Driftwall wallpaper";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        BackgroundImageLayout = ImageLayout.Stretch;
        Location = new Point(-32000, -32000);
        Size = screen.Bounds.Size;

        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
        Controls.Add(_web);
        _fadeFallback.Tick += (_, _) => FinishFade();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void AttachToDesktop() => DesktopHost.Attach(Handle, ScreenBounds);

    public void Reposition(Rectangle bounds)
    {
        ScreenBounds = bounds;
        DesktopHost.Place(Handle, bounds);
    }

    public bool IsAttached => IsHandleCreated && Native.GetAncestor(Handle, Native.GA_PARENT) == DesktopHost.Parent;

    public async Task InitAsync()
    {
        await _web.EnsureCoreWebView2Async(_env);
        var core = _web.CoreWebView2;
        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDevToolsEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;

        Hosts.Map(core);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DOMContentLoaded += OnDomContentLoaded;
        core.NavigationCompleted += (_, e) => { if (!e.IsSuccess && _waitingForFade) FinishFade(); };
        core.WebMessageReceived += (_, e) =>
        {
            string? text = null;
            try { text = e.TryGetWebMessageAsString(); } catch (ArgumentException) { }
            if (text == FadeReadyMessage) FinishFade();
            else if (text is not null && text.StartsWith("driftwall:perf ", StringComparison.Ordinal))
                Log.Info($"Layered wallpaper on {DeviceName}: {text[15..Math.Min(text.Length, 400)]}");
        };
        core.ProcessFailed += OnProcessFailed;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);
        _ready = true;
    }

    /// <summary>
    /// A hung or crashed page would leave a frozen or black wallpaper (and on slow PCs could drag
    /// the whole app down), so log it and recover: reload the page, at most 3 times a minute.
    /// </summary>
    void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        Log.Info($"Wallpaper on {DeviceName}: {e.ProcessFailedKind} ({e.Reason}, exit code {e.ExitCode}), showing {ItemId}");
        if (IsDisposed) return;
        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                _ready = false;
                BeginInvoke(() => BrowserExited?.Invoke());
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
            case CoreWebView2ProcessFailedKind.FrameRenderProcessExited:
                var now = DateTime.UtcNow;
                while (_recoveries.Count > 0 && now - _recoveries.Peek() > TimeSpan.FromMinutes(1)) _recoveries.Dequeue();
                if (_recoveries.Count >= 3)
                {
                    Log.Info("Wallpaper keeps failing; leaving it stopped until it changes.");
                    break;
                }
                _recoveries.Enqueue(now);
                try { _web.CoreWebView2.Reload(); } catch (Exception ex) { Log.Error("Reload wallpaper", ex); }
                break;
        }
    }

    /// <summary>
    /// Shows a wallpaper. With <paramref name="transition"/> and a transition length set, the
    /// previous wallpaper's last frame stays on screen while the new one loads, then crossfades away.
    /// </summary>
    public async Task LoadItemAsync(WallpaperItem item, AppSettings settings, bool transition)
    {
        if (!_ready || IsDisposed) return;
        await _gate.WaitAsync();
        try
        {
            if (IsDisposed) return;
            var core = _web.CoreWebView2;
            bool fade = transition && ItemId is not null && settings.TransitionSeconds > 0.05;

            string? frameUrl = null;
            if (fade)
            {
                // When paused, the frozen frame is already the window background.
                if (!_isPaused) await FreezeFrameAsync();
                frameUrl = SaveFrameForFade();
                _web.Visible = false; // keep the new page out of sight until the cover is in place
            }

            // A suspended WebView wakes up on navigation; the next pause check re-applies pausing.
            if (_isPaused)
            {
                core.Resume();
                _isPaused = false;
            }

            ItemId = item.Id;
            IsLayered = item.Type == WallpaperType.Layered;
            core.IsMuted = settings.Muted;

            if (frameUrl is not null)
            {
                int ms = (int)Math.Round(settings.TransitionSeconds * 1000);
                _pendingFadeScript = FadeScript
                    .Replace("__URL__", JsonSerializer.Serialize(frameUrl))
                    .Replace("__MS__", ms.ToString(CultureInfo.InvariantCulture));
                _waitingForFade = true;
                _fadeFallback.Stop();
                _fadeFallback.Start();
            }
            else
            {
                _pendingFadeScript = null;
                _waitingForFade = false;
                _web.Visible = true;
                ClearFrozenFrame();
            }

            core.Navigate(TargetUrl(item, settings));
        }
        catch (Exception ex) when (IsDisposed || ex is ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Load wallpaper", ex);
            FinishFade();
        }
        finally
        {
            _gate.Release();
        }
    }

    static string TargetUrl(WallpaperItem item, AppSettings settings)
    {
        var url = LibraryStore.Url(item);
        return item.Type switch
        {
            WallpaperType.Video or WallpaperType.Gif or WallpaperType.Image =>
                $"https://{Hosts.App}/player/player.html?type={(item.Type == WallpaperType.Video ? "video" : "image")}" +
                $"&src={Uri.EscapeDataString(url)}&fit={Uri.EscapeDataString(settings.Fit)}&volume={settings.Volume}",
            WallpaperType.Layered => Scenes.PlayerUrl(item.Id),
            _ => url,
        };
    }

    async void OnDomContentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e)
    {
        var script = _pendingFadeScript;
        _pendingFadeScript = null;
        if (script is null || IsDisposed) return;
        try
        {
            await _web.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log.Error("Transition", ex);
            FinishFade();
        }
    }

    void FinishFade()
    {
        _fadeFallback.Stop();
        if (!_waitingForFade || IsDisposed) return;
        _waitingForFade = false;
        if (_isPaused) return; // stays frozen; resume will reveal the page

        _web.Visible = true;
        ClearFrozenFrame();
        _ = _web.CoreWebView2?.ExecuteScriptAsync("window.__driftwallFade && window.__driftwallFade()");
    }

    string? SaveFrameForFade()
    {
        if (BackgroundImage is null) return null;
        try
        {
            Directory.CreateDirectory(AppPaths.Cache);
            var name = "fade-" + string.Concat(DeviceName.Where(char.IsLetterOrDigit)) + ".jpg";
            BackgroundImage.Save(Path.Combine(AppPaths.Cache, name), ImageFormat.Jpeg);
            return $"https://{Hosts.Cache}/{name}?v={DateTime.UtcNow.Ticks}";
        }
        catch (Exception ex)
        {
            Log.Error("Save transition frame", ex);
            return null;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        if (!_ready) return;
        _web.CoreWebView2.IsMuted = settings.Muted;
        _ = _web.CoreWebView2.ExecuteScriptAsync(
            $"window.__driftwall && __driftwall.setVolume && __driftwall.setVolume({settings.Volume});" +
            $"window.__driftwall && __driftwall.setFit && __driftwall.setFit('{settings.Fit}');");
    }

    /// <summary>Sends the mouse position (-1..1 across this display) to a layered wallpaper for parallax.</summary>
    public void PostPointer(double x, double y)
    {
        if (!_ready || !IsLayered || IsPaused || _waitingForFade || IsDisposed) return;
        var ci = CultureInfo.InvariantCulture;
        _web.CoreWebView2.PostWebMessageAsJson(
            $"{{\"type\":\"pointer\",\"x\":{x.ToString("0.####", ci)},\"y\":{y.ToString("0.####", ci)}}}");
    }

    /// <summary>
    /// Pausing freezes the current frame as the window background, stops media, hides the WebView
    /// and suspends its renderer so it uses no CPU or GPU.
    /// </summary>
    public async Task SetPausedAsync(bool paused)
    {
        _wantPaused = paused;
        if (!_ready || IsDisposed) return;

        await _gate.WaitAsync();
        try
        {
            while (!IsDisposed && _isPaused != _wantPaused)
            {
                if (_wantPaused) await PauseCoreAsync();
                else await ResumeCoreAsync();
            }
        }
        catch (Exception ex) when (IsDisposed || ex is ObjectDisposedException or InvalidOperationException)
        {
            // Window closed mid-transition.
        }
        catch (Exception ex)
        {
            Log.Error("Pause/resume", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task FreezeFrameAsync()
    {
        try
        {
            // Not disposed on timeout: a late capture may still write into it.
            var ms = new MemoryStream();
            if (!await Within(_web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms), 3000, "Capture frame"))
                return;
            ms.Position = 0;
            using var captured = Image.FromStream(ms);
            var frame = new Bitmap(captured);
            var old = BackgroundImage;
            BackgroundImage = frame;
            old?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Capture frame", ex);
        }
    }

    async Task PauseCoreAsync()
    {
        var core = _web.CoreWebView2;
        if (!_waitingForFade) await FreezeFrameAsync(); // mid-transition the old frame is already showing
        await Within(core.ExecuteScriptAsync("window.__driftwall && __driftwall.pause()"), 2000, "Pause script");
        _web.Visible = false;
        try
        {
            await Within(core.TrySuspendAsync(), 3000, "Suspend");
        }
        catch (Exception ex)
        {
            Log.Error("Suspend", ex);
        }
        _isPaused = true;
    }

    async Task ResumeCoreAsync()
    {
        var core = _web.CoreWebView2;
        core.Resume();
        _isPaused = false;
        if (_waitingForFade) return; // the transition reveals the page when it's ready
        _web.Visible = true;
        await Within(core.ExecuteScriptAsync(
            "window.__driftwall && __driftwall.resume(); window.__driftwallFade && window.__driftwallFade()"), 2000, "Resume script");
        ClearFrozenFrame();
    }

    /// <summary>
    /// Waits for a WebView call, but not forever: a hung page never answers, and these run while
    /// holding the wallpaper's lock, which would stall every later change (and the schedule).
    /// </summary>
    static async Task<bool> Within(Task task, int ms, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(ms)) != task)
        {
            Log.Info($"{what} timed out after {ms} ms (the wallpaper page isn't responding)");
            _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe a late failure
            return false;
        }
        await task;
        return true;
    }

    void ClearFrozenFrame()
    {
        var old = BackgroundImage;
        BackgroundImage = null;
        old?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fadeFallback.Dispose();
            _web.Dispose();
            BackgroundImage?.Dispose();
        }
        base.Dispose(disposing);
    }
}
