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
    private readonly SdkSetupService _setupService;
    private readonly EmulatorEngineService _engine;
    private readonly GameLibraryService _libraryService;
    private readonly ViewportControllerService _viewport = new();
    private readonly MouseThumbHookService _inputHook;
    private readonly XboxControllerService _xboxController;
    private readonly FloatingHudWindow _hud = new();
    private readonly DispatcherTimer _hudVisibilityTimer;
    private readonly DispatcherTimer _hudPostFocusTimer;

    private AppSettings _settings = new();
    private HardwareInfo _lastHw = new();
    private SdkSetupStatus? _lastSetupStatus;
    private CancellationTokenSource? _setupCts;
    private bool _isSetupRunning;
    private List<GameEntry> _allGames = new();
    private readonly ObservableCollection<GameEntry> _filteredGames = new();
    private bool _isLoadingUi;
    private bool _windowReadyForPersistence;

    public MainWindow()
    {
        InitializeComponent();
        _setupService = new SdkSetupService(_sdkService, _hardwareService);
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

        // Update local SDK setup status immediately
        _lastSetupStatus = _setupService.InspectLocal(_settings, _lastHw.WhpxReady);
        RenderSetupStatusUi(_lastSetupStatus);

        if (_lastSetupStatus.MissingRequiredComponents && _settings.AutoSetupOnStartup)
        {
            AppendLog("[SETUP] Missing Android SDK components detected — starting automatic out-of-the-box setup...");
            _ = RunSdkSetupAsync(missingOnly: true, includeSystemImage: true, silentIfUpToDate: true);
        }
        else
        {
            _ = CheckSdkUpdatesSilentlyAsync();
        }

        if (_sdkService.IsSdkValid(_settings.AndroidSdkPath))
        {
            if (await _engine.DetectAlreadyRunningAsync(_settings.AndroidSdkPath, _settings.ProcessPriority))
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

        var avdSysImg = exists ? _sdkService.GetAvdSystemImagePath(_settings.AvdName) : null;
        if (!string.IsNullOrWhiteSpace(avdSysImg) && avdSysImg.Contains("ps16k", StringComparison.OrdinalIgnoreCase))
        {
            AvdImageNoteText.Text = $"Note: This AVD currently uses a 16KB page-size image ({avdSysImg.TrimEnd('\\', '/')}). Standard 4KB Play Store images offer broader game compatibility.";
            AvdImageNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            AvdImageNoteText.Visibility = Visibility.Collapsed;
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _setupCts?.Cancel();
        _setupCts?.Dispose();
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
            SelectComboByContent(PerfProfileCombo, _settings.PerformanceProfile.ToString());
            SelectComboByContent(VsyncRateCombo, _settings.VsyncRate);
            SelectComboByContent(ProcessPriorityCombo, _settings.ProcessPriority);
            SelectComboByContent(ResolutionCombo, _settings.ResolutionPreset);
            SelectComboByContent(OrientationCombo, _settings.Orientation);
            SelectComboByContent(GpuModeCombo, _settings.GpuMode);
            CpuCoresSlider.Value = Math.Clamp(_settings.CpuCores, 2, 12);
            RamSlider.Value = Math.Clamp(_settings.RamMb, 2048, 12288);
            DiskSlider.Value = Math.Clamp(_settings.DiskGb, 16, 128);
            HighSpeedGlCheck.IsChecked = _settings.HighSpeedGlPipeline;
            CudaDecodeCheck.IsChecked = _settings.EnableCudaVideoDecoder;
            Vulkan14Check.IsChecked = _settings.EnableVulkan14;
            DisableAnimCheck.IsChecked = _settings.DisableAndroidAnimations;
            FixedPerfModeCheck.IsChecked = _settings.EnableFixedPerformanceMode;
            QuickBootCheck.IsChecked = _settings.UseQuickBoot;
            SaveOnExitCheck.IsChecked = _settings.SaveSnapshotOnExit;
            UpdatePerfLabels();

            // Audio & Sound
            EnableAudioCheck.IsChecked = _settings.EnableAudio;
            LegacyHdaAudioCheck.IsChecked = _settings.UseLegacyHdaAudio;
            DisableUiSoundsCheck.IsChecked = _settings.DisableAndroidUiSounds;
            AllowHostMicCheck.IsChecked = _settings.AllowHostMicrophone;
            StartMutedCheck.IsChecked = _settings.StartMuted;
            SelectComboByContent(AudioBackendCombo, _settings.AudioBackend);
            VolumeSlider.Value = Math.Clamp(_settings.DefaultMediaVolume, 0, 100);
            UpdateVolumeLabel();

            // Settings & Auto-Setup
            AutoSetupOnStartupCheck.IsChecked = _settings.AutoSetupOnStartup;
            PreferStandard4KbCheck.IsChecked = _settings.PreferStandard4KbImage;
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
        var hw = await _hardwareService.DetectAsync(_settings.AndroidSdkPath, _settings.TargetMonitorIndex);
        _lastHw = hw;

        bool pinApplied = hw.NvidiaGpuPreferenceApplied;
        // Automatically apply High-Performance GPU preference whenever SDK is valid and dGPU/multi-GPU is present
        if ((hw.HasNvidiaGpu || hw.GpuCount > 1) && !pinApplied && _sdkService.IsSdkValid(_settings.AndroidSdkPath))
        {
            var (ok, msg) = _hardwareService.ApplyHighPerformanceGpuPreference(_settings.AndroidSdkPath);
            AppendLog($"[GPU] {msg}");
            if (ok)
            {
                pinApplied = true;
                hw.NvidiaGpuPreferenceApplied = true;
            }
        }

        Dispatcher.Invoke(() =>
        {
            DrawerCpuText.Text = hw.CpuName;
            DrawerGpuText.Text = hw.GpuName;
            DrawerAccelText.Text = hw.WhpxReady ? "WHPX Ready" : "Check WHPX";
            DrawerAccelBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hw.WhpxReady ? "#0E2918" : "#331417"));
            DrawerAccelText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hw.WhpxReady ? "#22C55E" : "#EF4444"));

            HwCpuText.Text = $"CPU: {hw.CpuName} ({hw.PhysicalCores} physical cores / {hw.LogicalProcessors} threads • recommended: {hw.RecommendedCpuCores} vCPUs)";
            HwGpuText.Text = $"GPU: {hw.GpuName}{(hw.GpuCount == 1 ? " (single GPU)" : "")}";
            HwDisplayText.Text = $"Target Display: {hw.MonitorWidth}×{hw.MonitorHeight} @ {hw.MonitorRefreshRateHz} Hz";
            HwRamText.Text = $"Memory: {hw.TotalRamGb:0.0} GB RAM (recommended allocation: {hw.RecommendedRamMb} MB)";
            HwAccelText.Text = $"Hypervisor: {hw.AccelStatusText}";
            HwAccelText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hw.WhpxReady ? "#22C55E" : "#FAAD3F"));
            HwAudioDeviceText.Text = $"Windows Output: {hw.DefaultAudioDevice}";

            EnableWhpxEngineBtn.Visibility = (!hw.WhpxReady && _sdkService.IsSdkValid(_settings.AndroidSdkPath)) ? Visibility.Visible : Visibility.Collapsed;

            UpdateGpuPinUi(pinApplied, hw);
            UpdatePerfLabels();

            if (_lastSetupStatus != null)
            {
                _lastSetupStatus.WhpxReady = hw.WhpxReady;
                RenderSetupStatusUi(_lastSetupStatus);
            }
        });
    }

    private void UpdateGpuPinUi(bool applied, HardwareInfo hw)
    {
        if (applied)
        {
            HwNvidiaPinText.Text = "High-Performance GPU Pin: ACTIVE (auto-applied to emulator.exe + qemu-system-x86_64.exe)";
            HwNvidiaPinText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22C55E"));
            PinGpuBtn.Content = "GPU Pinned ✓";
            PinGpuBtn.Style = (Style)FindResource("DarkButton");
            PinGpuBtn.IsEnabled = true;
        }
        else if (!_sdkService.IsSdkValid(_settings.AndroidSdkPath))
        {
            HwNvidiaPinText.Text = "High-Performance GPU Pin: Waiting for Android SDK install (auto-applies automatically)";
            HwNvidiaPinText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A1A1AA"));
            PinGpuBtn.Content = "Pin High-Perf GPU";
            PinGpuBtn.Style = (Style)FindResource("DarkButton");
            PinGpuBtn.IsEnabled = false;
        }
        else
        {
            HwNvidiaPinText.Text = "High-Performance GPU Pin: Not yet applied";
            HwNvidiaPinText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FAAD3F"));
            PinGpuBtn.Content = "Pin High-Perf GPU";
            PinGpuBtn.Style = (Style)FindResource("PrimaryButton");
            PinGpuBtn.IsEnabled = true;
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
        if (!_sdkService.IsSdkValid(_settings.AndroidSdkPath) ||
            _sdkService.FindBestGamingSystemImageInfo(_settings.AndroidSdkPath, _settings.PreferStandard4KbImage) == null)
        {
            if (_isSetupRunning)
            {
                SetFooter("Out-of-the-box setup is currently installing SDK components. Please wait for it to finish.");
                return;
            }

            var runSetup = DarkDialogWindow.ShowConfirm(
                this,
                "Install Required Android Components?",
                "The Android Emulator or Play Store system image is not installed yet.\n\nDownload and install them automatically now?",
                "Install Now");
            if (!runSetup) return;

            await RunSdkSetupAsync(missingOnly: true, includeSystemImage: true, silentIfUpToDate: false);
            if (!_sdkService.IsSdkValid(_settings.AndroidSdkPath)) return;
        }

        if (!_sdkService.AvdExists(_settings.AvdName))
        {
            var (created, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz);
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

            var screens = System.Windows.Forms.Screen.AllScreens;
            var target = (_settings.TargetMonitorIndex >= 0 && _settings.TargetMonitorIndex < screens.Length)
                ? screens[_settings.TargetMonitorIndex]
                : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];
            _sdkService.SetEmulatorStartPosition(_settings.AvdName, target.WorkingArea.X, target.WorkingArea.Y);

            var started = await _engine.StartAsync(_settings, _lastHw, forceColdBoot: forceColdBoot);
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

    private void PerfProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || PerfProfileCombo == null) return;
        var profile = GetComboContent(PerfProfileCombo, "UltraGaming");
        if (profile.Equals("UltraGaming", StringComparison.OrdinalIgnoreCase))
        {
            HighSpeedGlCheck.IsChecked = true;
            CudaDecodeCheck.IsChecked = true;
            Vulkan14Check.IsChecked = true;
            DisableAnimCheck.IsChecked = true;
            FixedPerfModeCheck.IsChecked = true;
            SelectComboByContent(ProcessPriorityCombo, "High");
            SelectComboByContent(GpuModeCombo, "host");
        }
        else if (profile.Equals("Balanced", StringComparison.OrdinalIgnoreCase))
        {
            HighSpeedGlCheck.IsChecked = true;
            CudaDecodeCheck.IsChecked = true;
            Vulkan14Check.IsChecked = false;
            DisableAnimCheck.IsChecked = true;
            FixedPerfModeCheck.IsChecked = false;
            SelectComboByContent(ProcessPriorityCombo, "AboveNormal");
            SelectComboByContent(GpuModeCombo, "host");
        }
        else
        {
            HighSpeedGlCheck.IsChecked = false;
            CudaDecodeCheck.IsChecked = false;
            Vulkan14Check.IsChecked = false;
            DisableAnimCheck.IsChecked = false;
            FixedPerfModeCheck.IsChecked = false;
            SelectComboByContent(ProcessPriorityCombo, "Normal");
            SelectComboByContent(GpuModeCombo, "auto");
        }
    }

    private void UpdatePerfLabels()
    {
        int cores = (int)(CpuCoresSlider?.Value ?? 4);
        int ram = (int)(RamSlider?.Value ?? 4096);
        int disk = (int)(DiskSlider?.Value ?? 32);

        if (CpuCoresLabel != null)
            CpuCoresLabel.Text = _lastHw.PhysicalCores > 0
                ? $"CPU Cores: {cores} (host has {_lastHw.PhysicalCores} physical cores • recommended: {_lastHw.RecommendedCpuCores})"
                : $"CPU Cores: {cores}";

        if (CpuOvercommitNote != null)
        {
            if (_lastHw.PhysicalCores >= 2 && cores > _lastHw.PhysicalCores)
            {
                CpuOvercommitNote.Text = $"Will be capped to {_lastHw.PhysicalCores} physical cores at launch to avoid WHPX stalls & audio clipping.";
                CpuOvercommitNote.Visibility = Visibility.Visible;
            }
            else
            {
                CpuOvercommitNote.Visibility = Visibility.Collapsed;
            }
        }

        if (RamLabel != null) RamLabel.Text = $"RAM Allocation: {ram} MB";
        if (DiskLabel != null) DiskLabel.Text = $"Game Storage Partition: {disk} GB";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isLoadingUi) UpdateVolumeLabel();
    }

    private void UpdateVolumeLabel()
    {
        if (VolumeLabel != null) VolumeLabel.Text = $"Game Media Volume: {(int)VolumeSlider.Value}%";
    }

    private void ReadPerfSettingsFromUi()
    {
        var profileName = GetComboContent(PerfProfileCombo, "UltraGaming");
        _settings.PerformanceProfile = Enum.TryParse<PerformanceProfile>(profileName, true, out var prof)
            ? prof
            : PerformanceProfile.UltraGaming;
        _settings.VsyncRate = GetComboContent(VsyncRateCombo, "auto");
        _settings.ProcessPriority = GetComboContent(ProcessPriorityCombo, "High");
        _settings.ResolutionPreset = GetComboContent(ResolutionCombo, "1920x1080");
        _settings.Orientation = GetComboContent(OrientationCombo, "landscape");
        _settings.GpuMode = GetComboContent(GpuModeCombo, "host");
        _settings.CpuCores = (int)CpuCoresSlider.Value;
        _settings.RamMb = (int)RamSlider.Value;
        _settings.DiskGb = (int)DiskSlider.Value;
        _settings.HighSpeedGlPipeline = HighSpeedGlCheck.IsChecked == true;
        _settings.EnableCudaVideoDecoder = CudaDecodeCheck.IsChecked == true;
        _settings.EnableVulkan14 = Vulkan14Check.IsChecked == true;
        _settings.DisableAndroidAnimations = DisableAnimCheck.IsChecked == true;
        _settings.EnableFixedPerformanceMode = FixedPerfModeCheck.IsChecked == true;
        _settings.UseQuickBoot = QuickBootCheck.IsChecked == true;
        _settings.SaveSnapshotOnExit = SaveOnExitCheck.IsChecked == true;
    }

    private void ReadAudioSettingsFromUi()
    {
        _settings.EnableAudio = EnableAudioCheck.IsChecked == true;
        _settings.UseLegacyHdaAudio = LegacyHdaAudioCheck.IsChecked == true;
        _settings.DisableAndroidUiSounds = DisableUiSoundsCheck.IsChecked == true;
        _settings.AllowHostMicrophone = AllowHostMicCheck.IsChecked == true;
        _settings.StartMuted = StartMutedCheck.IsChecked == true;
        _settings.AudioBackend = GetComboContent(AudioBackendCombo, "winaudio");
        _settings.DefaultMediaVolume = (int)VolumeSlider.Value;
    }

    private async void ApplyRecommendedTuning_Click(object sender, RoutedEventArgs e)
    {
        _isLoadingUi = true;
        try
        {
            SelectComboByContent(PerfProfileCombo, "UltraGaming");
            SelectComboByContent(VsyncRateCombo, "auto");
            SelectComboByContent(ProcessPriorityCombo, "High");
            SelectComboByContent(GpuModeCombo, "host");
            CpuCoresSlider.Value = Math.Clamp(_lastHw.RecommendedCpuCores, 2, 12);
            RamSlider.Value = Math.Clamp(_lastHw.RecommendedRamMb, 2048, 12288);
            HighSpeedGlCheck.IsChecked = true;
            CudaDecodeCheck.IsChecked = true;
            Vulkan14Check.IsChecked = true;
            DisableAnimCheck.IsChecked = true;
            FixedPerfModeCheck.IsChecked = true;
            QuickBootCheck.IsChecked = true;
            SaveOnExitCheck.IsChecked = true;
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdatePerfLabels();
        ReadPerfSettingsFromUi();
        _settingsService.Save(_settings);

        if (_sdkService.AvdExists(_settings.AvdName))
        {
            var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz);
            AppendLog($"[AVD] {msg}");
            RefreshAvdStatusUi();
        }

        if (_engine.State == EngineState.Running)
        {
            _engine.ApplyQemuProcessPriority(_settings.ProcessPriority);
            await _engine.ApplyAndroidRuntimeTuningAsync(_settings, EmulatorEngineService.NormalizeDnsServers(_settings.DnsServer));
        }

        SetFooter($"Applied recommended UltraGaming tuning ({_settings.CpuCores} vCPUs, {_settings.RamMb} MB RAM, {_settings.ProcessPriority} priority). Restart engine to apply AVD/GL changes.");
    }

    private async void ApplyAntiClippingPreset_Click(object sender, RoutedEventArgs e)
    {
        _isLoadingUi = true;
        try
        {
            EnableAudioCheck.IsChecked = true;
            DisableUiSoundsCheck.IsChecked = true;
            AllowHostMicCheck.IsChecked = false;
            StartMutedCheck.IsChecked = false;
            SelectComboByContent(AudioBackendCombo, "winaudio");
            VolumeSlider.Value = 70;
        }
        finally
        {
            _isLoadingUi = false;
        }

        UpdateVolumeLabel();
        ReadAudioSettingsFromUi();
        _settingsService.Save(_settings);

        if (_sdkService.AvdExists(_settings.AvdName))
        {
            var (_, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz);
            AppendLog($"[AUDIO] {msg}");
        }

        if (_engine.State == EngineState.Running)
        {
            await _engine.ApplyAndroidRuntimeTuningAsync(_settings);
            await _engine.SetMediaVolumePercentAsync(_settings.DefaultMediaVolume);
        }

        SetFooter("Applied anti-clipping audio preset (winaudio, 70% headroom, UI sounds off, mic capture off). Restart engine to apply backend change.");
    }

    private void OpenSoundPanel_Click(object sender, RoutedEventArgs e)
    {
        HardwareService.OpenSoundControlPanel();
        SetFooter("Opened Windows Sound Control Panel. Set Default Format to 24-bit / 48000 Hz and disable Enhancements if clipping.");
    }

    private async void SaveAudioSettings_Click(object sender, RoutedEventArgs e)
    {
        ReadAudioSettingsFromUi();
        _settingsService.Save(_settings);

        if (_sdkService.AvdExists(_settings.AvdName))
        {
            var (_, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz);
            AppendLog($"[AUDIO] {msg}");
        }

        if (_engine.State == EngineState.Running && _settings.EnableAudio)
        {
            await _engine.ApplyAndroidRuntimeTuningAsync(_settings);
            await _engine.SetMediaVolumePercentAsync(_settings.StartMuted ? 0 : _settings.DefaultMediaVolume);
        }

        SetFooter("Audio & sound settings saved (backend / HDA / enable changes take effect on next engine start).");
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
        DarkDialogWindow.ShowInfo(this, ok ? "High-Performance GPU Pinned" : "GPU Pin Failed", msg);
    }

    private async void RefreshHardware_Click(object sender, RoutedEventArgs e)
    {
        await RefreshHardwareAsync();
        SetFooter("Hardware diagnostics refreshed.");
    }

    private void EnableWhpx_Click(object sender, RoutedEventArgs e)
    {
        var (started, msg) = SdkSetupService.LaunchEnableWhpxElevated();
        AppendLog($"[WHPX] {msg}");
        SetFooter(msg);
        DarkDialogWindow.ShowInfo(this, started ? "WHPX Installer Launched" : "WHPX Enable Failed", msg);
    }

    private void GoToAvdSpecs_Click(object sender, RoutedEventArgs e)
    {
        NavEngine.IsChecked = true;
    }

    private void CreateOrUpdateAvd_Click(object sender, RoutedEventArgs e)
    {
        bool existedBefore = _sdkService.AvdExists(_settings.AvdName);
        ReadPerfSettingsFromUi();
        _settingsService.Save(_settings);

        var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz);
        AppendLog($"[AVD] {msg}");
        SetFooter(msg);
        RefreshAvdStatusUi();
        if (_lastSetupStatus != null)
        {
            _lastSetupStatus.AvdExists = _sdkService.AvdExists(_settings.AvdName);
            RenderSetupStatusUi(_lastSetupStatus);
        }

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

    // --- Out-of-the-Box SDK Setup & Updates ---
    private void RenderSetupStatusUi(SdkSetupStatus status)
    {
        if (SetupPtText == null) return;

        static string FormatLine(string label, bool installed, string currentVer, string latestVer, bool updateAvail)
        {
            if (!installed)
                return string.IsNullOrWhiteSpace(latestVer)
                    ? $"• {label}: Not installed"
                    : $"• {label}: Not installed (latest: {latestVer})";
            if (updateAvail && !string.IsNullOrWhiteSpace(latestVer))
                return $"• {label}: {currentVer} → Update available ({latestVer})";
            return string.IsNullOrWhiteSpace(currentVer)
                ? $"• {label}: Installed ✓"
                : $"• {label}: {currentVer} (up to date ✓)";
        }

        SetupPtText.Text = FormatLine("Platform-Tools (ADB)", status.PlatformToolsInstalled, status.PlatformToolsVersion, status.PlatformToolsLatestVersion, status.PlatformToolsUpdateAvailable);
        SetupEmuText.Text = FormatLine("Android Emulator", status.EmulatorInstalled, status.EmulatorVersion, status.EmulatorLatestVersion, status.EmulatorUpdateAvailable);
        SetupImgText.Text = FormatLine("Play Store Image (x86_64)", status.SystemImageInstalled, status.SystemImageVersion, status.SystemImageLatestVersion, status.SystemImageUpdateAvailable);
        SetupAvdText.Text = status.AvdExists ? $"• Gaming AVD ({_settings.AvdName}): Ready ✓" : $"• Gaming AVD ({_settings.AvdName}): Will be created automatically";
        SetupWhpxText.Text = status.WhpxReady ? "• WHPX Hypervisor: Ready ✓" : "• WHPX Hypervisor: Not enabled (click Enable WHPX)";

        SetupPtText.Foreground = BrushForStatus(status.PlatformToolsInstalled, status.PlatformToolsUpdateAvailable);
        SetupEmuText.Foreground = BrushForStatus(status.EmulatorInstalled, status.EmulatorUpdateAvailable);
        SetupImgText.Foreground = BrushForStatus(status.SystemImageInstalled, status.SystemImageUpdateAvailable);
        SetupAvdText.Foreground = BrushForStatus(status.AvdExists, false);
        SetupWhpxText.Foreground = BrushForStatus(status.WhpxReady, false);

        if (status.MissingRequiredComponents)
        {
            SetupSummaryText.Text = "Setup Required";
            SetupSummaryBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#331417"));
            SetupSummaryText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444"));
            SetupInstallBtn.Content = "Auto-Setup / Install Missing";
            SetupInstallBtn.Style = (Style)FindResource("PrimaryButton");
        }
        else if (status.AnyUpdateAvailable)
        {
            SetupSummaryText.Text = "Updates Available";
            SetupSummaryBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2B1B0E"));
            SetupSummaryText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FAAD3F"));
            SetupInstallBtn.Content = "Update SDK Components";
            SetupInstallBtn.Style = (Style)FindResource("PrimaryButton");
        }
        else
        {
            SetupSummaryText.Text = "Ready ✓";
            SetupSummaryBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0E2918"));
            SetupSummaryText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22C55E"));
            SetupInstallBtn.Content = "Verify / Re-Run Setup";
            SetupInstallBtn.Style = (Style)FindResource("DarkButton");
        }

        EnableWhpxSettingsBtn.Visibility = !status.WhpxReady ? Visibility.Visible : Visibility.Collapsed;

        var avdImg = _sdkService.AvdExists(_settings.AvdName) ? _sdkService.GetAvdSystemImagePath(_settings.AvdName) : null;
        bool avdIsPs16k = !string.IsNullOrWhiteSpace(avdImg) && avdImg.Contains("ps16k", StringComparison.OrdinalIgnoreCase);
        SwitchTo4KbBtn.Visibility = (avdIsPs16k && status.HasStandard4KbImageInstalled) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static SolidColorBrush BrushForStatus(bool ok, bool warning)
    {
        var hex = !ok ? "#EF4444" : (warning ? "#FAAD3F" : "#22C55E");
        return new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
    }

    private async Task CheckSdkUpdatesSilentlyAsync()
    {
        try
        {
            var status = await _setupService.CheckRemoteUpdatesAsync(_settings, _lastHw.WhpxReady);
            _lastSetupStatus = status;
            Dispatcher.Invoke(() => RenderSetupStatusUi(status));
        }
        catch { }
    }

    private async void CheckSdkUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        SetFooter("Checking Google Android SDK repository for updates...");
        try
        {
            var status = await _setupService.CheckRemoteUpdatesAsync(_settings, _lastHw.WhpxReady);
            _lastSetupStatus = status;
            RenderSetupStatusUi(status);
            SetFooter(status.AnyUpdateAvailable
                ? "Updates found! Click 'Update SDK Components' to install."
                : "All Android SDK components are up to date.");
        }
        catch (Exception ex)
        {
            SetFooter($"Update check failed: {ex.Message}");
            AppendLog($"[SETUP] Update check failed: {ex.Message}");
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async void RunSdkSetup_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoSetupOnStartup = AutoSetupOnStartupCheck.IsChecked == true;
        _settings.PreferStandard4KbImage = PreferStandard4KbCheck.IsChecked == true;
        _settings.AndroidSdkPath = SdkPathBox.Text.Trim();
        _settingsService.Save(_settings);

        await RunSdkSetupAsync(missingOnly: false, includeSystemImage: true, silentIfUpToDate: false);
    }

    private async Task RunSdkSetupAsync(bool missingOnly, bool includeSystemImage, bool silentIfUpToDate)
    {
        if (_isSetupRunning) return;
        _isSetupRunning = true;
        _setupCts?.Dispose();
        _setupCts = new CancellationTokenSource();

        SetupInstallBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;
        AutoSetupBanner.Visibility = Visibility.Visible;
        SettingsSetupProgressPanel.Visibility = Visibility.Visible;
        SettingsSetupCancelBtn.Visibility = Visibility.Visible;
        AutoSetupCancelBtn.Visibility = Visibility.Visible;

        var progress = new Progress<SdkSetupProgress>(p =>
        {
            AutoSetupStageText.Text = p.Stage;
            AutoSetupDetailText.Text = p.Detail;
            AutoSetupProgressBar.IsIndeterminate = p.IsIndeterminate;
            if (!p.IsIndeterminate) AutoSetupProgressBar.Value = p.Percent;

            SettingsSetupStageText.Text = p.Stage;
            SettingsSetupDetailText.Text = p.Detail;
            SettingsSetupProgressBar.IsIndeterminate = p.IsIndeterminate;
            if (!p.IsIndeterminate) SettingsSetupProgressBar.Value = p.Percent;
        });

        try
        {
            var (ok, msg, updatedStatus) = await _setupService.InstallOrUpdateAsync(
                _settings,
                _lastHw,
                missingOnly: missingOnly,
                includeSystemImage: includeSystemImage,
                progress: progress,
                log: AppendLog,
                ct: _setupCts.Token);

            _lastSetupStatus = updatedStatus;
            SdkPathBox.Text = _settings.AndroidSdkPath;
            _settingsService.Save(_settings);

            await RefreshHardwareAsync();
            RefreshAvdStatusUi();
            RenderSetupStatusUi(updatedStatus);
            SetFooter(msg);

            if (ok)
            {
                await Task.Delay(1500);
                AutoSetupBanner.Visibility = Visibility.Collapsed;
            }
            else if (!silentIfUpToDate && !msg.Contains("canceled", StringComparison.OrdinalIgnoreCase))
            {
                DarkDialogWindow.ShowInfo(this, "SDK Setup", msg);
            }
        }
        finally
        {
            _isSetupRunning = false;
            SetupInstallBtn.IsEnabled = true;
            CheckUpdatesBtn.IsEnabled = true;
            SettingsSetupCancelBtn.Visibility = Visibility.Collapsed;
            AutoSetupCancelBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelSdkSetup_Click(object sender, RoutedEventArgs e)
    {
        _setupCts?.Cancel();
        SetFooter("Canceling SDK download...");
    }

    private async void SwitchAvdTo4Kb_Click(object sender, RoutedEventArgs e)
    {
        var best4Kb = _sdkService.FindBestGamingSystemImageInfo(_settings.AndroidSdkPath, preferStandard4Kb: true);
        if (best4Kb == null || best4Kb.IsPs16k)
        {
            DarkDialogWindow.ShowInfo(this, "No 4KB Image Found", "Install a standard 4KB Play Store image first using 'Update SDK Components'.");
            return;
        }

        bool okConfirm = DarkDialogWindow.ShowConfirm(
            this,
            "Switch AVD to Standard 4KB Image?",
            $"This will update '{_settings.AvdName}' to use '{best4Kb.ApiLabel}' (standard 4KB page size) and perform a fresh boot.\n\nImportant: Switching page-size images on an existing AVD may require wiping Android app data if it fails to boot. Continue?",
            "Switch Image");
        if (!okConfirm) return;

        if (_engine.State != EngineState.Stopped)
            await _engine.StopAsync(saveSnapshot: false);

        var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(_settings, _lastHw.PhysicalCores, _lastHw.MonitorRefreshRateHz, switchSystemImage: true);
        AppendLog($"[AVD] {msg}");
        RefreshAvdStatusUi();
        if (_lastSetupStatus != null) RenderSetupStatusUi(_lastSetupStatus);
        SetFooter(ok ? $"Switched '{_settings.AvdName}' to {best4Kb.ApiLabel} (4KB). Click Cold Boot Engine to start fresh." : msg);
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
        _settings.AutoSetupOnStartup = AutoSetupOnStartupCheck.IsChecked == true;
        _settings.PreferStandard4KbImage = PreferStandard4KbCheck.IsChecked == true;
        _settings.AndroidSdkPath = SdkPathBox.Text.Trim();
        _settings.AvdName = string.IsNullOrWhiteSpace(AvdNameBox.Text) ? "xEmulator_Gaming" : AvdNameBox.Text.Trim();
        _settings.TargetMonitorIndex = Math.Max(0, MonitorCombo.SelectedIndex);
        _settings.DnsServer = EmulatorEngineService.NormalizeDnsServers(DnsServerBox.Text);
        DnsServerBox.Text = _settings.DnsServer;
        _settings.HideSideToolbar = HideSideToolbarCheck.IsChecked == true;
        _settingsService.Save(_settings);
        RefreshAvdStatusUi();
        await RefreshHardwareAsync();
        _lastSetupStatus = _setupService.InspectLocal(_settings, _lastHw.WhpxReady);
        RenderSetupStatusUi(_lastSetupStatus);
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
