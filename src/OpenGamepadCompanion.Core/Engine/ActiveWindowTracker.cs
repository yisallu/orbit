using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenGamepadCompanion.Core.Diagnostics;

namespace OpenGamepadCompanion.Core.Engine;

public sealed record ActiveProcessInfo(
    string ProcessName,
    string? ExecutablePath,
    string WindowTitle,
    bool IsFullscreen,
    IntPtr WindowHandle,
    string FullscreenReason = ""
);

public interface IActiveWindowTracker
{
    ActiveProcessInfo GetCurrentForeground();
    IReadOnlyList<(string ProcessName, string? ExecutablePath)> GetRecentProcesses();
    bool IsCursorOnBrowserTabBar(ActiveProcessInfo foreground);
}

public sealed class ActiveWindowTracker : IActiveWindowTracker, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, System.Text.StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int GWL_STYLE = -16;
    private const uint WS_CAPTION = 0x00C00000;
    private const uint WS_THICKFRAME = 0x00040000;
    private const uint GA_ROOT = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int HTCLIENT = 1;

    /// <summary>
    /// Built-in desktop apps, IDEs, browsers, terminals, chat clients, and media viewers
    /// that must NEVER trigger game-fullscreen auto-pause even when maximized or in F11 fullscreen.
    /// </summary>
    private static readonly HashSet<string> AlwaysDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "SearchHost", "SearchUI", "StartMenuExperienceHost", "ShellExperienceHost",
        "ApplicationFrameHost", "SystemSettings", "Taskmgr", "regedit", "mmc",
        "Antigravity", "Code", "Cursor", "Windsurf", "devenv", "rider64", "idea64", "pycharm64", "webstorm64",
        "WindowsTerminal", "pwsh", "powershell", "cmd", "conhost", "alacritty", "wezterm-gui", "kitty",
        "chrome", "msedge", "firefox", "zen", "brave", "vivaldi", "opera", "arc", "thorium",
        "WeChat", "Weixin", "QQ", "Telegram", "Discord", "Slack", "Teams", "Feishu", "DingTalk",
        "Obsidian", "Notion", "Typora", "notepad", "notepad++",
        "vlc", "mpv", "PotPlayerMini64", "PotPlayer64", "PotPlayer", "mpc-hc64", "mpc-hc32", "wmplayer",
        "Honeyview", "nomacs", "ShareX", "Snipaste", "glazewm", "yasb",
        "Orbit", "OpenGamepadCompanion"
    };

    private static readonly ActiveProcessInfo EmptyForeground = new("", null, "", false, IntPtr.Zero);
    private const long NullForegroundDebounceMs = 200;

    private readonly LinkedList<(string ProcessName, string? ExecutablePath)> _recent = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _watcherThread;
    private readonly object _refreshLock = new();
    private readonly System.Text.StringBuilder _exePathSb = new(1024);
    private readonly System.Text.StringBuilder _titleSb = new(256);
    private volatile ActiveProcessInfo? _snapshot;
    private long _nullForegroundSinceMs;

    private IntPtr _cachedHwnd;
    private uint _cachedPid;
    private string _cachedProcName = "";
    private string? _cachedExePath;
    private bool _cachedIsShellOrDesktop;
    private bool _cachedAlwaysDesktop;
    private bool _disposed;

    public ActiveWindowTracker()
    {
        _watcherThread = new Thread(WatcherLoop)
        {
            Name = "Orbit.ForegroundTracker",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _watcherThread.Start();
    }

    public IReadOnlyList<(string ProcessName, string? ExecutablePath)> GetRecentProcesses()
    {
        lock (_recent)
        {
            return _recent.ToList();
        }
    }

    public ActiveProcessInfo GetCurrentForeground()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            var lastSnap = _snapshot;
            if (lastSnap != null)
            {
                long nowMs = Environment.TickCount64;
                long since = Volatile.Read(ref _nullForegroundSinceMs);
                if (since == 0)
                {
                    Volatile.Write(ref _nullForegroundSinceMs, nowMs);
                    return lastSnap;
                }
                if (nowMs - since < NullForegroundDebounceMs)
                    return lastSnap;
            }
            return EmptyForeground;
        }

        if (Volatile.Read(ref _nullForegroundSinceMs) != 0)
            Volatile.Write(ref _nullForegroundSinceMs, 0);

        var snap = _snapshot;
        if (snap == null)
            return RefreshForeground(hwnd);

        if (snap.WindowHandle != hwnd)
            _wakeEvent.Set();

        return snap;
    }

    private void WatcherLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd != IntPtr.Zero)
                    RefreshForeground(hwnd);
            }
            catch
            {
                // Keep foreground tracker alive
            }

            // Instant wake via _wakeEvent.Set() on window switch; gentle 500ms fallback for same-HWND fullscreen transitions
            _wakeEvent.WaitOne(500);
        }
    }

    private ActiveProcessInfo RefreshForeground(IntPtr hwnd)
    {
        lock (_refreshLock)
        {
            var prevSnap = _snapshot;
            if (prevSnap != null && hwnd == _cachedHwnd && prevSnap.WindowHandle == hwnd)
            {
                // Same foreground HWND: known desktop apps / shell can never trigger fullscreen game auto-pause
                if (_cachedIsShellOrDesktop || _cachedAlwaysDesktop)
                    return prevSnap;

                // Non-desktop app on same HWND: only re-check fullscreen transition without re-opening the process
                var (fsNow, reasonNow) = CheckIsFullscreenGame(hwnd, _cachedExePath);
                if (fsNow == prevSnap.IsFullscreen &&
                    string.Equals(reasonNow, prevSnap.FullscreenReason, StringComparison.Ordinal))
                {
                    return prevSnap;
                }

                var updated = prevSnap with { IsFullscreen = fsNow, FullscreenReason = reasonNow };
                _snapshot = updated;
                return updated;
            }

            bool isShellOrDesktop = hwnd == GetShellWindow() || hwnd == GetDesktopWindow();
            GetWindowThreadProcessId(hwnd, out uint pid);

            string procName;
            string? exePath;
            if (pid != 0 && pid == _cachedPid && !string.IsNullOrEmpty(_cachedProcName))
            {
                procName = _cachedProcName;
                exePath = _cachedExePath;
            }
            else
            {
                procName = "";
                exePath = null;
                if (pid != 0)
                {
                    IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            _exePathSb.Clear();
                            int size = _exePathSb.Capacity;
                            if (QueryFullProcessImageName(hProc, 0, _exePathSb, ref size))
                            {
                                exePath = _exePathSb.ToString();
                                procName = Path.GetFileNameWithoutExtension(exePath);
                            }
                        }
                        finally
                        {
                            CloseHandle(hProc);
                        }
                    }

                    if (string.IsNullOrEmpty(procName))
                    {
                        try
                        {
                            using var p = Process.GetProcessById((int)pid);
                            procName = p.ProcessName;
                        }
                        catch
                        {
                            // Ignore inaccessible process
                        }
                    }
                }
            }

            _titleSb.Clear();
            GetWindowText(hwnd, _titleSb, _titleSb.Capacity);
            string title = _titleSb.ToString();

            bool alwaysDesktop = string.IsNullOrWhiteSpace(procName) || AlwaysDesktopApps.Contains(procName);
            bool isFullscreenGame = false;
            string fullscreenReason = "";
            if (!isShellOrDesktop && !alwaysDesktop)
            {
                (isFullscreenGame, fullscreenReason) = CheckIsFullscreenGame(hwnd, exePath);
            }

            _cachedHwnd = hwnd;
            _cachedPid = pid;
            _cachedProcName = procName;
            _cachedExePath = exePath;
            _cachedIsShellOrDesktop = isShellOrDesktop;
            _cachedAlwaysDesktop = alwaysDesktop;

            if (!string.IsNullOrWhiteSpace(procName) &&
                !string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(procName, "Orbit", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(procName, "OpenGamepadCompanion", StringComparison.OrdinalIgnoreCase))
            {
                TrackRecent(procName, exePath);
            }

            var info = new ActiveProcessInfo(procName, exePath, title, isFullscreenGame, hwnd, fullscreenReason);
            _snapshot = info;
            return info;
        }
    }

    private static (bool IsFullscreen, string Reason) CheckIsFullscreenGame(IntPtr hwnd, string? exePath)
    {
        if (!GetWindowRect(hwnd, out var winRect))
            return (false, "");

        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero)
            return (false, "");

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMon, ref mi))
            return (false, "");

        int monW = mi.rcMonitor.Right - mi.rcMonitor.Left;
        int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
        int winW = winRect.Right - winRect.Left;
        int winH = winRect.Bottom - winRect.Top;

        bool coversFullMonitor = monW > 0 && monH > 0
            && winRect.Left <= mi.rcMonitor.Left
            && winRect.Top <= mi.rcMonitor.Top
            && winRect.Right >= mi.rcMonitor.Right
            && winRect.Bottom >= mi.rcMonitor.Bottom
            && winW >= monW && winH >= monH;

        if (!coversFullMonitor)
            return (false, "");

        // 1. Direct3D Exclusive Fullscreen -> Definitely a game
        if (SHQueryUserNotificationState(out var quns) == 0 &&
            quns == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN)
        {
            return (true, "D3DExclusive");
        }

        // 2. Borderless Fullscreen Game check: must have no standard window caption/sizing frame (or live inside a game library path)
        uint style = unchecked((uint)GetWindowLong(hwnd, GWL_STYLE));
        bool hasStandardWindowChrome = (style & (WS_CAPTION | WS_THICKFRAME)) == (WS_CAPTION | WS_THICKFRAME);
        if (!hasStandardWindowChrome)
            return (true, "NoStandardChrome");

        if (!string.IsNullOrEmpty(exePath) &&
            (exePath.Contains("steamapps", StringComparison.OrdinalIgnoreCase) ||
             exePath.Contains("Epic Games", StringComparison.OrdinalIgnoreCase) ||
             exePath.Contains("Games", StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "GamePath");
        }

        return (false, "");
    }

    public bool IsCursorOnBrowserTabBar(ActiveProcessInfo foreground)
    {
        if (foreground.WindowHandle == IntPtr.Zero || !GetCursorPos(out var cursor))
            return false;

        IntPtr hitHwnd = WindowFromPoint(cursor);
        if (hitHwnd == IntPtr.Zero)
            return false;

        IntPtr rootHwnd = GetAncestor(hitHwnd, GA_ROOT);
        if (rootHwnd == IntPtr.Zero)
            rootHwnd = hitHwnd;
        if (rootHwnd == IntPtr.Zero)
            return false;

        if (rootHwnd != foreground.WindowHandle)
        {
            GetWindowThreadProcessId(rootHwnd, out uint rootPid);
            GetWindowThreadProcessId(foreground.WindowHandle, out uint fgPid);
            if (rootPid == 0 || rootPid != fgPid)
                return false;
        }

        uint style = unchecked((uint)GetWindowLong(rootHwnd, GWL_STYLE));
        if ((style & (WS_CAPTION | WS_THICKFRAME)) != (WS_CAPTION | WS_THICKFRAME))
            return false;

        if (DwmGetWindowAttribute(rootHwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var visibleRect, Marshal.SizeOf<RECT>()) != 0)
        {
            if (!GetWindowRect(rootHwnd, out visibleRect))
                return false;
        }

        bool isMaximized = IsZoomed(rootHwnd);
        IntPtr hMon = MonitorFromWindow(rootHwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                if (!isMaximized &&
                    visibleRect.Left <= mi.rcMonitor.Left &&
                    visibleRect.Top <= mi.rcMonitor.Top &&
                    visibleRect.Right >= mi.rcMonitor.Right &&
                    visibleRect.Bottom >= mi.rcMonitor.Bottom)
                {
                    return false;
                }

                if (isMaximized)
                {
                    visibleRect.Left = Math.Max(visibleRect.Left, mi.rcWork.Left);
                    visibleRect.Top = Math.Max(visibleRect.Top, mi.rcWork.Top);
                    visibleRect.Right = Math.Min(visibleRect.Right, mi.rcWork.Right);
                    visibleRect.Bottom = Math.Min(visibleRect.Bottom, mi.rcWork.Bottom);
                }
            }
        }

        uint dpi = 96;
        try
        {
            uint rawDpi = GetDpiForWindow(rootHwnd);
            if (rawDpi > 0)
                dpi = rawDpi;
        }
        catch
        {
            dpi = 96;
        }

        double scale = dpi / 96.0;
        double relYDip = (cursor.Y - visibleRect.Top) / scale;
        double maxTabBarDip = isMaximized ? 44.0 : 51.0;

        if (cursor.X < visibleRect.Left || cursor.X >= visibleRect.Right ||
            cursor.Y < visibleRect.Top || cursor.Y >= visibleRect.Bottom ||
            relYDip < 0 || relYDip > maxTabBarDip)
        {
            return false;
        }

        IntPtr lParam = unchecked((IntPtr)(uint)(((cursor.Y & 0xFFFF) << 16) | (cursor.X & 0xFFFF)));
        bool hasHitTest = SendMessageTimeout(
            rootHwnd,
            WM_NCHITTEST,
            IntPtr.Zero,
            lParam,
            SMTO_ABORTIFHUNG,
            25,
            out IntPtr hitResult) != IntPtr.Zero;
        int hitTestCode = hitResult.ToInt32();

        bool result = EvaluateTabBarHit(
            cursor.X, cursor.Y,
            visibleRect.Left, visibleRect.Top, visibleRect.Right, visibleRect.Bottom,
            dpi, isMaximized,
            hasHitTest, hitTestCode);

        OrbitLogger.Info(
            "TabBar",
            $"proc='{foreground.ProcessName}' cursor=({cursor.X},{cursor.Y}) top={visibleRect.Top} relYDip={relYDip:F1} scale={scale:F2} zoomed={isMaximized} ht={(hasHitTest ? hitTestCode.ToString() : "timeout")} -> {(result ? "TAB_BAR" : "FALLBACK")}");

        return result;
    }

    public static bool EvaluateTabBarHit(
        int cursorX, int cursorY,
        int winLeft, int winTop, int winRight, int winBottom,
        uint dpi, bool isMaximized,
        bool hasHitTest, int hitTestCode)
    {
        if (cursorX < winLeft || cursorX >= winRight || cursorY < winTop || cursorY >= winBottom)
            return false;

        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        double relYDip = (cursorY - winTop) / scale;
        double maxTabBarDip = isMaximized ? 44.0 : 51.0;
        if (relYDip < 0 || relYDip > maxTabBarDip)
            return false;

        if (hasHitTest)
            return hitTestCode == HTCLIENT;

        return (winRight - cursorX) / scale > 140.0;
    }

    private void TrackRecent(string procName, string? exePath)
    {
        lock (_recent)
        {
            var first = _recent.First;
            if (first != null && string.Equals(first.Value.ProcessName, procName, StringComparison.OrdinalIgnoreCase))
                return;

            for (var node = first; node != null; node = node.Next)
            {
                if (string.Equals(node.Value.ProcessName, procName, StringComparison.OrdinalIgnoreCase))
                {
                    _recent.Remove(node);
                    break;
                }
            }

            _recent.AddFirst((procName, exePath));
            while (_recent.Count > 20)
                _recent.RemoveLast();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _cts.Cancel();
        _wakeEvent.Set();
        try { _watcherThread.Join(300); } catch { }
        _wakeEvent.Dispose();
        _cts.Dispose();
    }
}
