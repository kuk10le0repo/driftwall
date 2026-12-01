using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Driftwall;

/// <summary>The library and settings window. Its UI is web\ui\index.html, talking to the app over postMessage.</summary>
internal sealed class LibraryWindow : Form
{
    readonly WebView2 _web;
    readonly AppController _app;
    readonly CoreWebView2Environment _env;

    public LibraryWindow(AppController app, CoreWebView2Environment env, Icon icon)
    {
        _app = app;
        _env = env;

        Text = "Driftwall";
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1180, 760);
        MinimumSize = new Size(860, 580);
        BackColor = Color.FromArgb(14, 14, 20);

        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
        Controls.Add(_web);
        Load += async (_, _) => await InitAsync();
    }

    async Task InitAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async(_env);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.IsMuted = true;
            Hosts.Map(core);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WebMessageReceived += OnWebMessage;
            core.Navigate($"https://{Hosts.App}/ui/index.html");
        }
        catch (Exception ex)
        {
            Log.Error("Library window", ex);
        }
    }

    async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var msg = doc.RootElement.Clone();
            var cmd = msg.GetProperty("cmd").GetString() ?? "";

            var files = new List<string>();
            if (e.AdditionalObjects is { } objects)
                foreach (var o in objects)
                    if (o is CoreWebView2File f) files.Add(f.Path);

            await _app.HandleUiCommandAsync(this, cmd, msg, files);
        }
        catch (Exception ex)
        {
            Log.Error("UI command", ex);
            Toast(ex.Message, error: true);
        }
    }

    public void PostState(object state) => Send(new { type = "state", state });

    public void Toast(string message, bool error = false) => Send(new { type = "toast", message, error });

    public void Send(object payload)
    {
        if (IsDisposed || _web.CoreWebView2 is null) return;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, Json.Options));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _web.Dispose();
        base.Dispose(disposing);
    }
}
