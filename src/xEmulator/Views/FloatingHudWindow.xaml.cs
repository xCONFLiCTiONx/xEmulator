using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using xEmulator.Services;

namespace xEmulator.Views;

public partial class FloatingHudWindow : Window
{
    private readonly DispatcherTimer _collapseTimer;
    private int _monitorIndex;

    public event Action? BackRequested;
    public event Action? HomeRequested;
    public event Action? RecentsRequested;
    public event Action? ToggleFullscreenRequested;
    public event Action? ToggleKeymapRequested;
    public event Action? VolDownRequested;
    public event Action? VolUpRequested;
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

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE).ToInt64();
            exStyle |= Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW;
            Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE, new IntPtr(exStyle));
        };
    }

    public void PositionOnMonitor(int monitorIndex)
    {
        _monitorIndex = monitorIndex;
        var screens = System.Windows.Forms.Screen.AllScreens;
        var screen = (monitorIndex >= 0 && monitorIndex < screens.Length)
            ? screens[monitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

        // Convert physical pixels to WPF DIPs
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

        UpdateLayout();
        double screenLeft = screen.Bounds.Left * dpiX;
        double screenTop = screen.Bounds.Top * dpiY;
        double screenWidth = screen.Bounds.Width * dpiX;

        Left = screenLeft + (screenWidth - ActualWidth) / 2.0;
        Top = screenTop;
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
    }

    private void Collapse()
    {
        ExpandedBar.Visibility = Visibility.Collapsed;
        CollapsedHandle.Visibility = Visibility.Visible;
        PositionOnMonitor(_monitorIndex);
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
    private void VolDown_Click(object sender, RoutedEventArgs e) => VolDownRequested?.Invoke();
    private void VolUp_Click(object sender, RoutedEventArgs e) => VolUpRequested?.Invoke();
    private void Screenshot_Click(object sender, RoutedEventArgs e) => ScreenshotRequested?.Invoke();
    private void SaveSnapshot_Click(object sender, RoutedEventArgs e) => SaveSnapshotRequested?.Invoke();
    private void ShowLauncher_Click(object sender, RoutedEventArgs e) => ShowLauncherRequested?.Invoke();
}
