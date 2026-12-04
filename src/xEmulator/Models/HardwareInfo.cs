namespace xEmulator.Models;

public sealed class HardwareInfo
{
    public string CpuName { get; set; } = "Unknown CPU";
    public int PhysicalCores { get; set; }
    public int LogicalProcessors { get; set; }
    public bool IsAmdCpu { get; set; }
    public string GpuName { get; set; } = "Unknown GPU";
    public bool HasNvidiaGpu { get; set; }
    public double TotalRamGb { get; set; }
    public bool WhpxReady { get; set; }
    public string AccelStatusText { get; set; } = "Checking...";
    public bool NvidiaGpuPreferenceApplied { get; set; }
}
