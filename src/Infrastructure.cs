using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Driftwall;

internal static class AppPaths
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Driftwall");

    public static string Library => Path.Combine(Root, "library");
    public static string LibraryIndex => Path.Combine(Root, "library.json");
    public static string Settings => Path.Combine(Root, "settings.json");
    public static string WebViewData => Path.Combine(Root, "WebView2");
    /// <summary>The library window's own browser profile, so a struggling wallpaper can't freeze the UI.</summary>
    public static string WebViewUiData => Path.Combine(Root, "WebView2-UI");
    public static string LogFile => Path.Combine(Root, "driftwall.log");
    public static string Cache => Path.Combine(Root, "cache");
    public static string Web => Path.Combine(AppContext.BaseDirectory, "web");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Library);
        Directory.CreateDirectory(Cache);
    }
}

/// <summary>Virtual hosts that map local folders into WebView2.</summary>
internal static class Hosts
{
    public const string App = "app.driftwall.example";
    public const string Media = "media.driftwall.example";
    public const string Cache = "cache.driftwall.example";

    public static void Map(CoreWebView2 core)
    {
        core.SetVirtualHostNameToFolderMapping(App, AppPaths.Web, CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping(Media, AppPaths.Library, CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping(Cache, AppPaths.Cache, CoreWebView2HostResourceAccessKind.Allow);
    }
}

internal static class Log
{
    static readonly object Gate = new();

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string message, Exception? ex) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                var file = AppPaths.LogFile;
                if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) File.Delete(file);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static T? ReadFile<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read {path}", ex);
            return null;
        }
    }

    public static void WriteFile<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}

internal static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Driftwall";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled && Environment.ProcessPath is { } exe)
                key.SetValue(ValueName, $"\"{exe}\" --tray");
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error("Start with Windows", ex);
        }
    }
}

/// <summary>Draws the app icon at runtime so the tray and windows don't depend on image files.</summary>
internal static class AppIcon
{
    public static Icon Create(int size = 32)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(1, 1, size - 2, size - 2);
            using var path = RoundedRect(rect, size * 0.26f);
            using var fill = new LinearGradientBrush(rect, Color.FromArgb(124, 92, 255), Color.FromArgb(0, 196, 180), 45f);
            g.FillPath(fill, path);

            DrawWave(g, size, size * 0.42f, size / 9f, Color.White);
            DrawWave(g, size, size * 0.64f, size / 12f, Color.FromArgb(170, 255, 255, 255));
        }

        var handle = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            Native.DestroyIcon(handle);
        }
    }

    static void DrawWave(Graphics g, int size, float y, float width, Color color)
    {
        var pts = new PointF[9];
        for (int i = 0; i < pts.Length; i++)
        {
            float x = size * 0.2f + i * (size * 0.6f / (pts.Length - 1));
            pts[i] = new PointF(x, y + MathF.Sin(i / (float)(pts.Length - 1) * MathF.PI * 2) * size * 0.07f);
        }
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawCurve(pen, pts);
    }

    static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>A hidden top-level window that hears Explorer restart (TaskbarCreated).</summary>
internal sealed class ShellWatcher : NativeWindow, IDisposable
{
    readonly int _taskbarCreated = (int)Native.RegisterWindowMessage("TaskbarCreated");
    readonly Action _onExplorerRestart;

    public ShellWatcher(Action onExplorerRestart)
    {
        _onExplorerRestart = onExplorerRestart;
        CreateHandle(new CreateParams { Caption = "DriftwallShellWatcher" });
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == _taskbarCreated) _onExplorerRestart();
        base.WndProc(ref m);
    }

    public void Dispose() => DestroyHandle();
}
