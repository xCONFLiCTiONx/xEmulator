using System.Diagnostics;
using System.Text;
using System.Windows.Threading;
using xEmulator.Models;

namespace xEmulator.Services;

/// <summary>
/// Finds the Android Emulator (qemu) window, applies True Fullscreen / Maximized placement and keeps it there.
///
/// The emulator shows its window ~4s after launch at a position it chooses itself (often the lower-right
/// of the screen) and later resizes itself (aspect lock, Android rotation). To place it deterministically we:
///   1. hook EVENT_OBJECT_SHOW for the qemu process so the window is grabbed the instant it appears (during boot),
///   2. hook EVENT_OBJECT_LOCATIONCHANGE so any self-move/resize by the emulator is snapped back to the target.
/// A system-wide EVENT_SYSTEM_FOREGROUND hook lets the HUD react immediately to focus changes.
/// </summary>
public sealed class ViewportControllerService : IDisposable
{
    private IntPtr _mainEmulatorHwnd = IntPtr.Zero;
    private readonly List<IntPtr> _hiddenSideToolbars = new();
    private long _originalStyle;
    private long _originalExStyle;
    private bool _capturedOriginalStyle;

    // Desired placement (what the user asked for)
    private bool _managed;
    private DisplayModePreference _mode = DisplayModePreference.TrueFullscreen;
    private int _monitorIndex;
    private bool _hideSideToolbar = true;
    private Win32Native.RECT _target;
    private DateTime _enforceUntilUtc = DateTime.MinValue;

    // Size re-apply bookkeeping (Qt aspect-locks the window; only re-apply when the emulator itself changes size)
    private (int W, int H)? _settledSize;
    private DateTime _lastApplyUtc = DateTime.MinValue;
    private readonly Queue<DateTime> _recentSizeReapplies = new();

    // WinEvent hooks (delegates must stay referenced for the lifetime of the hook)
    private readonly Win32Native.WinEventProc _foregroundProc;
    private readonly Win32Native.WinEventProc _qemuProc;
    private IntPtr _foregroundHook = IntPtr.Zero;
    private IntPtr _qemuHook = IntPtr.Zero;
    private uint _hookedPid;

    private readonly DispatcherTimer _enforceDebounce;
    private volatile bool _isEmulatorFocusedCached;

    public bool IsTrueFullscreen { get; private set; }
    public IntPtr EmulatorHwnd => _mainEmulatorHwnd;
    /// <summary>Lock-free cached focus state updated by WinEvent foreground hook (safe inside WH_MOUSE_LL/WH_KEYBOARD_LL).</summary>
    public bool IsEmulatorFocusedCached => _isEmulatorFocusedCached;

    public event Action<bool>? FullscreenStateChanged;
    /// <summary>Raised (on the UI thread) whenever the system foreground window changes.</summary>
    public event Action? ForegroundChanged;
    public event Action<string>? Log;

    public ViewportControllerService()
    {
        _foregroundProc = OnForegroundEvent;
        _qemuProc = OnQemuWinEvent;

        _enforceDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _enforceDebounce.Tick += (_, _) =>
        {
            _enforceDebounce.Stop();
            EnforcePlacement();
        };

        // Must be created on the UI thread (message loop delivers out-of-context events).
        _foregroundHook = Win32Native.SetWinEventHook(
            Win32Native.EVENT_SYSTEM_FOREGROUND, Win32Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _foregroundProc, 0, 0, Win32Native.WINEVENT_OUTOFCONTEXT);
    }

    /// <summary>
    /// Starts managing the emulator window. Safe to call before the emulator process exists: it waits for the
    /// window and places it the moment it is shown. Returns true once the window has been found and placed.
    /// </summary>
    public async Task<bool> AttachAndApplyModeAsync(DisplayModePreference mode, int monitorIndex, bool hideSideToolbar, int timeoutMs = 15000)
    {
        _managed = true;
        _mode = mode;
        _monitorIndex = monitorIndex;
        _hideSideToolbar = hideSideToolbar;

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && _managed)
        {
            EnsureQemuHook();

            if (_mainEmulatorHwnd != IntPtr.Zero && Win32Native.IsWindow(_mainEmulatorHwnd))
            {
                // Already grabbed by the show hook (or a previous attach) -> just re-apply.
                HideSideToolbars();
                ApplyDisplayMode(_mode, _monitorIndex);
                return true;
            }

            if (TryAdoptEmulatorWindow())
            {
                ApplyDisplayMode(_mode, _monitorIndex);
                return true;
            }
            await Task.Delay(100);
        }
        return false;
    }

    public void ApplyDisplayMode(DisplayModePreference mode, int monitorIndex)
        => ApplyDisplayModeCore(mode, monitorIndex, activate: true);

    private void ApplyDisplayModeCore(DisplayModePreference mode, int monitorIndex, bool activate)
    {
        if (!RefreshHandleIfNeeded()) return;
        if (Win32Native.IsHungAppWindow(_mainEmulatorHwnd)) return;

        _managed = true;
        _mode = mode;
        _monitorIndex = monitorIndex;

        var screen = GetScreen(monitorIndex);

        if (mode == DisplayModePreference.TrueFullscreen)
        {
            // Strip titlebar, borders, and frame -> pure WS_POPUP borderless fullscreen covering entire monitor (including taskbar)
            if (Win32Native.IsIconic(_mainEmulatorHwnd) || Win32Native.IsZoomed(_mainEmulatorHwnd))
                Win32Native.ShowWindowAsync(_mainEmulatorHwnd, Win32Native.SW_RESTORE);

            long style = Win32Native.GetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_STYLE).ToInt64();
            style &= ~(Win32Native.WS_CAPTION | Win32Native.WS_THICKFRAME | Win32Native.WS_MINIMIZEBOX |
                       Win32Native.WS_MAXIMIZEBOX | Win32Native.WS_SYSMENU | Win32Native.WS_BORDER | Win32Native.WS_DLGFRAME);
            style |= Win32Native.WS_POPUP | Win32Native.WS_VISIBLE;

            long exStyle = Win32Native.GetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            exStyle &= ~(Win32Native.WS_EX_DLGMODALFRAME | Win32Native.WS_EX_CLIENTEDGE |
                         Win32Native.WS_EX_STATICEDGE | Win32Native.WS_EX_WINDOWEDGE);

            Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_STYLE, new IntPtr(style));
            Win32Native.SetWindowLongPtr(_mainEmulatorHwnd, Win32Native.GWL_EXSTYLE, new IntPtr(exStyle));

            var b = screen.Bounds;
            _target = new Win32Native.RECT { Left = b.Left, Top = b.Top, Right = b.Right, Bottom = b.Bottom };
            _settledSize = null;
            _enforceUntilUtc = DateTime.UtcNow.AddSeconds(8);

            Win32Native.SetWindowPos(
                _mainEmulatorHwnd,
                Win32Native.HWND_TOP,
                b.X, b.Y, b.Width, b.Height,
                Win32Native.SWP_FRAMECHANGED | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER |
                Win32Native.SWP_ASYNCWINDOWPOS | (activate ? 0u : Win32Native.SWP_NOACTIVATE));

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
            _target = new Win32Native.RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
            _settledSize = null;
            _enforceUntilUtc = DateTime.UtcNow.AddSeconds(8);

            Win32Native.SetWindowPos(
                _mainEmulatorHwnd,
                Win32Native.HWND_NOTOPMOST,
                wa.X, wa.Y, wa.Width, wa.Height,
                Win32Native.SWP_FRAMECHANGED | Win32Native.SWP_SHOWWINDOW |
                Win32Native.SWP_ASYNCWINDOWPOS | (activate ? 0u : Win32Native.SWP_NOACTIVATE));

            Win32Native.ShowWindowAsync(_mainEmulatorHwnd, Win32Native.SW_SHOWMAXIMIZED);

            IsTrueFullscreen = false;
        }

        _lastApplyUtc = DateTime.UtcNow;

        if (activate)
        {
            Win32Native.ForceForeground(_mainEmulatorHwnd);
            _isEmulatorFocusedCached = true;
        }
        else
        {
            UpdateCachedFocus();
        }

        FullscreenStateChanged?.Invoke(IsTrueFullscreen);
    }

    /// <summary>Extends the "keep it in place" window, e.g. right after Android finished booting (rotation/resizes happen then).</summary>
    public void ExtendPlacementEnforcement(TimeSpan duration)
    {
        var until = DateTime.UtcNow + duration;
        if (until > _enforceUntilUtc) _enforceUntilUtc = until;
        _settledSize = null;
    }

    public void ToggleDisplayMode(int monitorIndex)
    {
        var next = IsTrueFullscreen ? DisplayModePreference.MaximizedWindow : DisplayModePreference.TrueFullscreen;
        ApplyDisplayMode(next, monitorIndex);
    }

    public void FocusEmulator()
    {
        if (!RefreshHandleIfNeeded()) return;
        if (Win32Native.IsHungAppWindow(_mainEmulatorHwnd)) return;
        if (Win32Native.IsIconic(_mainEmulatorHwnd))
            Win32Native.ShowWindowAsync(_mainEmulatorHwnd, IsTrueFullscreen ? Win32Native.SW_RESTORE : Win32Native.SW_SHOWMAXIMIZED);
        Win32Native.ForceForeground(_mainEmulatorHwnd);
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
        _managed = false;
        _enforceDebounce.Stop();
        UnhookQemu();
        _mainEmulatorHwnd = IntPtr.Zero;
        _hiddenSideToolbars.Clear();
        _capturedOriginalStyle = false;
        _settledSize = null;
        IsTrueFullscreen = false;
        _isEmulatorFocusedCached = false;
    }

    public void Dispose()
    {
        Reset();
        if (_foregroundHook != IntPtr.Zero)
        {
            Win32Native.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Hooks
    // ---------------------------------------------------------------------------------------------

    private void OnForegroundEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            UpdateCachedFocus(hwnd);
            ForegroundChanged?.Invoke();
        }
        catch { }
    }

    private void UpdateCachedFocus(IntPtr fgOverride = default)
    {
        if (_mainEmulatorHwnd == IntPtr.Zero)
        {
            _isEmulatorFocusedCached = false;
            return;
        }
        var fg = fgOverride != IntPtr.Zero ? fgOverride : Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            _isEmulatorFocusedCached = false;
            return;
        }
        if (fg == _mainEmulatorHwnd)
        {
            _isEmulatorFocusedCached = true;
            return;
        }
        Win32Native.GetWindowThreadProcessId(fg, out var fgPid);
        Win32Native.GetWindowThreadProcessId(_mainEmulatorHwnd, out var emuPid);
        _isEmulatorFocusedCached = emuPid != 0 && fgPid == emuPid;
    }

    private void OnQemuWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Win32Native.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;

        try
        {
            if (evt == Win32Native.EVENT_OBJECT_SHOW)
            {
                if (!_managed) return;

                bool haveMain = _mainEmulatorHwnd != IntPtr.Zero && Win32Native.IsWindow(_mainEmulatorHwnd);
                if (!haveMain)
                {
                    // Only adopt via the debounced timer so we never run cross-process Win32 calls inside the hook callback.
                    ScheduleEnforce();
                    return;
                }

                if (hwnd == _mainEmulatorHwnd)
                {
                    ScheduleEnforce();
                    return;
                }

                // Side toolbar re-shown by the emulator -> hide it again
                if (_hideSideToolbar && IsSideToolbar(hwnd))
                    HideSideToolbar(hwnd);
            }
            else if (evt == Win32Native.EVENT_OBJECT_LOCATIONCHANGE && hwnd == _mainEmulatorHwnd)
            {
                ScheduleEnforce();
            }
        }
        catch { }
    }

    private void ScheduleEnforce()
    {
        _enforceDebounce.Stop();
        _enforceDebounce.Start();
    }

    private void EnforcePlacement()
    {
        if (!_managed) return;
        if (_mainEmulatorHwnd == IntPtr.Zero || !Win32Native.IsWindow(_mainEmulatorHwnd))
        {
            if (TryAdoptEmulatorWindow())
                ApplyDisplayModeCore(_mode, _monitorIndex, activate: false);
            return;
        }
        if (Win32Native.IsHungAppWindow(_mainEmulatorHwnd)) return;
        if (!Win32Native.IsWindowVisible(_mainEmulatorHwnd) || Win32Native.IsIconic(_mainEmulatorHwnd)) return;

        // Fullscreen is always enforced (a borderless popup has no legitimate reason to move).
        // Maximized mode is only enforced during the settle period so the user can still move/restore it.
        if (!IsTrueFullscreen)
        {
            if (DateTime.UtcNow > _enforceUntilUtc) return;
            if (Win32Native.IsZoomed(_mainEmulatorHwnd)) return;
        }

        if (!Win32Native.GetWindowRect(_mainEmulatorHwnd, out var r)) return;

        var size = (r.Width, r.Height);
        bool posOff = r.Left != _target.Left || r.Top != _target.Top;

        if (_settledSize == null || DateTime.UtcNow - _lastApplyUtc < TimeSpan.FromMilliseconds(900))
        {
            // Settling after we applied the target: Qt may aspect-fit the size -> accept whatever it settles on.
            _settledSize = size;
        }
        else if (_settledSize.Value != size && CanReapplySize())
        {
            // The emulator resized itself (e.g. Android rotated) -> re-fill the target area.
            Log?.Invoke($"[VIEWPORT] Emulator resized itself to {r.Width}x{r.Height}; re-applying {(IsTrueFullscreen ? "fullscreen" : "maximized")} placement.");
            ApplyDisplayModeCore(_mode, _monitorIndex, activate: false);
            return;
        }

        if (posOff)
        {
            Log?.Invoke($"[VIEWPORT] Emulator moved itself to {r.Left},{r.Top}; snapping back to {_target.Left},{_target.Top}.");
            Win32Native.SetWindowPos(_mainEmulatorHwnd, IntPtr.Zero, _target.Left, _target.Top, 0, 0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_ASYNCWINDOWPOS);
        }
    }

    private bool CanReapplySize()
    {
        var now = DateTime.UtcNow;
        while (_recentSizeReapplies.Count > 0 && now - _recentSizeReapplies.Peek() > TimeSpan.FromSeconds(10))
            _recentSizeReapplies.Dequeue();
        if (_recentSizeReapplies.Count >= 3) return false;
        _recentSizeReapplies.Enqueue(now);
        return true;
    }

    private void EnsureQemuHook()
    {
        uint pid = 0;
        foreach (var p in Process.GetProcessesByName("qemu-system-x86_64"))
        {
            try { pid = (uint)p.Id; } catch { }
            finally { p.Dispose(); }
            if (pid != 0) break;
        }

        if (pid == 0 || pid == _hookedPid) return;

        UnhookQemu();
        _qemuHook = Win32Native.SetWinEventHook(
            Win32Native.EVENT_OBJECT_SHOW, Win32Native.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _qemuProc, pid, 0, Win32Native.WINEVENT_OUTOFCONTEXT);
        if (_qemuHook != IntPtr.Zero) _hookedPid = pid;
    }

    private void UnhookQemu()
    {
        if (_qemuHook != IntPtr.Zero)
        {
            Win32Native.UnhookWinEvent(_qemuHook);
            _qemuHook = IntPtr.Zero;
        }
        _hookedPid = 0;
    }

    // ---------------------------------------------------------------------------------------------
    // Window discovery
    // ---------------------------------------------------------------------------------------------

    private bool TryAdoptEmulatorWindow()
    {
        if (!TryFindEmulatorMainWindow(out var hwnd, out var sideWindows)) return false;

        if (hwnd != _mainEmulatorHwnd)
        {
            _mainEmulatorHwnd = hwnd;
            _capturedOriginalStyle = false;
            _hiddenSideToolbars.Clear();
        }

        if (!_capturedOriginalStyle)
        {
            _originalStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_STYLE).ToInt64();
            _originalExStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            _capturedOriginalStyle = true;
        }

        if (_hideSideToolbar)
            foreach (var side in sideWindows) HideSideToolbar(side);

        return true;
    }

    private void HideSideToolbars()
    {
        if (!_hideSideToolbar) return;
        if (TryFindEmulatorMainWindow(out _, out var sides))
            foreach (var side in sides) HideSideToolbar(side);
    }

    private void HideSideToolbar(IntPtr side)
    {
        if (Win32Native.IsHungAppWindow(side)) return;
        Win32Native.ShowWindowAsync(side, Win32Native.SW_HIDE);
        if (!_hiddenSideToolbars.Contains(side))
            _hiddenSideToolbars.Add(side);
    }

    private bool IsSideToolbar(IntPtr hwnd)
    {
        if (Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER) != _mainEmulatorHwnd) return false;
        if (!Win32Native.GetWindowRect(hwnd, out var r)) return false;
        return r.Width >= 20 && r.Width <= 120 && r.Height >= 20;
    }

    private bool RefreshHandleIfNeeded()
    {
        if (_mainEmulatorHwnd != IntPtr.Zero && Win32Native.IsWindow(_mainEmulatorHwnd))
            return true;

        return TryAdoptEmulatorWindow();
    }

    private static System.Windows.Forms.Screen GetScreen(int monitorIndex)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        return (monitorIndex >= 0 && monitorIndex < screens.Length)
            ? screens[monitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];
    }

    private static bool TryFindEmulatorMainWindow(out IntPtr mainHwnd, out List<IntPtr> sideWindows)
    {
        mainHwnd = IntPtr.Zero;
        sideWindows = new List<IntPtr>();

        var qemuPids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("qemu-system-x86_64"))
        {
            try { qemuPids.Add((uint)p.Id); } catch { }
            finally { p.Dispose(); }
        }
        if (qemuPids.Count == 0) return false;

        var candidates = new List<(IntPtr Hwnd, int Area, string Title)>();
        var allOwned = new List<(IntPtr Hwnd, int Width, int Height, IntPtr Owner)>();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!qemuPids.Contains(pid)) return true;
            if (!Win32Native.IsWindowVisible(hwnd)) return true;

            if (!Win32Native.GetWindowRect(hwnd, out var rect)) return true;
            if (rect.Width < 20 || rect.Height < 20) return true;

            var title = Win32Native.SafeGetWindowText(hwnd);
            var owner = Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER);

            allOwned.Add((hwnd, rect.Width, rect.Height, owner));

            // Main Android Emulator viewport is an unowned top-level window titled "Android Emulator - <avd>:<port>"
            if (owner == IntPtr.Zero && rect.Width >= 280 && rect.Height >= 200)
                candidates.Add((hwnd, rect.Width * rect.Height, title));
            return true;
        }, IntPtr.Zero);

        if (candidates.Count == 0) return false;

        var best = candidates
            .OrderByDescending(c => c.Title.StartsWith("Android Emulator", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(c => c.Area)
            .First();

        mainHwnd = best.Hwnd;

        foreach (var w in allOwned)
        {
            if (w.Hwnd == mainHwnd) continue;
            // Side toolbar is a narrow window owned by the main emulator window
            if (w.Width <= 120 && (w.Owner == mainHwnd || w.Owner == IntPtr.Zero))
                sideWindows.Add(w.Hwnd);
        }

        return true;
    }
}
