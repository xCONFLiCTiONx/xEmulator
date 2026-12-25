using System.Diagnostics;
using System.IO;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class AndroidSdkService
{
    public string GetEmulatorExe(string sdkPath) => Path.Combine(sdkPath, "emulator", "emulator.exe");
    public string GetAdbExe(string sdkPath) => Path.Combine(sdkPath, "platform-tools", "adb.exe");
    public string GetAvdManagerBat(string sdkPath) => Path.Combine(sdkPath, "cmdline-tools", "latest", "bin", "avdmanager.bat");
    public string GetAvdRootDir() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android", "avd");

    public bool IsSdkValid(string sdkPath)
        => !string.IsNullOrWhiteSpace(sdkPath)
           && File.Exists(GetEmulatorExe(sdkPath))
           && File.Exists(GetAdbExe(sdkPath));

    public List<string> ListAvds(string sdkPath)
    {
        var result = new List<string>();
        var emu = GetEmulatorExe(sdkPath);
        if (!File.Exists(emu)) return result;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = emu,
                Arguments = "-list-avds",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return result;
            var outText = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (var line in outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.StartsWith("INFO", StringComparison.OrdinalIgnoreCase))
                    result.Add(trimmed);
            }
        }
        catch { }

        return result;
    }

    public string? FindBestGamingSystemImage(string sdkPath)
    {
        var sysImagesRoot = Path.Combine(sdkPath, "system-images");
        if (!Directory.Exists(sysImagesRoot)) return null;

        // Prefer Play Store x86_64 (non-wear) images, newest API level first
        var candidates = new List<(int Score, string RelativeSysDir, string PackageId)>();

        foreach (var apiDir in Directory.GetDirectories(sysImagesRoot))
        {
            var apiName = Path.GetFileName(apiDir);
            foreach (var tagDir in Directory.GetDirectories(apiDir))
            {
                var tagName = Path.GetFileName(tagDir);
                if (tagName.Contains("wear", StringComparison.OrdinalIgnoreCase) ||
                    tagName.Contains("tv", StringComparison.OrdinalIgnoreCase) ||
                    tagName.Contains("automotive", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var abiDir in Directory.GetDirectories(tagDir))
                {
                    var abiName = Path.GetFileName(abiDir);
                    if (!abiName.Equals("x86_64", StringComparison.OrdinalIgnoreCase))
                        continue;

                    int score = 0;
                    if (tagName.Contains("playstore", StringComparison.OrdinalIgnoreCase)) score += 1000;
                    else if (tagName.Contains("google_apis", StringComparison.OrdinalIgnoreCase)) score += 500;

                    var digits = new string(apiName.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out var apiNum)) score += apiNum;

                    var rel = Path.Combine("system-images", apiName, tagName, abiName) + Path.DirectorySeparatorChar;
                    var pkgId = $"system-images;{apiName};{tagName};{abiName}";
                    candidates.Add((score, rel, pkgId));
                }
            }
        }

        return candidates.OrderByDescending(c => c.Score).FirstOrDefault().RelativeSysDir;
    }

    public bool AvdExists(string avdName)
    {
        var avdDir = Path.Combine(GetAvdRootDir(), $"{avdName}.avd");
        var avdIni = Path.Combine(GetAvdRootDir(), $"{avdName}.ini");
        return Directory.Exists(avdDir) && File.Exists(avdIni);
    }

    public string GetAvdDirectoryPath(string avdName)
        => Path.Combine(GetAvdRootDir(), $"{avdName}.avd");

    /// <summary>
    /// Seeds the emulator's remembered window position (emulator-user.ini) so its window spawns at the
    /// top-left of the target monitor instead of wherever it was last left. Placement is still enforced
    /// by ViewportControllerService the moment the window appears.
    /// </summary>
    public void SetEmulatorStartPosition(string avdName, int x, int y)
    {
        try
        {
            var avdDir = GetAvdDirectoryPath(avdName);
            if (!Directory.Exists(avdDir)) return;

            var path = Path.Combine(avdDir, "emulator-user.ini");
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();

            void Set(string key, string value)
            {
                int idx = lines.FindIndex(l => l.TrimStart().StartsWith(key + " ", StringComparison.OrdinalIgnoreCase) ||
                                               l.TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
                var line = $"{key} = {value}";
                if (idx >= 0) lines[idx] = line; else lines.Add(line);
            }

            Set("window.x", x.ToString());
            Set("window.y", y.ToString());
            File.WriteAllLines(path, lines);
        }
        catch
        {
            // Non-fatal: the viewport controller still moves the window when it appears.
        }
    }

    public (bool Success, string Message) DeleteAvd(string avdName)
    {
        try
        {
            var avdDir = Path.Combine(GetAvdRootDir(), $"{avdName}.avd");
            var avdIni = Path.Combine(GetAvdRootDir(), $"{avdName}.ini");
            if (Directory.Exists(avdDir)) Directory.Delete(avdDir, true);
            if (File.Exists(avdIni)) File.Delete(avdIni);
            return (true, $"Deleted AVD '{avdName}'.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to delete AVD '{avdName}': {ex.Message}");
        }
    }

    public (bool Success, string Message) EnsureOrTuneGamingAvd(AppSettings settings)
    {
        try
        {
            if (!IsSdkValid(settings.AndroidSdkPath))
                return (false, "Android SDK path is invalid. Verify emulator.exe and adb.exe exist.");

            var relSysImg = FindBestGamingSystemImage(settings.AndroidSdkPath);
            if (string.IsNullOrWhiteSpace(relSysImg))
                return (false, "No x86_64 Google Play Store / Android system image found in SDK\\system-images.");

            var avdRoot = GetAvdRootDir();
            Directory.CreateDirectory(avdRoot);

            var avdName = string.IsNullOrWhiteSpace(settings.AvdName) ? "xEmulator_Gaming" : settings.AvdName.Trim();
            var avdDir = Path.Combine(avdRoot, $"{avdName}.avd");
            var avdIniPath = Path.Combine(avdRoot, $"{avdName}.ini");
            var configIniPath = Path.Combine(avdDir, "config.ini");

            Directory.CreateDirectory(avdDir);

            // Parse API level target from system-images\android-XX\...
            var parts = relSysImg.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var targetApi = parts.Length >= 2 ? parts[1] : "android-35";

            // Write <avdName>.ini
            var avdIniContent = string.Join(Environment.NewLine, new[]
            {
                "avd.ini.encoding=UTF-8",
                $"path={avdDir}",
                $"path.rel=avd\\{avdName}.avd",
                $"target={targetApi}"
            }) + Environment.NewLine;
            File.WriteAllText(avdIniPath, avdIniContent);

            var (width, height, density) = ResolveDisplayMetrics(settings.ResolutionPreset, settings.Orientation);
            var playStoreEnabled = relSysImg.Contains("playstore", StringComparison.OrdinalIgnoreCase) ? "true" : "false";

            // Preserve existing hardware-qemu.ini / userdata if tuning existing AVD; update config.ini cleanly
            var configLines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(configIniPath))
            {
                foreach (var line in File.ReadAllLines(configIniPath))
                {
                    var idx = line.IndexOf('=');
                    if (idx > 0)
                    {
                        configLines[line[..idx].Trim()] = line[(idx + 1)..].Trim();
                    }
                }
            }

            // Apply high-performance gaming configuration
            configLines["AvdId"] = avdName;
            configLines["avd.ini.displayname"] = "xEmulator Gaming";
            configLines["avd.ini.encoding"] = "UTF-8";
            configLines["PlayStore.enabled"] = playStoreEnabled;
            configLines["abi.type"] = "x86_64";
            configLines["hw.cpu.arch"] = "x86_64";
            configLines["hw.cpu.ncore"] = Math.Clamp(settings.CpuCores, 2, 12).ToString();
            configLines["hw.ramSize"] = Math.Clamp(settings.RamMb, 2048, 12288).ToString();
            configLines["disk.dataPartition.size"] = $"{Math.Clamp(settings.DiskGb, 8, 128)}G";
            configLines["hw.gpu.enabled"] = "yes";
            configLines["hw.gpu.mode"] = string.IsNullOrWhiteSpace(settings.GpuMode) ? "host" : settings.GpuMode;
            configLines["hw.lcd.width"] = width.ToString();
            configLines["hw.lcd.height"] = height.ToString();
            configLines["hw.lcd.density"] = density.ToString();
            configLines["hw.initialOrientation"] = settings.Orientation.Equals("portrait", StringComparison.OrdinalIgnoreCase) ? "portrait" : "landscape";
            configLines["showDeviceFrame"] = "no";
            configLines["skin.name"] = $"{width}x{height}";
            configLines["skin.path"] = "_no_skin";
            configLines["hw.keyboard"] = "yes";
            configLines["hw.mainKeys"] = "no";
            configLines["hw.dPad"] = "yes";
            configLines["hw.audioOutput"] = settings.EnableAudio ? "yes" : "no";
            configLines["hw.audioInput"] = (settings.EnableAudio && settings.AllowHostMicrophone) ? "yes" : "no";
            configLines["hw.battery"] = "yes";
            configLines["hw.accelerometer"] = "yes";
            configLines["hw.gyroscope"] = "yes";
            configLines["hw.gps"] = "yes";
            configLines["hw.sdCard"] = "yes";
            configLines["sdcard.size"] = "1024M";
            configLines["hw.sensors.orientation"] = "yes";
            configLines["hw.sensors.proximity"] = "yes";
            configLines["hw.camera.back"] = "emulated";
            configLines["hw.camera.front"] = "emulated";
            configLines["fastboot.forceFastBoot"] = settings.UseQuickBoot ? "yes" : "no";
            configLines["fastboot.forceColdBoot"] = settings.UseQuickBoot ? "no" : "yes";
            configLines["fastboot.forceChosenSnapshotBoot"] = "no";
            configLines["runtime.network.latency"] = "none";
            configLines["runtime.network.speed"] = "full";
            configLines["image.sysdir.1"] = relSysImg;

            var output = string.Join(Environment.NewLine, configLines.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value}")) + Environment.NewLine;
            File.WriteAllText(configIniPath, output);

            return (true, $"Gaming AVD '{avdName}' configured ({width}x{height} {settings.Orientation}, {settings.CpuCores} cores, {settings.RamMb} MB RAM, GPU: {settings.GpuMode}).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to configure AVD: {ex.Message}");
        }
    }

    public static (int Width, int Height, int Density) ResolveDisplayMetrics(string preset, string orientation)
    {
        bool portrait = orientation.Equals("portrait", StringComparison.OrdinalIgnoreCase);
        return preset switch
        {
            "1280x720" => portrait ? (720, 1280, 240) : (1280, 720, 213),
            "2560x1440" => portrait ? (1440, 2560, 420) : (2560, 1440, 320),
            _ => portrait ? (1080, 1920, 360) : (1920, 1080, 280)
        };
    }
}
