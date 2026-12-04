using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class HardwareService
{
    private const string GpuPrefsKeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";

    public async Task<HardwareInfo> DetectAsync(string sdkPath)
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
                var gpus = QueryVideoControllers();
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
                var memStatus = new Win32Native.MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32Native.MEMORYSTATUSEX>() };
                if (Win32Native.GlobalMemoryStatusEx(ref memStatus))
                {
                    info.TotalRamGb = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
                }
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
                info.AccelStatusText = "Android Emulator not found in SDK path";
            }

            return info;
        });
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
                key.SetValue(exe, "GpuPreference=2;", RegistryValueKind.String);
            }
            return (true, $"Pinned {exes.Count} emulator binaries to High-Performance GPU (NVIDIA dGPU).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to set Windows GPU preference: {ex.Message}");
        }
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

            return (false, "Hardware acceleration not detected (check BIOS SVM / WHPX)");
        }
        catch (Exception ex)
        {
            return (false, $"Accel check error: {ex.Message}");
        }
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
}
