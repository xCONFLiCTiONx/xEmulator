using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class HardwareService
{
    private const string GpuPrefsKeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";

    public async Task<HardwareInfo> DetectAsync(string sdkPath, int monitorIndex = 0)
    {
        return await Task.Run(() =>
        {
            var info = new HardwareInfo
            {
                LogicalProcessors = Environment.ProcessorCount,
                PhysicalCores = Math.Max(1, Environment.ProcessorCount / 2)
            };

            try
            {
                using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                var cpuName = cpuKey?.GetValue("ProcessorNameString")?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(cpuName))
                {
                    info.CpuName = cpuName;
                    info.IsAmdCpu = cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                                    cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }

            try
            {
                var (phys, logical) = QueryCpuTopology();
                if (phys > 0) info.PhysicalCores = phys;
                if (logical > 0) info.LogicalProcessors = logical;
            }
            catch { }

            try
            {
                var gpus = QueryVideoControllers();
                info.GpuCount = gpus.Count;
                var nvidia = gpus.FirstOrDefault(g => g.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(nvidia))
                {
                    info.GpuName = nvidia;
                    info.HasNvidiaGpu = true;
                }
                else if (gpus.Count > 0)
                {
                    info.GpuName = gpus[0];
                }
            }
            catch { }

            try
            {
                var memStatus = new Win32Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win32Native.MEMORYSTATUSEX>() };
                if (Win32Native.GlobalMemoryStatusEx(ref memStatus))
                {
                    info.TotalRamGb = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
                }
            }
            catch { }

            // Compute safe gaming defaults that leave physical cores for Windows, gfxstream & audio threads
            // (overcommitting vCPUs past physical cores causes WHPX stalls & audio buffer underruns/clipping).
            info.RecommendedCpuCores = info.PhysicalCores switch
            {
                >= 12 => 8,
                >= 8 => 6,
                >= 6 => 4,
                >= 4 => 3,
                _ => 2
            };

            info.RecommendedRamMb = info.TotalRamGb switch
            {
                >= 28 => 8192,
                >= 20 => 6144,
                >= 12 => 4096,
                >= 8 => 3072,
                _ => 2048
            };

            try
            {
                var (mw, mh, hz) = QueryMonitorMode(monitorIndex);
                info.MonitorWidth = mw;
                info.MonitorHeight = mh;
                info.MonitorRefreshRateHz = hz;
            }
            catch { }

            try
            {
                var dev = QueryDefaultAudioEndpointName();
                if (!string.IsNullOrWhiteSpace(dev))
                    info.DefaultAudioDevice = dev;
            }
            catch { }

            var emulatorExe = Path.Combine(sdkPath, "emulator", "emulator.exe");
            if (File.Exists(emulatorExe))
            {
                var (ok, status) = CheckAccelerator(emulatorExe);
                info.WhpxReady = ok;
                info.AccelStatusText = status;
                info.NvidiaGpuPreferenceApplied = IsNvidiaGpuPreferenceApplied(sdkPath);
            }
            else
            {
                info.AccelStatusText = CheckWhpxFeatureWithoutEmulator();
                info.WhpxReady = info.AccelStatusText.Contains("Ready", StringComparison.OrdinalIgnoreCase);
            }

            return info;
        });
    }

    public static int ResolveTargetRefreshRate(string configuredVsync, int detectedMonitorHz)
    {
        if (!string.IsNullOrWhiteSpace(configuredVsync) &&
            !configuredVsync.Equals("auto", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(configuredVsync.Trim(), out int manualHz))
        {
            return Math.Clamp(manualHz, 30, 144);
        }

        if (detectedMonitorHz >= 30)
            return Math.Clamp(detectedMonitorHz, 60, 144);

        return 60;
    }

    public List<string> GetEmulatorGpuExecutables(string sdkPath)
    {
        var list = new List<string>();
        var candidates = new[]
        {
            Path.Combine(sdkPath, "emulator", "emulator.exe"),
            Path.Combine(sdkPath, "emulator", "qemu", "windows-x86_64", "qemu-system-x86_64.exe"),
            Path.Combine(sdkPath, "emulator", "qemu", "windows-x86_64", "qemu-system-x86_64-headless.exe")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path)) list.Add(path);
        }
        return list;
    }

    public bool IsNvidiaGpuPreferenceApplied(string sdkPath)
    {
        try
        {
            var exes = GetEmulatorGpuExecutables(sdkPath);
            if (exes.Count == 0) return false;
            using var key = Registry.CurrentUser.OpenSubKey(GpuPrefsKeyPath, false);
            if (key == null) return false;

            foreach (var exe in exes)
            {
                var val = key.GetValue(exe)?.ToString();
                if (string.IsNullOrWhiteSpace(val) || !val.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) ApplyHighPerformanceGpuPreference(string sdkPath)
    {
        try
        {
            var exes = GetEmulatorGpuExecutables(sdkPath);
            if (exes.Count == 0)
                return (false, "Could not locate emulator.exe or qemu-system-x86_64.exe in the Android SDK.");

            using var key = Registry.CurrentUser.CreateSubKey(GpuPrefsKeyPath);
            foreach (var exe in exes)
            {
                // Preserve any existing DirectX flags (e.g., SwapEffectUpgradeEnable) while setting GpuPreference=2.
                var existing = key.GetValue(exe)?.ToString() ?? string.Empty;
                var parts = existing
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(p => !p.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                parts.Add("GpuPreference=2");
                key.SetValue(exe, string.Join(";", parts) + ";", RegistryValueKind.String);
            }
            return (true, $"Pinned {exes.Count} emulator binaries to High-Performance GPU.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to set Windows GPU preference: {ex.Message}");
        }
    }

    public static void OpenSoundControlPanel()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "control.exe",
                Arguments = "mmsys.cpl,,0",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static (int Width, int Height, int RefreshHz) QueryMonitorMode(int monitorIndex)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (screens.Length == 0) return (1920, 1080, 60);

        var target = (monitorIndex >= 0 && monitorIndex < screens.Length)
            ? screens[monitorIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];

        var dm = new DEVMODEW();
        dm.dmSize = (ushort)Marshal.SizeOf<DEVMODEW>();
        if (EnumDisplaySettingsW(target.DeviceName, -1, ref dm))
        {
            int hz = dm.dmDisplayFrequency > 1 ? (int)dm.dmDisplayFrequency : 60;
            return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, hz);
        }

        return (target.Bounds.Width, target.Bounds.Height, 60);
    }

    private static string CheckWhpxFeatureWithoutEmulator()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"(Get-CimInstance Win32_ComputerSystem).HypervisorPresent\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var txt = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit(3000);
                if (txt.Equals("True", StringComparison.OrdinalIgnoreCase))
                    return "Hypervisor Active (SDK install pending)";
            }
        }
        catch { }
        return "Android Emulator not installed yet (Auto-Setup will install it)";
    }

    private static (bool Ok, string Status) CheckAccelerator(string emulatorExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = emulatorExe,
                Arguments = "-accel-check",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Could not start emulator -accel-check");
            var output = proc.StandardOutput.ReadToEnd() + "\n" + proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);

            if (output.Contains("WHPX", StringComparison.OrdinalIgnoreCase) && output.Contains("usable", StringComparison.OrdinalIgnoreCase))
                return (true, "WHPX Hardware Acceleration Ready");
            if (output.Contains("AEHD", StringComparison.OrdinalIgnoreCase) && output.Contains("usable", StringComparison.OrdinalIgnoreCase))
                return (true, "AEHD Hardware Acceleration Ready");
            if (output.Contains("accel:\n0") || output.Contains("accel:\r\n0"))
                return (true, "Hardware Acceleration Ready");

            return (false, "Hardware acceleration not detected (enable WHPX / BIOS SVM)");
        }
        catch (Exception ex)
        {
            return (false, $"Accel check error: {ex.Message}");
        }
    }

    private static (int PhysicalCores, int LogicalProcessors) QueryCpuTopology()
    {
        int phys = 0, logical = 0;
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command \"Get-CimInstance Win32_Processor | ForEach-Object { '{0}|{1}' -f $_.NumberOfCores, $_.NumberOfLogicalProcessors }\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc != null)
        {
            var txt = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);
            foreach (var line in txt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('|');
                if (parts.Length == 2 &&
                    int.TryParse(parts[0], out int c) &&
                    int.TryParse(parts[1], out int l))
                {
                    phys += c;
                    logical += l;
                }
            }
        }
        return (phys, logical);
    }

    private static List<string> QueryVideoControllers()
    {
        var results = new List<string>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name }\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                var txt = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(4000);
                foreach (var line in txt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed)) results.Add(trimmed);
                }
            }
        }
        catch { }
        return results;
    }

    public static string QueryDefaultAudioEndpointName()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IPropertyStore? store = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            // eRender = 0, eMultimedia = 1
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device == null)
                return "System Default";
            if (device.OpenPropertyStore(0, out store) != 0 || store == null)
                return "System Default";

            var key = new PROPERTYKEY
            {
                fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
                pid = 14 // PKEY_Device_FriendlyName
            };
            if (store.GetValue(ref key, out var val) == 0 && val.ptr != IntPtr.Zero)
            {
                var name = Marshal.PtrToStringUni(val.ptr);
                PropVariantClear(ref val);
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        catch { }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
        return "System Default";
    }

    // --- Native Display & CoreAudio Interop ---
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr iface);
        int OpenPropertyStore(int access, out IPropertyStore properties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out int count);
        int GetAt(int index, out PROPERTYKEY key);
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt, r1, r2, r3;
        public IntPtr ptr;
        public IntPtr ptr2;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);
}
