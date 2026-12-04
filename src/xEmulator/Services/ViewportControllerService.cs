using System.Diagnostics;
using System.Text;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class ViewportControllerService
{
    private IntPtr _mainEmulatorHwnd = IntPtr.Zero;
    private readonly List<IntPtr> _hiddenSideToolbars = new();
    private long _originalStyle;
    private long _originalExStyle;
    private bool _capturedOriginalStyle;

    public bool IsTrueFullscreen { get; private set; }
    public IntPtr EmulatorHwnd => _mainEmulatorHwnd;

    public event Action<bool>? FullscreenStateChanged;

    public async Task<bool> AttachAndApplyModeAsync(DisplayModePreference mode, int monitorIndex, bool hideSideToolbar, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (TryFindEmulatorMainWindow(out var hwnd, out var sideWindows))
            {
                _mainEmulatorHwnd = hwnd;
                if (!_capturedOriginalStyle)
                {
                    _originalStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
                    _originalExStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
                    _capturedOriginalStyle = true;
                }

                if (hideSideToolbar)
                {
                    foreach (var side in sideWindows)
                    {
                        Win32Native.ShowWindow(side, Win32Native.SW_HIDE);
                        if (!_hiddenSideToolbars.Contains(side))
                            _hiddenSideToolbars.Add(side);
                    }
                }

                ApplyDisplayMode(mode, monitorIndex);
                return true;
            }
            await Task.Delay(350);
        }
        return false;
    }

    public void ApplyDisplayMode(DisplayModePreference mode, int monitorIndex)
    {
        if (!RefreshHandleIfNeeded()) return;

        var screens = System.Windows.Forms.Screen.AllScreens;
        var screen = (monitorIndex >= 0 && monitorIndex < screens.Length)
            ? screens[monitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

        if (mode == DisplayModePreference.TrueFullscreen)
        {
            // Strip titlebar, borders, and frame -> pure WS_POPUP borderless fullscreen covering entire monitor (including taskbar)
            Win32Native.ShowWindow(_mainEmulatorHwnd, Win32Native.SW_RESTORE);
            long style = Win32Native.GetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_STYLE).ToInt64();
            style &= ~(Win32Native.WS_CAPTION | Win32Native.WS_THICKFRAME | Win32Native.WS_MINIMIZEBOX |
                       Win32Native.WS_MAXIMIZEBOX | Win32Native.WS_SYSMENU | Win32Native.WS_BORDER | Win32Native.WS_DLGFRAME);
            style |= Win32Native.WS_POPUP | Win32Native.WS_VISIBLE;

            long exStyle = Win32Native.GetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            exStyle &= ~(Win32Native.WS_EX_DLGMODALFRAME | Win32Native.WS_EX_CLIENTEDGE |
                         Win32Native.WS_EX_STATICEDGE | Win32Native.WS_EX_WINDOWEDGE);

            Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_STYLE, new IntPtr(style));
            Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_EXSTYLE, new IntPtr(exStyle));

            var bounds = screen.Bounds;
            Win32Native.SetWindowPos(
                _mainEmulatorHwnd,
                Win32Native.HWND_TOP,
                bounds.X, bounds.Y, bounds.Width, bounds.Height,
                Win32Native.SWP_FRAMECHANGED | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER);
            Win32Native.SetForegroundWindow(_mainEmulatorHwnd);

            IsTrueFullscreen = true;
        }
        else
        {
            // Restore standard dark-themed window frame and maximize within desktop work area
            long style = _capturedOriginalStyle
                ? (_originalStyle | Win32Native.WS_OVERLAPPEDWINDOW | Win32Native.WS_VISIBLE)
                : (Win32Native.WS_OVERLAPPEDWINDOW | Win32Native.WS_VISIBLE);
            style &= ~Win32Native.WS_POPUP;

            Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_STYLE, new IntPtr(style));
            if (_capturedOriginalStyle)
                Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_EXSTYLE, new IntPtr(_originalExStyle));

            Win32Native.ApplyDarkWindowChrome(_mainEmulatorHwnd);

            var wa = screen.WorkingArea;
            Win32Native.SetWindowPos(
                _mainEmulatorHwnd,
                Win32Native.HWND_NOTOPMOST,
                wa.X + 40, wa.Y + 40, Math.Max(960, wa.Width - 80), Math.Max(540, wa.Height - 80),
                Win32Native.SWP_FRAMECHANGED | Win32Native.SWP_SHOWWINDOW);

            Win32Native.ShowWindow(_mainEmulatorHwnd, Win32Native.SW_SHOWMAXIMIZED);
            Win32Native.SetForegroundWindow(_mainEmulatorHwnd);

            IsTrueFullscreen = false;
        }

        FullscreenStateChanged?.Invoke(IsTrueFullscreen);
    }

    public void ToggleDisplayMode(int monitorIndex)
    {
        var next = IsTrueFullscreen ? DisplayModePreference.MaximizedWindow : DisplayModePreference.TrueFullscreen;
        ApplyDisplayMode(next, monitorIndex);
    }

    public void FocusEmulator()
    {
        if (!RefreshHandleIfNeeded()) return;
        Win32Native.ShowWindow(_mainEmulatorHwnd, IsTrueFullscreen ? Win32Native.SW_SHOW : Win32Native.SW_SHOWMAXIMIZED);
        Win32Native.SetForegroundWindow(_mainEmulatorHwnd);
    }

    public bool IsEmulatorFocused()
    {
        if (!RefreshHandleIfNeeded()) return false;
        var fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == _mainEmulatorHwnd) return true;

        Win32Native.GetWindowThreadProcessId(fg, out var fgPid);
        Win32Native.GetWindowThreadProcessId(_mainEmulatorHwnd, out var emuPid);
        return fgPid != 0 && fgPid == emuPid;
    }

    public void Reset()
    {
        _mainEmulatorHwnd = IntPtr.Zero;
        _hiddenSideToolbars.Clear();
        _capturedOriginalStyle = false;
        IsTrueFullscreen = false;
    }

    private bool RefreshHandleIfNeeded()
    {
        if (_mainEmulatorHwnd != IntPtr.Zero && Win32Native.IsWindow(_mainEmulatorHwnd))
            return true;

        if (TryFindEmulatorMainWindow(out var hwnd, out _))
        {
            _mainEmulatorHwnd = hwnd;
            return true;
        }
        return false;
    }

    private static bool TryFindEmulatorMainWindow(out IntPtr mainHwnd, out List<IntPtr> sideWindows)
    {
        mainHwnd = IntPtr.Zero;
        sideWindows = new List<IntPtr>();

        var qemuPids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("qemu-system-x86_64"))
        {
            try { qemuPids.Add((uint)p.Id); } catch { }
        }
        if (qemuPids.Count == 0) return false;

        var candidates = new List<(IntPtr Hwnd, int Area, string Title)>();
        var allOwned = new List<(IntPtr Hwnd, int Width, int Height, string Title)>();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!qemuPids.Contains(pid)) return true;
            if (!Win32Native.IsWindowVisible(hwnd)) return true;

            if (!Win32Native.GetWindowRect(hwnd, out var rect)) return true;
            if (rect.Width < 20 || rect.Height < 20) return true;

            var sb = new StringBuilder(256);
            Win32Native.GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();

            allOwned.Add((hwnd, rect.Width, rect.Height, title));

            // Main Android Emulator viewport is the largest window (typically >= 300px wide)
            if (rect.Width >= 280 && rect.Height >= 200)
            {
                candidates.Add((hwnd, rect.Width * rect.Height, title));
            }
            return true;
        }, IntPtr.Zero);

        if (candidates.Count == 0) return false;

        // Prefer the largest window with "Android Emulator" in title, or simply the largest area
        var best = candidates
            .OrderByDescending(c => c.Title.Contains("Android Emulator", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(c => c.Area)
            .First();

        mainHwnd = best.Hwnd;

        foreach (var w in allOwned)
        {
            if (w.Hwnd == mainHwnd) continue;
            // Side toolbar is typically narrow (<= 110px wide)
            if (w.Width <= 120)
                sideWindows.Add(w.Hwnd);
        }

        return true;
    }
}
