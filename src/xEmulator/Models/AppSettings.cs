namespace xEmulator.Models;

public enum DisplayModePreference
{
    TrueFullscreen,
    MaximizedWindow
}

public enum RightClickMode
{
    PassThrough,
    AndroidBack,
    PinchZoomOut
}

public enum ScrollWheelMode
{
    NativeScroll,
    PinchZoom
}

public enum PerformanceProfile
{
    UltraGaming,
    Balanced,
    Compatibility
}

public sealed class AppSettings
{
    public int SettingsSchemaVersion { get; set; } = 2;

    public string AndroidSdkPath { get; set; } = string.Empty;
    public string AvdName { get; set; } = "xEmulator_Gaming";
    public DisplayModePreference DefaultDisplayMode { get; set; } = DisplayModePreference.TrueFullscreen;
    public int TargetMonitorIndex { get; set; } = 0;

    // Out-of-the-Box Auto-Setup
    public bool AutoSetupOnStartup { get; set; } = true;
    public bool PreferStandard4KbImage { get; set; } = true;

    // Performance tuning (auto-tuned for host CPU cores + discrete GPU + WHPX)
    public PerformanceProfile PerformanceProfile { get; set; } = PerformanceProfile.UltraGaming;
    public int CpuCores { get; set; } = 4;
    public int RamMb { get; set; } = 4096;
    public int DiskGb { get; set; } = 32;
    public string ResolutionPreset { get; set; } = "1920x1080";
    public string Orientation { get; set; } = "landscape";
    public string GpuMode { get; set; } = "host";
    public string VsyncRate { get; set; } = "auto";
    public string ProcessPriority { get; set; } = "High";
    public bool HighSpeedGlPipeline { get; set; } = true;
    public bool EnableCudaVideoDecoder { get; set; } = true;
    public bool EnableVulkan14 { get; set; } = true;
    public bool DisableAndroidAnimations { get; set; } = true;
    public bool EnableFixedPerformanceMode { get; set; } = true;
    public string DnsServer { get; set; } = string.Empty;
    public bool UseQuickBoot { get; set; } = true;
    public bool SaveSnapshotOnExit { get; set; } = true;
    public bool HideSideToolbar { get; set; } = true;
    public bool ShowFloatingHud { get; set; } = true;

    // Audio & Sound (anti-clipping tuned defaults)
    public bool EnableAudio { get; set; } = true;
    public string AudioBackend { get; set; } = "winaudio";
    public bool UseLegacyHdaAudio { get; set; } = false;
    public bool DisableAndroidUiSounds { get; set; } = true;
    public bool AllowHostMicrophone { get; set; } = false;
    public int DefaultMediaVolume { get; set; } = 70;
    public bool StartMuted { get; set; } = false;

    // Mouse-as-Thumbs ergonomics
    public bool EnableMouseThumbHelper { get; set; } = true;
    public bool MouseXButton1AsBack { get; set; } = true;
    public bool MouseXButton2AsHome { get; set; } = true;
    public RightClickMode RightClickAction { get; set; } = RightClickMode.AndroidBack;
    public ScrollWheelMode ScrollWheelAction { get; set; } = ScrollWheelMode.NativeScroll;
    public bool EnableKeymapOverlay { get; set; } = false;
    public string ActiveKeymapProfile { get; set; } = "Default Two-Thumb (WASD + Space)";

    // Native Xbox Controller (Windows XInput -> Android uinput virtual Xbox One S pad)
    public bool EnableXboxController { get; set; } = true;
    public bool XboxOnlyWhenFocused { get; set; } = true;
    public int XboxStickDeadzonePercent { get; set; } = 15;
    public bool XboxRumbleOnConnect { get; set; } = true;

    // Favorites & hidden packages
    public List<string> FavoritePackages { get; set; } = new();
    public List<string> CustomGamePackages { get; set; } = new();
    public List<KeymapProfile> KeymapProfiles { get; set; } = new();

    // Main launcher window placement & state persistence
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
}
