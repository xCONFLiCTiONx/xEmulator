using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class MouseThumbHookService : IDisposable
{
    private readonly ViewportControllerService _viewport;
    private readonly EmulatorEngineService _engine;
    private readonly Func<AppSettings> _getSettings;

    private IntPtr _kbHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private Win32Native.LowLevelProc? _kbProc;
    private Win32Native.LowLevelProc? _mouseProc;
    private DateTime _lastKeyActionUtc = DateTime.MinValue;
    private DateTime _lastMouseActionUtc = DateTime.MinValue;
    private DateTime _lastTopEdgeHudUtc = DateTime.MinValue;

    public event Action? ToggleFullscreenHotkey;
    public event Action? ToggleKeymapHotkey;
    public event Action? ShowHudHotkey;

    public MouseThumbHookService(
        ViewportControllerService viewport,
        EmulatorEngineService engine,
        Func<AppSettings> getSettings)
    {
        _viewport = viewport;
        _engine = engine;
        _getSettings = getSettings;
    }

    public void Start()
    {
        if (_kbHookId != IntPtr.Zero) return;

        using var curProc = Process.GetCurrentProcess();
        using var curModule = curProc.MainModule;
        var modHandle = Win32Native.GetModuleHandle(curModule?.ModuleName);

        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;

        _kbHookId = Win32Native.SetWindowsHookEx(Win32Native.WH_KEYBOARD_LL, _kbProc, modHandle, 0);
        _mouseHookId = Win32Native.SetWindowsHookEx(Win32Native.WH_MOUSE_LL, _mouseProc, modHandle, 0);
    }

    public void Stop()
    {
        if (_kbHookId != IntPtr.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_kbHookId);
            _kbHookId = IntPtr.Zero;
        }
        if (_mouseHookId != IntPtr.Zero)
        {
            Win32Native.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)Win32Native.WM_KEYDOWN || wParam == (IntPtr)Win32Native.WM_SYSKEYDOWN))
        {
            if (_engine.State == EngineState.Running && _viewport.IsEmulatorFocusedCached)
            {
                var info = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
                var key = KeyInterop.KeyFromVirtualKey((int)info.vkCode);
                bool altDown = (info.flags & 0x20) != 0;

                if (key == Key.F11)
                {
                    ToggleFullscreenHotkey?.Invoke();
                    return (IntPtr)1;
                }
                if (key == Key.F9)
                {
                    ToggleKeymapHotkey?.Invoke();
                    return (IntPtr)1;
                }
                if (altDown && key == Key.H)
                {
                    _ = _engine.SendHomeAsync();
                    return (IntPtr)1;
                }
                if (altDown && key == Key.G)
                {
                    ShowHudHotkey?.Invoke();
                    return (IntPtr)1;
                }

                var settings = _getSettings();
                if (settings.EnableKeymapOverlay)
                {
                    if (TryDispatchKeymap(key, settings))
                        return (IntPtr)1;
                }
            }
        }
        return Win32Native.CallNextHookEx(_kbHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _engine.State == EngineState.Running && _viewport.IsEmulatorFocusedCached)
        {
            var settings = _getSettings();
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);

            // Intentional top-edge click trigger: clicking the very top edge of the monitor
            // always brings up and expands the floating HUD without swallowing the click.
            if (msg == Win32Native.WM_LBUTTONDOWN && settings.ShowFloatingHud)
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                var screen = (settings.TargetMonitorIndex >= 0 && settings.TargetMonitorIndex < screens.Length)
                    ? screens[settings.TargetMonitorIndex]
                    : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

                var b = screen.Bounds;
                if (info.pt.X >= b.Left && info.pt.X < b.Right &&
                    info.pt.Y >= b.Top && info.pt.Y <= b.Top + 10 &&
                    (DateTime.UtcNow - _lastTopEdgeHudUtc).TotalMilliseconds > 250)
                {
                    _lastTopEdgeHudUtc = DateTime.UtcNow;
                    ShowHudHotkey?.Invoke();
                }
            }

            if (!settings.EnableMouseThumbHelper)
                return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);

            if (msg == Win32Native.WM_XBUTTONDOWN)
            {
                int button = (int)((info.mouseData >> 16) & 0xFFFF);
                if (button == 1 && settings.MouseXButton1AsBack)
                {
                    _ = _engine.SendBackAsync();
                    return (IntPtr)1;
                }
                if (button == 2 && settings.MouseXButton2AsHome)
                {
                    _ = _engine.SendHomeAsync();
                    return (IntPtr)1;
                }
            }
            else if (msg == Win32Native.WM_RBUTTONDOWN && settings.RightClickAction != RightClickMode.PassThrough)
            {
                if ((DateTime.UtcNow - _lastMouseActionUtc).TotalMilliseconds > 180)
                {
                    _lastMouseActionUtc = DateTime.UtcNow;
                    if (settings.RightClickAction == RightClickMode.AndroidBack)
                    {
                        _ = _engine.SendBackAsync();
                        return (IntPtr)1;
                    }
                    if (settings.RightClickAction == RightClickMode.PinchZoomOut)
                    {
                        _ = _engine.SendNormalizedSwipeAsync(0.5, 0.42, 0.5, 0.58, 120);
                        return (IntPtr)1;
                    }
                }
            }
            else if (msg == Win32Native.WM_RBUTTONUP && settings.RightClickAction != RightClickMode.PassThrough)
            {
                return (IntPtr)1;
            }
        }

        return Win32Native.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private bool TryDispatchKeymap(Key key, AppSettings settings)
    {
        // Throttle to prevent flooding ADB shell
        if ((DateTime.UtcNow - _lastKeyActionUtc).TotalMilliseconds < 110)
            return false;

        var profile = settings.KeymapProfiles.FirstOrDefault(p =>
            p.Name.Equals(settings.ActiveKeymapProfile, StringComparison.OrdinalIgnoreCase))
            ?? settings.KeymapProfiles.FirstOrDefault();

        if (profile == null) return false;

        if (profile.EnableWasdThumbStick)
        {
            double cx = profile.StickCenterX;
            double cy = profile.StickCenterY;
            double r = profile.StickRadius;

            if (key == Key.W) { _lastKeyActionUtc = DateTime.UtcNow; _ = _engine.SendNormalizedSwipeAsync(cx, cy, cx, cy - r, 150); return true; }
            if (key == Key.S) { _lastKeyActionUtc = DateTime.UtcNow; _ = _engine.SendNormalizedSwipeAsync(cx, cy, cx, cy + r, 150); return true; }
            if (key == Key.A) { _lastKeyActionUtc = DateTime.UtcNow; _ = _engine.SendNormalizedSwipeAsync(cx, cy, cx - r, cy, 150); return true; }
            if (key == Key.D) { _lastKeyActionUtc = DateTime.UtcNow; _ = _engine.SendNormalizedSwipeAsync(cx, cy, cx + r, cy, 150); return true; }
        }

        var keyStr = key.ToString();
        var binding = profile.Bindings.FirstOrDefault(b => b.KeyName.Equals(keyStr, StringComparison.OrdinalIgnoreCase));
        if (binding == null) return false;

        _lastKeyActionUtc = DateTime.UtcNow;
        switch (binding.ActionType)
        {
            case KeyActionType.Tap:
                _ = _engine.SendNormalizedTapAsync(binding.NormX, binding.NormY);
                break;
            case KeyActionType.SwipeUp:
                _ = _engine.SendNormalizedSwipeAsync(binding.NormX, binding.NormY, binding.NormX, binding.NormY - 0.14, 150);
                break;
            case KeyActionType.SwipeDown:
                _ = _engine.SendNormalizedSwipeAsync(binding.NormX, binding.NormY, binding.NormX, binding.NormY + 0.14, 150);
                break;
            case KeyActionType.SwipeLeft:
                _ = _engine.SendNormalizedSwipeAsync(binding.NormX, binding.NormY, binding.NormX - 0.14, binding.NormY, 150);
                break;
            case KeyActionType.SwipeRight:
                _ = _engine.SendNormalizedSwipeAsync(binding.NormX, binding.NormY, binding.NormX + 0.14, binding.NormY, 150);
                break;
        }
        return true;
    }

    public void Dispose() => Stop();
}
