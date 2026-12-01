using System.Runtime.InteropServices;
using static Driftwall.Native;

namespace Driftwall;

/// <summary>Works out which displays are covered by a fullscreen (or maximized) app.</summary>
internal static class PauseRules
{
    static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
        "ForegroundStaging", "MultitaskingViewFrame",
    };

    /// <param name="everything">True when Windows reports a D3D fullscreen game or presentation mode.</param>
    public static HashSet<string> CoveredDisplays(bool fullscreen, bool maximized, out bool everything)
    {
        everything = false;
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!fullscreen && !maximized) return covered;

        if (fullscreen && SHQueryUserNotificationState(out int state) == 0 &&
            (state == QUNS_RUNNING_D3D_FULL_SCREEN || state == QUNS_PRESENTATION_MODE))
        {
            everything = true;
            return covered;
        }

        uint myPid = (uint)Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == myPid) return true;
            if ((ExStyle(hwnd) & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT)) != 0) return true;
            if (IsCloaked(hwnd)) return true;
            if (ShellClasses.Contains(ClassName(hwnd))) return true;
            if (!GetWindowRect(hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return true;

            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL);
            if (monitor == IntPtr.Zero) return true;
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;

            var m = info.rcMonitor;
            bool isFullscreen = r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;

            if ((fullscreen && isFullscreen) || (maximized && IsZoomed(hwnd)))
                covered.Add(info.szDevice);
            return true;
        }, IntPtr.Zero);

        return covered;
    }

    public static bool OnBattery => SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
}
