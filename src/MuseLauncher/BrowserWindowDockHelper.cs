using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace MuseLauncher;

public sealed record DockRestoreSnapshot(
    double Left,
    double Top,
    double Width,
    double Height,
    double MinWidth,
    WindowState WindowState);

/// <summary>
/// 仿「Muse from Meta」Chrome 侧边栏并排伴侣布局助手（纯 Win32 user32.dll）：
/// 将已连接的外部 Chromium 浏览器自动吸附到屏幕左侧约 66%，将 MuseLauncher 吸附到右侧约 34%（侧栏宽度 400–520 DIP），
/// 支持高 DPI 多屏与一键恢复原窗口尺寸。
/// </summary>
internal static class BrowserWindowDockHelper
{
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static readonly HashSet<string> KnownChromiumProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "opera", "chromium", "thorium", "arc", "360chrome", "360chromex", "browser",
    };

    /// <summary>尝试找到与当前已连接外部浏览器对应的顶层可见窗口句柄（绝不命中本启动器自身进程）。</summary>
    public static IntPtr FindExternalBrowserWindow(int preferredPid, string? browserLabelHint = null)
    {
        var selfPid = Environment.ProcessId;
        var exactMatches = new List<IntPtr>();
        var fallbackMatches = new List<IntPtr>();
        var hintLower = (browserLabelHint ?? "").ToLowerInvariant();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindowTextLengthW(hWnd) <= 0) return true;
            GetWindowThreadProcessId(hWnd, out var rawPid);
            var pid = unchecked((int)rawPid);
            if (pid <= 0 || pid == selfPid) return true;

            var clsBuf = new StringBuilder(64);
            GetClassNameW(hWnd, clsBuf, clsBuf.Capacity);
            var cls = clsBuf.ToString();
            if (!cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)) return true;

            if (preferredPid > 0 && pid == preferredPid)
            {
                exactMatches.Add(hWnd);
                return true;
            }

            try
            {
                using var proc = Process.GetProcessById(pid);
                var pname = proc.ProcessName ?? "";
                if (!KnownChromiumProcessNames.Contains(pname)) return true;
                if (!string.IsNullOrEmpty(hintLower)
                    && ((hintLower.Contains("edge") && pname.Equals("msedge", StringComparison.OrdinalIgnoreCase))
                        || (hintLower.Contains("chrome") && pname.Equals("chrome", StringComparison.OrdinalIgnoreCase))
                        || (hintLower.Contains("brave") && pname.Equals("brave", StringComparison.OrdinalIgnoreCase))
                        || (hintLower.Contains("vivaldi") && pname.Equals("vivaldi", StringComparison.OrdinalIgnoreCase))))
                {
                    exactMatches.Add(hWnd);
                }
                else
                {
                    fallbackMatches.Add(hWnd);
                }
            }
            catch { }

            return true;
        }, IntPtr.Zero);

        if (exactMatches.Count > 0) return exactMatches[0];
        if (fallbackMatches.Count > 0) return fallbackMatches[0];
        return IntPtr.Zero;
    }

    /// <summary>
    /// 进入「旁聊并排伴侣模式」：把外部浏览器贴左侧、把 MuseLauncher 变身为右侧 Chrome Side Panel 宽度伴侣。
    /// 返回是否成功移动了外部浏览器窗口，以及用于一键还原主窗口的快照。
    /// </summary>
    public static (bool MovedBrowser, DockRestoreSnapshot Snapshot) DockSideBySide(
        Window museWindow,
        int preferredBrowserPid,
        string? browserLabelHint)
    {
        var snap = new DockRestoreSnapshot(
            museWindow.Left,
            museWindow.Top,
            museWindow.Width,
            museWindow.Height,
            museWindow.MinWidth,
            museWindow.WindowState);

        var museHwnd = new WindowInteropHelper(museWindow).Handle;
        var browserHwnd = FindExternalBrowserWindow(preferredBrowserPid, browserLabelHint);
        var monitorAnchor = browserHwnd != IntPtr.Zero ? browserHwnd : museHwnd;
        var hMon = MonitorFromWindow(monitorAnchor, MONITOR_DEFAULTTONEAREST);

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hMon, ref mi))
            return (false, snap);

        var workLeftPx = mi.rcWork.Left;
        var workTopPx = mi.rcWork.Top;
        var workWidthPx = Math.Max(640, mi.rcWork.Right - mi.rcWork.Left);
        var workHeightPx = Math.Max(480, mi.rcWork.Bottom - mi.rcWork.Top);

        double dpiX = 1.0, dpiY = 1.0;
        var src = PresentationSource.FromVisual(museWindow);
        if (src?.CompositionTarget != null)
        {
            dpiX = src.CompositionTarget.TransformToDevice.M11;
            dpiY = src.CompositionTarget.TransformToDevice.M22;
            if (dpiX <= 0.1) dpiX = 1.0;
            if (dpiY <= 0.1) dpiY = 1.0;
        }

        // 右侧 Muse 伴侣宽度：类似 Chrome 侧栏，占 34% 且夹在 420–540 DIP 之间（窄屏兜底 380 DIP）
        var minSidePx = (int)Math.Round(400 * dpiX);
        var maxSidePx = (int)Math.Round(540 * dpiX);
        var museWidthPx = Math.Clamp((int)Math.Round(workWidthPx * 0.34), Math.Min(minSidePx, workWidthPx / 2), Math.Min(maxSidePx, workWidthPx / 2));
        var browserWidthPx = Math.Max((int)Math.Round(480 * dpiX), workWidthPx - museWidthPx);
        museWidthPx = Math.Max((int)Math.Round(380 * dpiX), workWidthPx - browserWidthPx);

        var movedBrowser = false;
        if (browserHwnd != IntPtr.Zero)
        {
            try
            {
                if (IsIconic(browserHwnd) || IsZoomed(browserHwnd))
                    ShowWindow(browserHwnd, SW_RESTORE);
                movedBrowser = SetWindowPos(
                    browserHwnd,
                    IntPtr.Zero,
                    workLeftPx,
                    workTopPx,
                    browserWidthPx,
                    workHeightPx,
                    SWP_NOZORDER | SWP_SHOWWINDOW);
            }
            catch { }
        }

        // 定位 MuseLauncher 到工作区右侧（转换回 WPF 逻辑像素）
        museWindow.WindowState = WindowState.Normal;
        museWindow.MinWidth = 380;
        museWindow.Left = (workLeftPx + browserWidthPx) / dpiX;
        museWindow.Top = workTopPx / dpiY;
        museWindow.Width = museWidthPx / dpiX;
        museWindow.Height = workHeightPx / dpiY;

        return (movedBrowser, snap);
    }

    /// <summary>将已连接的外部浏览器窗口恢复并前置显示，便于用户直接查看当前激活标签页。</summary>
    public static bool FocusExternalBrowserWindow(int preferredBrowserPid, string? browserLabelHint = null)
    {
        var browserHwnd = FindExternalBrowserWindow(preferredBrowserPid, browserLabelHint);
        if (browserHwnd == IntPtr.Zero) return false;
        try
        {
            if (IsIconic(browserHwnd))
                ShowWindow(browserHwnd, SW_RESTORE);
            SetForegroundWindow(browserHwnd);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void RestoreMainWindow(Window museWindow, DockRestoreSnapshot? snap)
    {
        if (snap == null) return;
        museWindow.MinWidth = Math.Max(380, snap.MinWidth);
        museWindow.WindowState = WindowState.Normal;
        museWindow.Left = snap.Left;
        museWindow.Top = snap.Top;
        museWindow.Width = snap.Width;
        museWindow.Height = snap.Height;
        if (snap.WindowState == WindowState.Maximized)
            museWindow.WindowState = WindowState.Maximized;
    }
}
