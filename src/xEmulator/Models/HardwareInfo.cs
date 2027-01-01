namespace xEmulator.Models;

public sealed class HardwareInfo
{
    public string CpuName { get; set; } = "Unknown CPU";
    public int PhysicalCores { get; set; } = 4;
    public int LogicalProcessors { get; set; } = 8;
    public bool IsAmdCpu { get; set; }
    public string GpuName { get; set; } = "Unknown GPU";
    public int GpuCount { get; set; }
    public bool HasNvidiaGpu { get; set; }
    public double TotalRamGb { get; set; }
    public bool WhpxReady { get; set; }
    public string AccelStatusText { get; set; } = "Checking...";
    public bool NvidiaGpuPreferenceApplied { get; set; }
    public int MonitorWidth { get; set; } = 1920;
    public int MonitorHeight { get; set; } = 1080;
    public int MonitorRefreshRateHz { get; set; } = 60;
    public string DefaultAudioDevice { get; set; } = "System Default";
    public int RecommendedCpuCores { get; set; } = 4;
    public int RecommendedRamMb { get; set; } = 4096;
}
