using System.Text;
using static Driftwall.Native;

namespace Driftwall;

/// <summary>
/// Finds the window that sits between the desktop background and the desktop icons, and parents
/// wallpaper windows into it.
///
/// Classic layout (Windows 10 / Windows 11 before 24H2): sending Progman the undocumented 0x052C
/// message makes Explorer spawn a top-level WorkerW behind the icon layer (SHELLDLL_DefView).
/// We parent into that WorkerW.
///
/// "Raised desktop" layout (Windows 11 24H2 and later): the WorkerW is a child of Progman instead.
/// We parent into Progman and slot our window between SHELLDLL_DefView (icons) and that WorkerW.
/// </summary>
internal static class DesktopHost
{
    public static IntPtr Parent { get; private set; }
    public static bool RaisedDesktop { get; private set; }

    static IntPtr _shellView;
    static IntPtr _workerW;

    public static bool Prepare()
    {
        Parent = IntPtr.Zero;
        _shellView = _workerW = IntPtr.Zero;
        RaisedDesktop = false;

        var progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
        {
            Log.Info("Progman not found; Explorer may not be running.");
            return false;
        }

        // Ask Explorer to create the WorkerW behind the icons.
        SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(0x1), SMTO_NORMAL, 1000, out _);
        SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, 1000, out _);

        var childWorker = FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        if (childWorker != IntPtr.Zero)
        {
            RaisedDesktop = true;
            Parent = progman;
            _workerW = childWorker;
            _shellView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            Log.Info("Desktop layout: raised (Windows 11 24H2+).");
            return true;
        }

        IntPtr worker = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            if (FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                worker = FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
            return true;
        }, IntPtr.Zero);

        Parent = worker != IntPtr.Zero ? worker : progman;
        Log.Info(worker != IntPtr.Zero ? "Desktop layout: classic WorkerW." : "Desktop layout: fallback to Progman.");
        return true;
    }

    public static bool IsHealthy => Parent != IntPtr.Zero && IsWindow(Parent);

    public static void Attach(IntPtr hwnd, Rectangle screenBounds)
    {
        if (Parent == IntPtr.Zero) return;

        if (RaisedDesktop)
        {
            // Children of Progman on 24H2 need to be layered to be composed correctly.
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_LAYERED));
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
        }

        SetParent(hwnd, Parent);
        Place(hwnd, screenBounds);

        if (RaisedDesktop)
        {
            if (_shellView != IntPtr.Zero)
                SetWindowPos(hwnd, _shellView, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            if (_workerW != IntPtr.Zero)
                SetWindowPos(_workerW, hwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    /// <summary>Moves the window over the given monitor, in the parent's client coordinates.</summary>
    public static void Place(IntPtr hwnd, Rectangle screenBounds)
    {
        if (Parent == IntPtr.Zero) return;
        var r = new RECT(screenBounds);
        MapWindowPoints(IntPtr.Zero, Parent, ref r, 2);
        SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>
    /// On the classic layout the last wallpaper frame can stay painted on the WorkerW after we close.
    /// Re-applying the current Windows wallpaper repaints it.
    /// </summary>
    public static void RepaintSystemWallpaper()
    {
        if (RaisedDesktop) return;
        try
        {
            var sb = new StringBuilder(1024);
            if (SystemParametersInfoGet(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0) && sb.Length > 0)
                SystemParametersInfoSet(SPI_SETDESKWALLPAPER, 0, sb.ToString(), SPIF_UPDATEINIFILE);
        }
        catch (Exception ex)
        {
            Log.Error("Repaint wallpaper", ex);
        }
    }
}
