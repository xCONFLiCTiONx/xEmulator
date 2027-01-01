using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using xEmulator.Models;
using xEmulator.Services;

namespace xEmulator.Views;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService = new();
    private readonly HardwareService _hardwareService = new();
    private readonly AndroidSdkService _sdkService = new();
    private readonly EmulatorEngineService _engine;
    private readonly GameLibraryService _libraryService;
    private readonly ViewportControllerService _viewport = new();
    private readonly MouseThumbHookService _inputHook;
    private readonly XboxControllerService _xboxController;
    private readonly FloatingHudWindow _hud = new();
    private readonly DispatcherTimer _hudVisibilityTimer;
    private readonly DispatcherTimer _hudPostFocusTimer;

    private AppSettings _settings = new();
    private List<GameEntry> _allGames = new();
    private readonly ObservableCollection<GameEntry> _filteredGames = new();
    private bool _isLoadingUi;
    private bool _windowReadyForPersistence;

    public MainWindow()
    {
        InitializeComponent();
        _engine = new EmulatorEngineService(_sdkService);
        _libraryService = new GameLibraryService(_engine);
        _inputHook = new MouseThumbHookService(_viewport, _engine, () => _settings);
        _xboxController = new XboxControllerService(_viewport, _engine, () => _settings);
        _xboxController.Log += AppendLog;
        _xboxController.StatusChanged += (connected, slot, padActive) =>
        {
            Dispatcher.BeginInvoke(() => UpdateXboxStatusUi(connected, slot, padActive));
        };

        GamesItemsControl.ItemsSource = _filteredGames;

        _settings = _settingsService.Load();

        SourceInitialized += (_, _) =>
        {
            Win32Native.ApplyDarkWindowChrome(this);
            Win32Native.RestoreWindowPlacement(
                this,
                _settings.WindowLeft,
                _settings.WindowTop,
                _settings.WindowWidth,
                _settings.WindowHeight,
                _settings.WindowMaximized);
        };
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        LocationChanged += (_, _) => { if (_windowReadyForPersistence) SaveWindowPlacement(); };
        SizeChanged += (_, _) => { if (_windowReadyForPersistence) SaveWindowPlacement(); };
        StateChanged += (_, _) => { if (_windowReadyForPersistence) SaveWindowPlacement(); };

        _engine.StateChanged += Engine_StateChanged;
        _engine.LogReceived += Engine_LogReceived;
        _engine.MuteStateChanged += isMuted =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _hud.UpdateMuteBadge(isMuted);
                if (ToggleMuteBtn != null)
                {
                    ToggleMuteBtn.Content = isMuted ? "Unmute Sound" : "Mute Sound";
                    ToggleMuteBtn.Style = (Style)FindResource(isMuted ? "AccentTintedButton" : "DarkButton");
                }
            });
        };
        _viewport.Log += AppendLog;
        // React instantly to focus changes, plus a 150ms follow-up after DWM finishes fullscreen band promotion
        _hudPostFocusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _hudPostFocusTimer.Tick += (_, _) =>
        {
            _hudPostFocusTimer.Stop();
            UpdateHudVisibility(forceTopmost: true);
        };
        _viewport.ForegroundChanged += () =>
        {
            Dispatcher.BeginInvoke(() => UpdateHudVisibility(forceTopmost: true));
            _hudPostFocusTimer.Stop();
            _hudPostFocusTimer.Start();
        };
        _viewport.FullscreenStateChanged += isFs =>
        {
            Dispatcher.Invoke(() =>
            {
                _hud.PositionOnMonitor(_settings.TargetMonitorIndex);
                _hud.UpdateBadges(isFs, _settings.EnableKeymapOverlay);
                UpdateModeButtonsVisual(isFs ? DisplayModePreference.TrueFullscreen : DisplayModePreference.MaximizedWindow);
                UpdateHudVisibility(forceTopmost: true);
                _hudPostFocusTimer.Stop();
                _hudPostFocusTimer.Start();
            });
        };

        // Wire hotkeys & HUD events (use BeginInvoke so low-level hooks never block)
        _inputHook.ToggleFullscreenHotkey += () => Dispatcher.BeginInvoke(() => _viewport.ToggleDisplayMode(_settings.TargetMonitorIndex));
        _inputHook.ToggleKeymapHotkey += () => Dispatcher.BeginInvoke(ToggleKeymapOverlay);
        _inputHook.ShowHudHotkey += () => Dispatcher.BeginInvoke(() =>
        {
            if (_engine.State != EngineState.Running || !_settings.ShowFloatingHud) return;
            if (!_hud.IsVisible)
            {
                _hud.Show();
                _hud.PositionOnMonitor(_settings.TargetMonitorIndex);
                _hud.UpdateBadges(_viewport.IsTrueFullscreen, _settings.EnableKeymapOverlay);
            }
            _hud.EnsureTopmost(_viewport.EmulatorHwnd, force: true);
            _hud.ExpandTemporarily();
        });

        _hud.BackRequested += () => _ = _engine.SendBackAsync();
        _hud.HomeRequested += () => _ = _engine.SendHomeAsync();
        _hud.RecentsRequested += () => _ = _engine.SendRecentsAsync();
        _hud.ToggleFullscreenRequested += () => _viewport.ToggleDisplayMode(_settings.TargetMonitorIndex);
        _hud.ToggleKeymapRequested += ToggleKeymapOverlay;
        _hud.ToggleGamepadRequested += () =>
        {
            _settings.EnableXboxController = !_settings.EnableXboxController;
            EnableXboxCheck.IsChecked = _settings.EnableXboxController;
            _settingsService.Save(_settings);
            _hud.UpdateGamepadBadge(_settings.EnableXboxController, _xboxController.IsControllerConnected);
            SetFooter(_settings.EnableXboxController ? "Xbox Controller passthrough ENABLED" : "Xbox Controller passthrough DISABLED");
        };
        _hud.VolDownRequested += () => _ = _engine.SendVolumeDownAsync();
        _hud.VolUpRequested += () => _ = _engine.SendVolumeUpAsync();
        _hud.MuteRequested += () => _ = _engine.ToggleMuteAsync(_settings.DefaultMediaVolume);
        _hud.ScreenshotRequested += async () =>
        {
            var (ok, res) = await _engine.CaptureScreenshotAsync();
            SetFooter(ok ? $"Screenshot saved: {res}" : $"Screenshot failed: {res}");
        };
        _hud.SaveSnapshotRequested += async () =>
        {
            var (ok, msg) = await _engine.SaveQuickSnapshotAsync();
            SetFooter(msg);
        };
        _hud.ShowLauncherRequested += () =>
        {
            Dispatcher.Invoke(() =>
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                Topmost = true;
                Topmost = false;
            });
        };

        // Keep Floating HUD visible ONLY when the emulator window is focused
        _hudVisibilityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _hudVisibilityTimer.Tick += (_, _) => UpdateHudVisibility();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PopulateMonitors();
        BindSettingsToUi();
        RefreshAvdStatusUi();
        _windowReadyForPersistence = true;
        SaveWindowPlacement();
        _inputHook.Start();
        _xboxController.Start();
        _hudVisibilityTimer.Start();

        await RefreshHardwareAsync();

        if (_sdkService.IsSdkValid(_settings.AndroidSdkPath))
        {
            if (await _engine.DetectAlreadyRunningAsync(_settings.AndroidSdkPath))
            {
                AppendLog("[ENGINE] Attached to already-running Android Emulator.");
                await _viewport.AttachAndApplyModeAsync(_settings.DefaultDisplayMode, _settings.TargetMonitorIndex, _settings.HideSideToolbar, timeoutMs: 3000);
                UpdateHudVisibility(forceTopmost: true);
            }
        }

        await RefreshLibraryAsync();
    }

    private void RefreshAvdStatusUi()
    {
        bool exists = _sdkService.AvdExists(_settings.AvdName);
        var avdDir = _sdkService.GetAvdDirectoryPath(_settings.AvdName);

        AvdPathText.Text = avdDir;
        AvdMissingBanner.Visibility = exists ? Visibility.Collapsed : Visibility.Visible;
        AvdMissingDescText.Text = $"AVD '{_settings.AvdName}' ({_settings.ResolutionPreset} {_settings.Orientation}, {_settings.CpuCores} cores, {_settings.RamMb} MB RAM, {_settings.DiskGb} GB storage) is ready to be created.";

        AvdStatusText.Text = exists ? $"Ready ({_settings.AvdName})" : "Not Created";
        AvdStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(exists ? "#0E2918" : "#2B1B0E"));
        AvdStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(exists ? "#22C55E" : "#FAAD3F"));

        CreateUpdateAvdBtn.Content = exists ? "Update Gaming AVD" : "Create Gaming AVD";
        DeleteAvdBtn.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
        OpenAvdFolderBtn.IsEnabled = exists;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveWindowPlacement();
        _hudVisibilityTimer.Stop();
        _hudPostFocusTimer.Stop();
        _inputHook.Dispose();
        _xboxController.Dispose();
        _hud.DetachOwner();
        _hud.Close();
        _viewport.Dispose();
        _engine.Dispose();
    }

    private void SaveWindowPlacement()
    {
        try
        {
            bool isMax = WindowState == WindowState.Maximized;
            var bounds = (WindowState == WindowState.Normal)
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            if (bounds.Width >= MinWidth && bounds.Height >= MinHeight &&
                !double.IsInfinity(bounds.Left) && !double.IsNaN(bounds.Left))
            {
                _settings.WindowLeft = bounds.Left;
                _settings.WindowTop = bounds.Top;
                _settings.WindowWidth = bounds.Width;
                _settings.WindowHeight = bounds.Height;
            }
            _settings.WindowMaximized = isMax;
            _settingsService.Save(_settings);
        }
        catch { }
    }

    private void PopulateMonitors()
    {
        MonitorCombo.Items.Clear();
        var screens = System.Windows.Forms.Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var tag = s.Primary ? " (Primary)" : "";
            MonitorCombo.Items.Add($"Monitor {i + 1}: {s.Bounds.Width}x{s.Bounds.Height}{tag}");
        }
        if (MonitorCombo.Items.Count > 0)
            MonitorCombo.SelectedIndex = Math.Clamp(_settings.TargetMonitorIndex, 0, MonitorCombo.Items.Count - 1);
    }

    private void BindSettingsToUi()
    {
        _isLoadingUi = true;
        try
        {
            UpdateModeButtonsVisual(_settings.DefaultDisplayMode);

            // Controls
            EnableXboxCheck.IsChecked = _settings.EnableXboxController;
            XboxFocusOnlyCheck.IsChecked = _settings.XboxOnlyWhenFocused;
            XboxRumbleCheck.IsChecked = _settings.XboxRumbleOnConnect;
            XboxDeadzoneSlider.Value = Math.Clamp(_settings.XboxStickDeadzonePercent, 5, 35);
            XboxDeadzoneLabel.Text = $"Analog Stick Deadzone: {(int)XboxDeadzoneSlider.Value}%";
            UpdateXboxStatusUi(_xboxController.IsControllerConnected, _xboxController.ConnectedSlot, _xboxController.IsVirtualPadActive);

            EnableMouseHelperCheck.IsChecked = _settings.EnableMouseThumbHelper;
            MouseBackBtnCheck.IsChecked = _settings.MouseXButton1AsBack;
            MouseForwardBtnCheck.IsChecked = _settings.MouseXButton2AsHome;
            RightClickCombo.SelectedIndex = (int)_settings.RightClickAction;
            ShowHudCheck.IsChecked = _settings.ShowFloatingHud;
            EnableKeymapCheck.IsChecked = _settings.EnableKeymapOverlay;

            var profile = GetActiveProfile();
            EnableWasdCheck.IsChecked = profile.EnableWasdThumbStick;
            RefreshBindingsList();

            // Engine & GPU
            SelectComboByContent(ResolutionCombo, _settings.ResolutionPreset);
            SelectComboByContent(OrientationCombo, _settings.Orientation);
            SelectComboByContent(GpuModeCombo, _settings.GpuMode);
            CpuCoresSlider.Value = Math.Clamp(_settings.CpuCores, 2, 8);
            RamSlider.Value = Math.Clamp(_settings.RamMb, 2048, 8192);
            DiskSlider.Value = Math.Clamp(_settings.DiskGb, 16, 64);
            QuickBootCheck.IsChecked = _settings.UseQuickBoot;
            SaveOnExitCheck.IsChecked = _settings.SaveSnapshotOnExit;
            UpdatePerfLabels();

            // Audio & Sound
            EnableAudioCheck.IsChecked = _settings.EnableAudio;
            AllowHostMicCheck.IsChecked = _settings.AllowHostMicrophone;
            StartMutedCheck.IsChecked = _settings.StartMuted;
            SelectComboByContent(AudioBackendCombo, _settings.AudioBackend);
            VolumeSlider.Value = Math.Clamp(_settings.DefaultMediaVolume, 0, 100);
            UpdateVolumeLabel();

            // Settings
            SdkPathBox.Text = _settings.AndroidSdkPath;
            AvdNameBox.Text = _settings.AvdName;
            DnsServerBox.Text = _settings.DnsServer;
            DnsServerPlaceholder.Visibility = string.IsNullOrEmpty(DnsServerBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            HideSideToolbarCheck.IsChecked = _settings.HideSideToolbar;
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void UpdateModeButtonsVisual(DisplayModePreference mode)
    {
        bool isFull = mode == DisplayModePreference.TrueFullscreen;
        ModeFullscreenBtn.Style = (Style)FindResource(isFull ? "AccentTintedButton" : "DarkButton");
        ModeMaximizedBtn.Style = (Style)FindResource(isFull ? "DarkButton" : "AccentTintedButton");
        ModeBadgeText.Text = isFull ? "FULL" : "MAX";
    }

    private async Task RefreshHardwareAsync()
    {
        var hw = await _hardwareService.DetectAsync(_settings.AndroidSdkPath);
        Dispatcher.Invoke(() =>
        {
            DrawerCpuText.Text = hw.CpuName;
            DrawerGpuText.Text = hw.GpuName;
            DrawerAccelText.Text = hw.WhpxReady ? "WHPX Ready" : "Check WHPX";
            DrawerAccelBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hw.WhpxReady ? "#0E2918" : "#331417"));
            DrawerAccelText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hw.WhpxReady ? "#22C55E" : "#EF4444"));

            HwCpuText.Text = $"CPU: {hw.CpuName} ({hw.LogicalProcessors} threads)";
            HwGpuText.Text = $"GPU: {hw.GpuName}";
            HwRamText.Text = $"Memory: {hw.TotalRamGb:0.0} GB RAM";
            HwAccelText.Text = $"Hypervisor: {hw.AccelStatusText}";
            HwNvidiaPinText.Text = hw.NvidiaGpuPreferenceApplied
                ? "NVIDIA High-Performance GPU Pin: ACTIVE (emulator.exe + qemu-system-x86_64.exe)"
                : "NVIDIA High-Performance GPU Pin: Not yet applied (click button to pin dGPU)";
        });

        // Automatically apply NVIDIA High-Performance GPU preference on first run if NVIDIA GPU is present
        if (hw.HasNvidiaGpu && !hw.NvidiaGpuPreferenceApplied && _sdkService.IsSdkValid(_settings.AndroidSdkPath))
        {
            var (ok, msg) = _hardwareService.ApplyHighPerformanceGpuPreference(_settings.AndroidSdkPath);
            AppendLog($"[GPU] {msg}");
            if (ok)
            {
                Dispatcher.Invoke(() =>
                    HwNvidiaPinText.Text = "NVIDIA High-Performance GPU Pin: ACTIVE (emulator.exe + qemu-system-x86_64.exe)");
            }
        }
    }

    private async Task RefreshLibraryAsync()
    {
        _allGames = await _libraryService.LoadInstalledGamesAsync(_settings);
        _settingsService.Save(_settings);
        ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        var query = SearchBox?.Text?.Trim() ?? string.Empty;
        bool favOnly = FavoritesOnlyCheck?.IsChecked == true;

        _filteredGames.Clear();
        foreach (var g in _allGames)
        {
            if (favOnly && !g.IsFavorite) continue;
            if (!string.IsNullOrWhiteSpace(query) &&
                !g.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !g.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            _filteredGames.Add(g);
        }
    }

    private async Task EnsureEngineRunningAndAttachAsync(bool forceColdBoot = false)
    {
        if (!_sdkService.AvdExists(_settings.AvdName))
        {
            var createNow = DarkDialogWindow.ShowConfirm(
                this,
                "Create Dedicated Gaming AVD?",
                $"Your dedicated gaming AVD '{_settings.AvdName}' has not been created yet.\n\nCreate it now with your configured specs ({_settings.ResolutionPreset} {_settings.Orientation}, {_settings.CpuCores} cores, {_settings.RamMb} MB RAM, {_settings.DiskGb} GB storage) and launch?",
                "Create & Launch");

            if (!createNow) return;

            var (created, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings);
            AppendLog($"[AVD] {msg}");
            RefreshAvdStatusUi();
            if (!created)
            {
                DarkDialogWindow.ShowInfo(this, "AVD Creation Failed", msg);
                return;
            }
        }

        if (_engine.State != EngineState.Running)
        {
            SetFooter(forceColdBoot ? "Cold booting Android gaming engine..." : "Starting Android gaming engine (Quick Boot)...");

            // Spawn the emulator window at the top-left of the target monitor.
            // Wait until Android finishes booting before stripping window chrome (WS_POPUP) / resizing,
            // so Qt/OpenGL surface creation and Quick Boot snapshot restore cannot deadlock mid-boot.
            var screens = System.Windows.Forms.Screen.AllScreens;
            var target = (_settings.TargetMonitorIndex >= 0 && _settings.TargetMonitorIndex < screens.Length)
                ? screens[_settings.TargetMonitorIndex]
                : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];
            _sdkService.SetEmulatorStartPosition(_settings.AvdName, target.WorkingArea.X, target.WorkingArea.Y);

            var started = await _engine.StartAsync(_settings, forceColdBoot: forceColdBoot);
            if (!started)
            {
                DarkDialogWindow.ShowInfo(this, "Engine Start Failed",
                    "Could not start the Android Emulator. Check Settings & Logs for details and verify your Android SDK path.");
                return;
            }
            await RefreshLibraryAsync();
        }

        // Re-apply after boot (Android rotation/resizes happen now) and keep the window pinned for a while.
        await _viewport.AttachAndApplyModeAsync(_settings.DefaultDisplayMode, _settings.TargetMonitorIndex, _settings.HideSideToolbar);
        _viewport.ExtendPlacementEnforcement(TimeSpan.FromSeconds(10));
        _hud.PositionOnMonitor(_settings.TargetMonitorIndex);
        _hud.UpdateBadges(_viewport.IsTrueFullscreen, _settings.EnableKeymapOverlay);
        UpdateHudVisibility();
        if (_settings.ShowFloatingHud && _hud.IsVisible)
        {
            _hud.EnsureTopmost(_viewport.EmulatorHwnd, force: true);
            _hud.ExpandTemporarily();
        }
    }

    private void Engine_StateChanged(EngineState state, string status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusPillText.Text = status;
            string dotHex = state switch
            {
                EngineState.Running => "#22C55E",
                EngineState.Booting => "#FAAD3F",
                _ => "#71717A"
            };
            StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(dotHex));

            StartEngineBtn.IsEnabled = state != EngineState.Booting;
            StartEngineBtn.Content = state == EngineState.Running ? "Engine Running" : "Start / Resume Engine";
            FocusGameBtn.Visibility = state == EngineState.Running ? Visibility.Visible : Visibility.Collapsed;
            StopEngineBtn.Visibility = state != EngineState.Stopped ? Visibility.Visible : Visibility.Collapsed;

            if (state == EngineState.Stopped)
            {
                _viewport.Reset();
                _hud.DetachOwner();
                if (_hud.IsVisible) _hud.Hide();
            }
        });
    }

    private void Engine_LogReceived(string line) => AppendLog(line);

    private void AppendLog(string line)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (LogTextBox.Text.Length > 28000)
                LogTextBox.Text = LogTextBox.Text[^18000..];
            LogTextBox.AppendText(line + Environment.NewLine);
            LogTextBox.ScrollToEnd();
        });
    }

    private void SetFooter(string text)
        => Dispatcher.BeginInvoke(() => FooterStatusText.Text = text);

    private void UpdateHudVisibility(bool forceTopmost = false)
    {
        if (!_settings.ShowFloatingHud || _engine.State != EngineState.Running)
        {
            if (_hud.IsVisible) _hud.Hide();
            return;
        }

        // Always keep the HUD visible and topmost whenever the engine is running.
        bool justShown = false;
        if (!_hud.IsVisible)
        {
            _hud.Show();
            _hud.PositionOnMonitor(_settings.TargetMonitorIndex);
            _hud.UpdateBadges(_viewport.IsTrueFullscreen, _settings.EnableKeymapOverlay);
            justShown = true;
        }

        _hud.EnsureTopmost(_viewport.EmulatorHwnd, force: justShown || forceTopmost);
    }

    private void ToggleKeymapOverlay()
    {
        _settings.EnableKeymapOverlay = !_settings.EnableKeymapOverlay;
        EnableKeymapCheck.IsChecked = _settings.EnableKeymapOverlay;
        _settingsService.Save(_settings);
        _hud.UpdateBadges(_viewport.IsTrueFullscreen, _settings.EnableKeymapOverlay);
        SetFooter(_settings.EnableKeymapOverlay ? "Two-Thumb Keymap Overlay ENABLED (F9)" : "Two-Thumb Keymap Overlay DISABLED (F9)");
    }

    // --- Navigation ---
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (ViewLibrary == null) return;
        ViewLibrary.Visibility = NavLibrary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewControls.Visibility = NavControls.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewEngine.Visibility = NavEngine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Library Actions ---
    private void SetModeFullscreen_Click(object sender, RoutedEventArgs e)
    {
        _settings.DefaultDisplayMode = DisplayModePreference.TrueFullscreen;
        _settingsService.Save(_settings);
        UpdateModeButtonsVisual(_settings.DefaultDisplayMode);
        if (_engine.State == EngineState.Running)
            _viewport.ApplyDisplayMode(DisplayModePreference.TrueFullscreen, _settings.TargetMonitorIndex);
    }

    private void SetModeMaximized_Click(object sender, RoutedEventArgs e)
    {
        _settings.DefaultDisplayMode = DisplayModePreference.MaximizedWindow;
        _settingsService.Save(_settings);
        UpdateModeButtonsVisual(_settings.DefaultDisplayMode);
        if (_engine.State == EngineState.Running)
            _viewport.ApplyDisplayMode(DisplayModePreference.MaximizedWindow, _settings.TargetMonitorIndex);
    }

    private async void StartEngine_Click(object sender, RoutedEventArgs e)
        => await EnsureEngineRunningAndAttachAsync(false);

    private void FocusGame_Click(object sender, RoutedEventArgs e)
    {
        _viewport.ApplyDisplayMode(_settings.DefaultDisplayMode, _settings.TargetMonitorIndex);
        _viewport.FocusEmulator();
    }

    private async void OpenPlayStore_Click(object sender, RoutedEventArgs e)
    {
        await EnsureEngineRunningAndAttachAsync(false);
        if (_engine.State == EngineState.Running)
        {
            await _engine.LaunchPackageAsync("com.android.vending");
            _viewport.FocusEmulator();
        }
    }

    private async void PlayGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameEntry entry }) return;
        await EnsureEngineRunningAndAttachAsync(false);
        if (_engine.State == EngineState.Running)
        {
            var (ok, msg) = await _engine.LaunchPackageAsync(entry.PackageName);
            SetFooter(ok ? $"Playing {entry.DisplayName} (F11: Fullscreen ↔ Maximized)" : $"Launch error: {msg}");
            _viewport.FocusEmulator();
        }
    }

    private async void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameEntry entry } || entry.IsSystemApp) return;

        bool engineRunning = _engine.State == EngineState.Running;
        string prompt = engineRunning
            ? $"Uninstall '{entry.DisplayName}' ({entry.PackageName}) from Android and remove it from your library?"
            : $"Remove '{entry.DisplayName}' ({entry.PackageName}) from the launcher list?\n\nNote: The engine is currently stopped, so this only removes it from the list. Start the engine first if you also want to uninstall the app from Android.";

        if (!DarkDialogWindow.ShowConfirm(this, engineRunning ? "Uninstall Game?" : "Remove Game?", prompt, engineRunning ? "Uninstall" : "Remove"))
            return;

        if (engineRunning)
        {
            SetFooter($"Uninstalling {entry.DisplayName}...");
            var (ok, msg) = await _engine.UninstallPackageAsync(entry.PackageName);
            if (!ok)
            {
                SetFooter($"Uninstall failed: {msg}");
                DarkDialogWindow.ShowInfo(this, "Uninstall Failed", msg);
                return;
            }
        }

        _settings.CustomGamePackages.RemoveAll(p => p.Equals(entry.PackageName, StringComparison.OrdinalIgnoreCase));
        _settings.FavoritePackages.RemoveAll(p => p.Equals(entry.PackageName, StringComparison.OrdinalIgnoreCase));
        _settingsService.Save(_settings);

        await RefreshLibraryAsync();
        SetFooter(engineRunning ? $"Uninstalled {entry.DisplayName}." : $"Removed {entry.DisplayName} from library.");
    }

    private async void StopEngine_Click(object sender, RoutedEventArgs e)
    {
        SetFooter("Stopping engine and saving Quick Boot state...");
        await _engine.StopAsync(_settings.SaveSnapshotOnExit);
        SetFooter("Engine stopped.");
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Android APK to Install",
            Filter = "Android Package (*.apk)|*.apk|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            await InstallApkFileAsync(dlg.FileName);
        }
    }

    private async Task InstallApkFileAsync(string apkPath)
    {
        if (_engine.State != EngineState.Running)
        {
            await EnsureEngineRunningAndAttachAsync(false);
            if (_engine.State != EngineState.Running) return;
        }

        SetFooter($"Installing {Path.GetFileName(apkPath)}...");
        var (ok, msg) = await _engine.InstallApkAsync(apkPath);
        SetFooter(msg);
        if (ok) await RefreshLibraryAsync();
        else DarkDialogWindow.ShowInfo(this, "APK Install Failed", msg);
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameEntry entry }) return;
        entry.IsFavorite = !entry.IsFavorite;
        if (entry.IsFavorite)
        {
            if (!_settings.FavoritePackages.Contains(entry.PackageName))
                _settings.FavoritePackages.Add(entry.PackageName);
        }
        else
        {
            _settings.FavoritePackages.RemoveAll(p => p.Equals(entry.PackageName, StringComparison.OrdinalIgnoreCase));
        }
        _settingsService.Save(_settings);
        ApplyLibraryFilter();
    }

    private async void RefreshLibrary_Click(object sender, RoutedEventArgs e)
    {
        await RefreshLibraryAsync();
        SetFooter($"Library refreshed ({_allGames.Count} apps/games).");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchPlaceholder != null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyLibraryFilter();
    }
    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyLibraryFilter();

    // --- Drag & Drop APK ---
    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
            if (files.Any(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)))
            {
                e.Effects = System.Windows.DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        e.Effects = System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(System.Windows.DataFormats.FileDrop);
        foreach (var apk in files.Where(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)))
        {
            await InstallApkFileAsync(apk);
        }
    }

    // --- Controls & Keymap ---
    private KeymapProfile GetActiveProfile()
    {
        var p = _settings.KeymapProfiles.FirstOrDefault(x =>
            x.Name.Equals(_settings.ActiveKeymapProfile, StringComparison.OrdinalIgnoreCase))
            ?? _settings.KeymapProfiles.FirstOrDefault();
        if (p == null)
        {
            p = new KeymapProfile();
            _settings.KeymapProfiles.Add(p);
        }
        return p;
    }

    private void RefreshBindingsList()
    {
        BindingsList.ItemsSource = null;
        BindingsList.ItemsSource = GetActiveProfile().Bindings;
    }

    private void SaveControls_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableMouseThumbHelper = EnableMouseHelperCheck.IsChecked == true;
        _settings.MouseXButton1AsBack = MouseBackBtnCheck.IsChecked == true;
        _settings.MouseXButton2AsHome = MouseForwardBtnCheck.IsChecked == true;
        _settings.RightClickAction = (RightClickMode)Math.Max(0, RightClickCombo.SelectedIndex);
        _settings.ShowFloatingHud = ShowHudCheck.IsChecked == true;
        _settings.EnableKeymapOverlay = EnableKeymapCheck.IsChecked == true;
        GetActiveProfile().EnableWasdThumbStick = EnableWasdCheck.IsChecked == true;
        _settingsService.Save(_settings);
        _hud.UpdateBadges(_viewport.IsTrueFullscreen, _settings.EnableKeymapOverlay);
        SetFooter("Mouse-as-Thumbs & control preferences saved.");
    }

    private void XboxDeadzoneSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoadingUi && XboxDeadzoneLabel != null)
            XboxDeadzoneLabel.Text = $"Analog Stick Deadzone: {(int)XboxDeadzoneSlider.Value}%";
    }

    private void SaveXboxSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableXboxController = EnableXboxCheck.IsChecked == true;
        _settings.XboxOnlyWhenFocused = XboxFocusOnlyCheck.IsChecked == true;
        _settings.XboxRumbleOnConnect = XboxRumbleCheck.IsChecked == true;
        _settings.XboxStickDeadzonePercent = (int)XboxDeadzoneSlider.Value;
        _settingsService.Save(_settings);
        _hud.UpdateGamepadBadge(_settings.EnableXboxController, _xboxController.IsControllerConnected);
        SetFooter("Xbox Controller settings saved.");
    }

    private void ReconnectXboxPad_Click(object sender, RoutedEventArgs e)
    {
        _xboxController.ReconnectVirtualPad();
        SetFooter("Reconnecting virtual Xbox controller in Android...");
    }

    private async void TestXboxRumble_Click(object sender, RoutedEventArgs e)
    {
        bool ok = await _xboxController.TestRumbleAsync();
        SetFooter(ok ? "Sent rumble pulse to Xbox controller." : "No Xbox controller detected on Windows (turn it on or plug it in).");
    }

    private void UpdateXboxStatusUi(bool connected, int slot, bool padActive)
    {
        _hud.UpdateGamepadBadge(_settings.EnableXboxController, connected);
        if (XboxStatusText == null || XboxStatusBadge == null) return;

        string text, bgHex, fgHex;
        if (connected && padActive)
        {
            text = $"Player {slot + 1} Connected — Active in Android";
            bgHex = "#0E2918"; fgHex = "#22C55E";
        }
        else if (connected)
        {
            text = $"Player {slot + 1} Connected (Waiting for Engine)";
            bgHex = "#2B1B0E"; fgHex = "#FAAD3F";
        }
        else
        {
            text = "No Xbox Controller Detected";
            bgHex = "#222227"; fgHex = "#A1A1AA";
        }

        XboxStatusText.Text = text;
        XboxStatusBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(bgHex));
        XboxStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fgHex));
    }

    private void AddBinding_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new KeymapEditorDialog { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            GetActiveProfile().Bindings.Add(dlg.ResultBinding);
            _settingsService.Save(_settings);
            RefreshBindingsList();
        }
    }

    private void EditBinding_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: KeyBindingEntry entry }) return;
        var dlg = new KeymapEditorDialog(entry) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            entry.KeyName = dlg.ResultBinding.KeyName;
            entry.Label = dlg.ResultBinding.Label;
            entry.ActionType = dlg.ResultBinding.ActionType;
            entry.NormX = dlg.ResultBinding.NormX;
            entry.NormY = dlg.ResultBinding.NormY;
            _settingsService.Save(_settings);
            RefreshBindingsList();
        }
    }

    private void RemoveBinding_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: KeyBindingEntry entry }) return;
        GetActiveProfile().Bindings.Remove(entry);
        _settingsService.Save(_settings);
        RefreshBindingsList();
    }

    // --- Engine & GPU ---
    private void PerfSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoadingUi) UpdatePerfLabels();
    }

    private void UpdatePerfLabels()
    {
        if (CpuCoresLabel != null) CpuCoresLabel.Text = $"CPU Cores: {(int)CpuCoresSlider.Value}";
        if (RamLabel != null) RamLabel.Text = $"RAM Allocation: {(int)RamSlider.Value} MB";
        if (DiskLabel != null) DiskLabel.Text = $"Game Storage Partition: {(int)DiskSlider.Value} GB";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoadingUi) UpdateVolumeLabel();
    }

    private void UpdateVolumeLabel()
    {
        if (VolumeLabel != null) VolumeLabel.Text = $"Game Media Volume: {(int)VolumeSlider.Value}%";
    }

    private async void SaveAudioSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnableAudio = EnableAudioCheck.IsChecked == true;
        _settings.AllowHostMicrophone = AllowHostMicCheck.IsChecked == true;
        _settings.StartMuted = StartMutedCheck.IsChecked == true;
        _settings.AudioBackend = GetComboContent(AudioBackendCombo, "auto");
        _settings.DefaultMediaVolume = (int)VolumeSlider.Value;
        _settingsService.Save(_settings);

        if (_sdkService.AvdExists(_settings.AvdName))
        {
            var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings);
            AppendLog($"[AUDIO] {msg}");
        }

        if (_engine.State == EngineState.Running && _settings.EnableAudio)
        {
            await _engine.SetMediaVolumePercentAsync(_settings.StartMuted ? 0 : _settings.DefaultMediaVolume);
        }

        SetFooter("Audio & sound settings saved (backend/enable changes take effect on next engine start).");
    }

    private async void ApplyVolumeNow_Click(object sender, RoutedEventArgs e)
    {
        _settings.DefaultMediaVolume = (int)VolumeSlider.Value;
        _settingsService.Save(_settings);
        if (_engine.State != EngineState.Running)
        {
            SetFooter($"Default game volume saved ({_settings.DefaultMediaVolume}%). Start engine to apply.");
            return;
        }
        var ok = await _engine.SetMediaVolumePercentAsync(_settings.DefaultMediaVolume);
        SetFooter(ok ? $"Applied Android media volume: {_settings.DefaultMediaVolume}%" : "Failed to apply media volume.");
    }

    private async void ToggleMute_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.State != EngineState.Running)
        {
            SetFooter("Start the engine before muting/unmuting.");
            return;
        }
        await _engine.ToggleMuteAsync(_settings.DefaultMediaVolume);
        SetFooter(_engine.IsMuted ? "Emulator sound muted." : $"Emulator sound unmuted ({_settings.DefaultMediaVolume}%).");
    }

    private async void ApplyNvidiaPin_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = _hardwareService.ApplyHighPerformanceGpuPreference(_settings.AndroidSdkPath);
        AppendLog($"[GPU] {msg}");
        SetFooter(msg);
        await RefreshHardwareAsync();
        DarkDialogWindow.ShowInfo(this, ok ? "NVIDIA GPU Pinned" : "GPU Pin Failed", msg);
    }

    private async void RefreshHardware_Click(object sender, RoutedEventArgs e)
    {
        await RefreshHardwareAsync();
        SetFooter("Hardware diagnostics refreshed.");
    }

    private void GoToAvdSpecs_Click(object sender, RoutedEventArgs e)
    {
        NavEngine.IsChecked = true;
    }

    private void CreateOrUpdateAvd_Click(object sender, RoutedEventArgs e)
    {
        bool existedBefore = _sdkService.AvdExists(_settings.AvdName);
        _settings.ResolutionPreset = GetComboContent(ResolutionCombo, "1920x1080");
        _settings.Orientation = GetComboContent(OrientationCombo, "landscape");
        _settings.GpuMode = GetComboContent(GpuModeCombo, "host");
        _settings.CpuCores = (int)CpuCoresSlider.Value;
        _settings.RamMb = (int)RamSlider.Value;
        _settings.DiskGb = (int)DiskSlider.Value;
        _settings.UseQuickBoot = QuickBootCheck.IsChecked == true;
        _settings.SaveSnapshotOnExit = SaveOnExitCheck.IsChecked == true;
        _settingsService.Save(_settings);

        var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings);
        AppendLog($"[AVD] {msg}");
        SetFooter(msg);
        RefreshAvdStatusUi();

        var title = ok ? (existedBefore ? "Gaming AVD Updated" : "Dedicated Gaming AVD Created") : "AVD Error";
        DarkDialogWindow.ShowInfo(this, title,
            ok ? $"{msg}\n\nLocation: {_sdkService.GetAvdDirectoryPath(_settings.AvdName)}" : msg);
    }

    private async void DeleteAvd_Click(object sender, RoutedEventArgs e)
    {
        if (!DarkDialogWindow.ShowConfirm(this, "Delete Gaming AVD?",
                $"Are you sure you want to delete '{_settings.AvdName}' and all games/data stored inside it?\n\nYou can recreate it anytime with the Create Gaming AVD button.",
                "Delete AVD"))
            return;

        if (_engine.State != EngineState.Stopped)
            await _engine.StopAsync(saveSnapshot: false);

        var (ok, msg) = _sdkService.DeleteAvd(_settings.AvdName);
        AppendLog($"[AVD] {msg}");
        SetFooter(msg);
        RefreshAvdStatusUi();
        if (!ok) DarkDialogWindow.ShowInfo(this, "Delete Failed", msg);
    }

    private void OpenAvdFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _sdkService.GetAvdDirectoryPath(_settings.AvdName);
        if (Directory.Exists(dir))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
    }

    private async void SaveSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = await _engine.SaveQuickSnapshotAsync();
        SetFooter(msg);
        if (!ok) DarkDialogWindow.ShowInfo(this, "Snapshot", msg);
    }

    private async void ColdBoot_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.State == EngineState.Running)
            await _engine.StopAsync(saveSnapshot: false);
        await EnsureEngineRunningAndAttachAsync(forceColdBoot: true);
    }

    // --- Settings & Logs ---
    private void BrowseSdk_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select Android SDK Directory (contains emulator\\ and platform-tools\\)",
            SelectedPath = SdkPathBox.Text
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SdkPathBox.Text = dlg.SelectedPath;
        }
    }

    private void DnsServerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DnsServerPlaceholder != null)
            DnsServerPlaceholder.Visibility = string.IsNullOrEmpty(DnsServerBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveGeneralSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.AndroidSdkPath = SdkPathBox.Text.Trim();
        _settings.AvdName = string.IsNullOrWhiteSpace(AvdNameBox.Text) ? "xEmulator_Gaming" : AvdNameBox.Text.Trim();
        _settings.TargetMonitorIndex = Math.Max(0, MonitorCombo.SelectedIndex);
        _settings.DnsServer = EmulatorEngineService.NormalizeDnsServers(DnsServerBox.Text);
        DnsServerBox.Text = _settings.DnsServer;
        _settings.HideSideToolbar = HideSideToolbarCheck.IsChecked == true;
        _settingsService.Save(_settings);
        RefreshAvdStatusUi();
        await RefreshHardwareAsync();
        SetFooter("Settings saved.");
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();

    private static void SelectComboByContent(System.Windows.Controls.ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetComboContent(System.Windows.Controls.ComboBox combo, string fallback)
        => (combo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? fallback;
}
