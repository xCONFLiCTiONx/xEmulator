using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using xEmulator.Services;

namespace xEmulator.Views;

public partial class FloatingHudWindow : Window
{
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _topmostTimer;
    private int _monitorIndex;
    private IntPtr _trackedEmulatorHwnd;
    private IntPtr _attachedOwnerHwnd;
    private bool _allowTemporaryDemote;

    public event Action? BackRequested;
    public event Action? HomeRequested;
    public event Action? RecentsRequested;
    public event Action? ToggleFullscreenRequested;
    public event Action? ToggleKeymapRequested;
    public event Action? ToggleGamepadRequested;
    public event Action? VolDownRequested;
    public event Action? VolUpRequested;
    public event Action? MuteRequested;
    public event Action? ScreenshotRequested;
    public event Action? SaveSnapshotRequested;
    public event Action? ShowLauncherRequested;

    public FloatingHudWindow()
    {
        InitializeComponent();

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            Collapse();
        };

        // Periodically verify HWND_TOPMOST while visible so fullscreen DWM / DirectFlip
        // transitions can never bury the overlay, without spamming SetWindowPos every frame.
        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _topmostTimer.Tick += (_, _) =>
        {
            if (IsVisible)
            {
                EnsureTopmost(_trackedEmulatorHwnd, force: false);
            }
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _topmostTimer.Start();
                EnsureTopmost(_trackedEmulatorHwnd, force: true);
            }
            else
            {
                _topmostTimer.Stop();
                DetachOwner();
            }
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            exStyle |= Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_TOPMOST;
            Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE, new IntPtr(exStyle));

            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);

            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0,
                Win32Native.SWP_FRAMECHANGED | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE |
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER);
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero && !_allowTemporaryDemote)
        {
            var wp = Marshal.PtrToStructure<Win32Native.WINDOWPOS>(lParam);
            if ((wp.flags & Win32Native.SWP_NOZORDER) == 0 && wp.hwndInsertAfter != Win32Native.HWND_TOPMOST)
            {
                wp.hwndInsertAfter = Win32Native.HWND_TOPMOST;
                Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
            }
        }
        return IntPtr.Zero;
    }

    public void PositionOnMonitor(int monitorIndex)
    {
        _monitorIndex = monitorIndex;
        var screens = System.Windows.Forms.Screen.AllScreens;
        var screen = (monitorIndex >= 0 && monitorIndex < screens.Length)
            ? screens[monitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

        UpdateLayout();

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        double dipWidth = ActualWidth > 1 ? ActualWidth : DesiredSize.Width;
        if (dipWidth <= 1) dipWidth = 136;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int physWidth = (int)Math.Round(dipWidth * dpi.DpiScaleX);
            if (Win32Native.GetWindowRect(hwnd, out var rect) && rect.Width > 1)
                physWidth = rect.Width;

            int physX = screen.Bounds.Left + (screen.Bounds.Width - physWidth) / 2;
            int physY = screen.Bounds.Top;

            Win32Native.SetWindowPos(
                hwnd,
                Win32Native.HWND_TOPMOST,
                physX,
                physY,
                0,
                0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
            return;
        }

        double dpiX = 1.0 / dpi.DpiScaleX;
        double dpiY = 1.0 / dpi.DpiScaleY;
        double screenLeft = screen.Bounds.Left * dpiX;
        double screenTop = screen.Bounds.Top * dpiY;
        double screenWidth = screen.Bounds.Width * dpiX;

        Left = screenLeft + (screenWidth - dipWidth) / 2.0;
        Top = screenTop;
    }

    public void DetachOwner()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && _attachedOwnerHwnd != IntPtr.Zero)
        {
            try { Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWLP_HWNDPARENT, IntPtr.Zero); } catch { }
        }
        _attachedOwnerHwnd = IntPtr.Zero;
        _trackedEmulatorHwnd = IntPtr.Zero;
    }

    /// <summary>
    /// Guarantees the HUD stays above the fullscreen emulator window by binding the emulator as
    /// its Win32 owner (GWLP_HWNDPARENT) — which win32k guarantees is ALWAYS rendered above the
    /// owner even in fullscreen — and keeping HWND_TOPMOST asserted without activating the HUD.
    /// </summary>
    public void EnsureTopmost(IntPtr emulatorHwnd = default, bool force = false)
    {
        if (emulatorHwnd != IntPtr.Zero)
            _trackedEmulatorHwnd = emulatorHwnd;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible) return;

        // Bind emulatorHwnd as the Win32 owner so Windows' fullscreen z-order band promotes
        // the HUD together with the emulator and can never place the emulator above it.
        if (_trackedEmulatorHwnd != IntPtr.Zero &&
            Win32Native.IsWindow(_trackedEmulatorHwnd) &&
            !Win32Native.IsHungAppWindow(_trackedEmulatorHwnd))
        {
            if (_attachedOwnerHwnd != _trackedEmulatorHwnd)
            {
                Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWLP_HWNDPARENT, _trackedEmulatorHwnd);
                _attachedOwnerHwnd = _trackedEmulatorHwnd;
                force = true;
            }
        }
        else if (_attachedOwnerHwnd != IntPtr.Zero)
        {
            Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWLP_HWNDPARENT, IntPtr.Zero);
            _attachedOwnerHwnd = IntPtr.Zero;
        }

        long exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
        bool lostTopmostBit = (exStyle & Win32Native.WS_EX_TOPMOST) == 0;
        bool behindEmulator = _trackedEmulatorHwnd != IntPtr.Zero &&
                              Win32Native.IsWindow(_trackedEmulatorHwnd) &&
                              !Win32Native.IsWindowAbove(hwnd, _trackedEmulatorHwnd);

        if (force || lostTopmostBit || behindEmulator)
        {
            _allowTemporaryDemote = true;
            try
            {
                Win32Native.SetWindowPos(hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
            }
            finally
            {
                _allowTemporaryDemote = false;
            }

            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE |
                Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER);
        }
    }

    public void UpdateBadges(bool isTrueFullscreen, bool keymapEnabled)
    {
        Dispatcher.Invoke(() =>
        {
            DisplayModeBtn.Content = isTrueFullscreen ? "Maximized (F11)" : "Fullscreen (F11)";
            KeymapBtn.Content = keymapEnabled ? "Keymap: ON (F9)" : "Keymap: OFF (F9)";
            KeymapBtn.Style = (Style)FindResource(keymapEnabled ? "SuccessButton" : "DarkButton");
            PositionOnMonitor(_monitorIndex);
        });
    }

    public void UpdateMuteBadge(bool isMuted)
    {
        Dispatcher.Invoke(() =>
        {
            MuteBtn.Content = isMuted ? "Muted" : "Mute";
            MuteBtn.Style = (Style)FindResource(isMuted ? "AccentTintedButton" : "DarkButton");
            PositionOnMonitor(_monitorIndex);
        });
    }

    public void UpdateGamepadBadge(bool enabled, bool connected)
    {
        Dispatcher.Invoke(() =>
        {
            GamepadBtn.Content = !enabled ? "Pad: OFF" : (connected ? "Pad: LIVE" : "Pad: ON");
            GamepadBtn.Style = (Style)FindResource(enabled && connected ? "SuccessButton" : (enabled ? "AccentTintedButton" : "DarkButton"));
            PositionOnMonitor(_monitorIndex);
        });
    }

    public void ExpandTemporarily()
    {
        Dispatcher.Invoke(() =>
        {
            Expand();
            _collapseTimer.Stop();
            _collapseTimer.Interval = TimeSpan.FromSeconds(3.2);
            _collapseTimer.Start();
        });
    }

    private void Expand()
    {
        CollapsedHandle.Visibility = Visibility.Collapsed;
        ExpandedBar.Visibility = Visibility.Visible;
        PositionOnMonitor(_monitorIndex);
        EnsureTopmost(_trackedEmulatorHwnd, force: false);
    }

    private void Collapse()
    {
        ExpandedBar.Visibility = Visibility.Collapsed;
        CollapsedHandle.Visibility = Visibility.Visible;
        PositionOnMonitor(_monitorIndex);
        EnsureTopmost(_trackedEmulatorHwnd, force: false);
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _collapseTimer.Stop();
        Expand();
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _collapseTimer.Interval = TimeSpan.FromMilliseconds(550);
        _collapseTimer.Start();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
    private void Home_Click(object sender, RoutedEventArgs e) => HomeRequested?.Invoke();
    private void Recents_Click(object sender, RoutedEventArgs e) => RecentsRequested?.Invoke();
    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreenRequested?.Invoke();
    private void ToggleKeymap_Click(object sender, RoutedEventArgs e) => ToggleKeymapRequested?.Invoke();
    private void ToggleGamepad_Click(object sender, RoutedEventArgs e) => ToggleGamepadRequested?.Invoke();
    private void VolDown_Click(object sender, RoutedEventArgs e) => VolDownRequested?.Invoke();
    private void VolUp_Click(object sender, RoutedEventArgs e) => VolUpRequested?.Invoke();
    private void Mute_Click(object sender, RoutedEventArgs e) => MuteRequested?.Invoke();
    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotRequested?.Invoke();
    private void SaveSnapshot_Click(object sender, RoutedEventArgs e) => SaveSnapshotRequested?.Invoke();
    private void ShowLauncher_Click(object sender, RoutedEventArgs e) => ShowLauncherRequested?.Invoke();
}
