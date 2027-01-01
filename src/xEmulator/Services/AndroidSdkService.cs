using System.Diagnostics;
using System.IO;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class InstalledSystemImageInfo
{
    public string RelativeDir { get; init; } = string.Empty;
    public string PackageId { get; init; } = string.Empty;
    public string ApiLabel { get; init; } = string.Empty;
    public bool IsPlayStore { get; init; }
    public bool IsPs16k { get; init; }
}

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

    public static string ReadPackageRevision(string componentDir)
    {
        try
        {
            var props = Path.Combine(componentDir, "source.properties");
            if (!File.Exists(props)) return string.Empty;
            foreach (var line in File.ReadLines(props))
            {
                if (line.StartsWith("Pkg.Revision=", StringComparison.OrdinalIgnoreCase))
                    return line["Pkg.Revision=".Length..].Trim();
            }
        }
        catch { }
        return string.Empty;
    }

    public static (int Major, int Minor) ParseApiVersion(string apiDirName)
    {
        // e.g. "android-37.2" -> (37, 2), "android-35" -> (35, 0), "android-36.1-ext19" -> (36, 1)
        var match = System.Text.RegularExpressions.Regex.Match(apiDirName, @"android-(\d+)(?:\.(\d+))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return (0, 0);
        int.TryParse(match.Groups[1].Value, out int maj);
        int min = 0;
        if (match.Groups[2].Success) int.TryParse(match.Groups[2].Value, out min);
        return (maj, min);
    }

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

    public string? FindBestGamingSystemImage(string sdkPath, bool preferStandard4Kb = true)
        => FindBestGamingSystemImageInfo(sdkPath, preferStandard4Kb)?.RelativeDir;

    public InstalledSystemImageInfo? FindBestGamingSystemImageInfo(string sdkPath, bool preferStandard4Kb = true)
    {
        var sysImagesRoot = Path.Combine(sdkPath, "system-images");
        if (!Directory.Exists(sysImagesRoot)) return null;

        var candidates = new List<((int Tier, int PageBonus, int StableBonus, int Major, int Minor) Score, InstalledSystemImageInfo Info)>();

        foreach (var apiDir in Directory.GetDirectories(sysImagesRoot))
        {
            var apiName = Path.GetFileName(apiDir);
            var lowerApi = apiName.ToLowerInvariant();
            bool isPreview = lowerApi.Contains("canary") || lowerApi.Contains("beta") || lowerApi.Contains("alpha") || lowerApi.Contains("preview");
            var (major, minor) = ParseApiVersion(apiName);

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

                    // Verify actual system image files exist (not an empty/partial folder)
                    if (!File.Exists(Path.Combine(abiDir, "system.img")) &&
                        !File.Exists(Path.Combine(abiDir, "kernel-ranchu")))
                        continue;

                    bool isPlayStore = tagName.Contains("playstore", StringComparison.OrdinalIgnoreCase);
                    bool isPs16k = tagName.Contains("ps16k", StringComparison.OrdinalIgnoreCase);
                    int tier = isPlayStore ? 2 : (tagName.Contains("google_apis", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
                    int pageBonus = (!preferStandard4Kb || !isPs16k) ? 1 : 0;
                    int stableBonus = isPreview ? 0 : 1;

                    var rel = Path.Combine("system-images", apiName, tagName, abiName) + Path.DirectorySeparatorChar;
                    var pkgId = $"system-images;{apiName};{tagName};{abiName}";
                    candidates.Add(((tier, pageBonus, stableBonus, major, minor), new InstalledSystemImageInfo
                    {
                        RelativeDir = rel,
                        PackageId = pkgId,
                        ApiLabel = apiName,
                        IsPlayStore = isPlayStore,
                        IsPs16k = isPs16k
                    }));
                }
            }
        }

        return candidates.OrderByDescending(c => c.Score).FirstOrDefault().Info;
    }

    public string? GetAvdSystemImagePath(string avdName)
    {
        try
        {
            var cfg = Path.Combine(GetAvdDirectoryPath(avdName), "config.ini");
            if (!File.Exists(cfg)) return null;
            foreach (var line in File.ReadLines(cfg))
            {
                if (line.StartsWith("image.sysdir.1=", StringComparison.OrdinalIgnoreCase))
                    return line["image.sysdir.1=".Length..].Trim();
            }
        }
        catch { }
        return null;
    }

    public bool AvdExists(string avdName)
    {
        var avdDir = Path.Combine(GetAvdRootDir(), $"{avdName}.avd");
        var avdIni = Path.Combine(GetAvdRootDir(), $"{avdName}.ini");
        return Directory.Exists(avdDir) && File.Exists(avdIni);
    }

    public string GetAvdDirectoryPath(string avdName)
        => Path.Combine(GetAvdRootDir(), $"{avdName}.avd");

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
        catch { }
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

    public (bool Success, string Message) EnsureOrTuneGamingAvd(
        AppSettings settings,
        int hostPhysicalCores = 0,
        int monitorRefreshHz = 60,
        bool switchSystemImage = false)
    {
        try
        {
            if (!IsSdkValid(settings.AndroidSdkPath))
                return (false, "Android SDK path is invalid. Use Auto-Setup in Settings to install it automatically.");

            var avdRoot = GetAvdRootDir();
            Directory.CreateDirectory(avdRoot);

            var avdName = string.IsNullOrWhiteSpace(settings.AvdName) ? "xEmulator_Gaming" : settings.AvdName.Trim();
            var avdDir = Path.Combine(avdRoot, $"{avdName}.avd");
            var avdIniPath = Path.Combine(avdRoot, $"{avdName}.ini");
            var configIniPath = Path.Combine(avdDir, "config.ini");

            // Load existing config.ini first so we preserve existing userdata & image.sysdir.1 unless switching explicitly
            var configLines = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(configIniPath))
            {
                foreach (var line in File.ReadAllLines(configIniPath))
                {
                    var idx = line.IndexOf('=');
                    if (idx > 0)
                        configLines[line[..idx].Trim()] = line[(idx + 1)..].Trim();
                }
            }

            string? relSysImg = null;
            if (!switchSystemImage && configLines.TryGetValue("image.sysdir.1", out var existingRel) && !string.IsNullOrWhiteSpace(existingRel))
            {
                var fullExisting = Path.Combine(settings.AndroidSdkPath, existingRel.TrimEnd('\\', '/'));
                if (Directory.Exists(fullExisting) &&
                    (File.Exists(Path.Combine(fullExisting, "system.img")) || File.Exists(Path.Combine(fullExisting, "kernel-ranchu"))))
                {
                    relSysImg = existingRel;
                }
            }

            relSysImg ??= FindBestGamingSystemImage(settings.AndroidSdkPath, settings.PreferStandard4KbImage);
            if (string.IsNullOrWhiteSpace(relSysImg))
                return (false, "No x86_64 Google Play Store / Android system image found in SDK\\system-images.");

            Directory.CreateDirectory(avdDir);

            var parts = relSysImg.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var targetApi = parts.Length >= 2 ? parts[1] : "android-36";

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

            // Never overcommit vCPUs beyond physical host cores (prevents WHPX lock-holder preemption & audio clipping!)
            int maxSafeCores = hostPhysicalCores >= 2 ? hostPhysicalCores : 8;
            int tunedCores = Math.Clamp(settings.CpuCores, 2, Math.Min(12, maxSafeCores));
            int tunedRamMb = Math.Clamp(settings.RamMb, 2048, 12288);
            int vmHeapMb = tunedRamMb switch
            {
                >= 8192 => 1024,
                >= 6144 => 768,
                >= 4096 => 576,
                _ => 384
            };
            int vsyncHz = HardwareService.ResolveTargetRefreshRate(settings.VsyncRate, monitorRefreshHz);

            // High-performance gaming & low-latency audio configuration
            configLines["AvdId"] = avdName;
            configLines["avd.ini.displayname"] = "xEmulator Gaming";
            configLines["avd.ini.encoding"] = "UTF-8";
            configLines["PlayStore.enabled"] = playStoreEnabled;
            configLines["abi.type"] = "x86_64";
            configLines["hw.cpu.arch"] = "x86_64";
            configLines["hw.cpu.ncore"] = tunedCores.ToString();
            configLines["hw.ramSize"] = tunedRamMb.ToString();
            configLines["vm.heapSize"] = vmHeapMb.ToString();
            configLines["disk.dataPartition.size"] = $"{Math.Clamp(settings.DiskGb, 8, 128)}G";
            configLines["disk.cachePartition"] = "yes";
            configLines["disk.cachePartition.size"] = "256M";
            configLines["userdata.useQcow2"] = "yes";
            configLines["hw.useext4"] = "yes";

            // Graphics & GL/Vulkan transport buffers (4x larger ASG write buffer for smoother 3D frame pacing)
            configLines["hw.gpu.enabled"] = "yes";
            configLines["hw.gpu.mode"] = string.IsNullOrWhiteSpace(settings.GpuMode) ? "host" : settings.GpuMode;
            configLines["hw.gltransport"] = "pipe";
            configLines["hw.gltransport.asg.writeBufferSize"] = "4194304";
            configLines["hw.gltransport.asg.writeStepSize"] = "4096";
            configLines["hw.gltransport.asg.dataRingSize"] = "65536";
            configLines["hw.gltransport.drawFlushInterval"] = "800";

            configLines["hw.lcd.width"] = width.ToString();
            configLines["hw.lcd.height"] = height.ToString();
            configLines["hw.lcd.density"] = density.ToString();
            configLines["hw.lcd.vsync"] = vsyncHz.ToString();
            configLines["hw.initialOrientation"] = settings.Orientation.Equals("portrait", StringComparison.OrdinalIgnoreCase) ? "portrait" : "landscape";
            configLines["showDeviceFrame"] = "no";
            configLines["skin.name"] = $"{width}x{height}";
            configLines["skin.path"] = "_no_skin";

            configLines["hw.keyboard"] = "yes";
            configLines["hw.mainKeys"] = "no";
            configLines["hw.dPad"] = "yes";
            configLines["hw.trackBall"] = "no";
            configLines["hw.rotaryInput"] = "no";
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
            configLines["hw.sensors.humidity"] = "no";
            configLines["hw.sensors.pressure"] = "no";
            configLines["hw.sensors.temperature"] = "no";
            configLines["hw.sensors.heart_rate"] = "no";
            configLines["hw.sensors.wrist_tilt"] = "no";
            configLines["hw.sensors.heading"] = "no";
            configLines["hw.sensors.rgbclight"] = "no";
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

            return (true, $"Gaming AVD '{avdName}' tuned ({width}x{height}@{vsyncHz}Hz, {tunedCores} vCPUs, {tunedRamMb} MB RAM / {vmHeapMb} MB heap, GPU: {settings.GpuMode}, img: {targetApi}).");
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
