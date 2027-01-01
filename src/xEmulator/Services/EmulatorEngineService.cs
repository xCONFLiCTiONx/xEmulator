using System.Diagnostics;
using System.IO;
using System.Text;
using xEmulator.Models;

namespace xEmulator.Services;

public enum EngineState
{
    Stopped,
    Booting,
    Running
}

public sealed class EmulatorEngineService : IDisposable
{
    private readonly AndroidSdkService _sdkService;
    private Process? _emulatorLauncherProcess;
    private string _currentSdkPath = string.Empty;
    private string _currentSerial = "emulator-5554";
    private int _screenWidth = 1920;
    private int _screenHeight = 1080;
    private CancellationTokenSource? _bootCts;

    public EngineState State { get; private set; } = EngineState.Stopped;
    public string ActiveSerial => _currentSerial;
    public string AdbExecutablePath => _sdkService.GetAdbExe(_currentSdkPath);
    public double LastBootSeconds { get; private set; }
    public int ScreenWidth => _screenWidth;
    public int ScreenHeight => _screenHeight;
    public bool IsMuted { get; private set; }

    public event Action<EngineState, string>? StateChanged;
    public event Action<string>? LogReceived;
    public event Action<bool>? MuteStateChanged;

    public EmulatorEngineService(AndroidSdkService sdkService)
    {
        _sdkService = sdkService;
    }

    public async Task<bool> StartAsync(AppSettings settings, bool forceColdBoot = false, bool wipeData = false)
    {
        if (State == EngineState.Booting) return false;
        if (State == EngineState.Running && IsQemuRunning()) return true;

        _currentSdkPath = settings.AndroidSdkPath;
        var (w, h, _) = AndroidSdkService.ResolveDisplayMetrics(settings.ResolutionPreset, settings.Orientation);
        _screenWidth = w;
        _screenHeight = h;

        if (!_sdkService.IsSdkValid(settings.AndroidSdkPath))
        {
            Log("[ERROR] Invalid Android SDK path.");
            return false;
        }

        // Ensure AVD exists and is tuned
        var (ok, msg) = _sdkService.EnsureOrTuneGamingAvd(settings);
        Log($"[AVD] {msg}");
        if (!ok) return false;

        SetState(EngineState.Booting, forceColdBoot ? "Cold booting engine..." : "Quick booting engine...");

        var args = new List<string>
        {
            "-avd", settings.AvdName,
            "-gpu", string.IsNullOrWhiteSpace(settings.GpuMode) ? "host" : settings.GpuMode,
            "-cores", Math.Clamp(settings.CpuCores, 2, 12).ToString(),
            "-memory", Math.Clamp(settings.RamMb, 2048, 12288).ToString(),
            "-no-boot-anim",
            "-netdelay", "none",
            "-netspeed", "full",
            "-qt-hide-window"
        };

        // Note: -qt-hide-window hides the Qt window initially? Actually we WANT the Qt render window visible so we can fullscreen/maximize it!
        args.Remove("-qt-hide-window");

        var dnsServers = NormalizeDnsServers(settings.DnsServer);
        if (!string.IsNullOrWhiteSpace(dnsServers))
        {
            args.Add("-dns-server");
            args.Add(dnsServers);
        }

        if (forceColdBoot || !settings.UseQuickBoot)
            args.Add("-no-snapshot-load");

        if (!settings.SaveSnapshotOnExit)
            args.Add("-no-snapshot-save");

        if (wipeData)
            args.Add("-wipe-data");

        // Audio & Sound configuration
        var audioBackend = (settings.AudioBackend ?? "auto").Trim();
        if (!settings.EnableAudio || audioBackend.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-no-audio");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(audioBackend) && !audioBackend.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("-audio");
                args.Add(audioBackend);
            }

            if (settings.AllowHostMicrophone)
                args.Add("-allow-host-audio");
        }

        var emuExe = _sdkService.GetEmulatorExe(settings.AndroidSdkPath);
        var argString = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        Log($"[ENGINE] Launching: {Path.GetFileName(emuExe)} {argString}");

        var sw = Stopwatch.StartNew();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = emuExe,
                Arguments = argString,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(emuExe) ?? ""
            };

            _emulatorLauncherProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _emulatorLauncherProcess.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log($"[EMU] {e.Data}"); };
            _emulatorLauncherProcess.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log($"[EMU] {e.Data}"); };
            _emulatorLauncherProcess.Exited += (_, _) =>
            {
                // Verify qemu-system-x86_64 also exited before marking stopped
                Task.Run(async () =>
                {
                    await Task.Delay(800);
                    if (!IsQemuRunning())
                    {
                        SetState(EngineState.Stopped, "Engine stopped");
                    }
                });
            };

            _emulatorLauncherProcess.Start();
            _emulatorLauncherProcess.BeginOutputReadLine();
            _emulatorLauncherProcess.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            Log($"[ERROR] Failed to start emulator: {ex.Message}");
            SetState(EngineState.Stopped, "Start failed");
            return false;
        }

        _bootCts?.Cancel();
        _bootCts = new CancellationTokenSource();
        var token = _bootCts.Token;

        // Wait for ADB device + sys.boot_completed=1
        try
        {
            var ready = await WaitForBootCompletedAsync(token, TimeSpan.FromSeconds(120));
            sw.Stop();
            if (ready)
            {
                if (!string.IsNullOrWhiteSpace(dnsServers))
                {
                    // Disable opportunistic Private DNS (DoT) so Android doesn't bypass the custom -dns-server via IPv6 DoT.
                    await RunAdbAsync($"-s {_currentSerial} shell settings put global private_dns_mode off", 4000);
                }

                if (settings.EnableAudio)
                {
                    var targetVol = settings.StartMuted ? 0 : Math.Clamp(settings.DefaultMediaVolume, 0, 100);
                    await SetMediaVolumePercentAsync(targetVol);
                    SetMutedState(settings.StartMuted || targetVol == 0);
                }
                else
                {
                    SetMutedState(true);
                }

                LastBootSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
                Log($"[ENGINE] Android booted and ready in {LastBootSeconds:0.0}s ({_currentSerial}).");
                SetState(EngineState.Running, $"Ready ({LastBootSeconds:0.0}s)");
                StartProcessMonitorLoop();
                return true;
            }
            else
            {
                Log("[WARN] Timed out waiting for Android boot completion.");
                if (!IsQemuRunning())
                {
                    SetState(EngineState.Stopped, "Engine exited during boot");
                    return false;
                }
                SetState(EngineState.Running, "Running");
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public async Task StopAsync(bool saveSnapshot = true)
    {
        _bootCts?.Cancel();
        if (!IsQemuRunning() && State == EngineState.Stopped) return;

        Log(saveSnapshot ? "[ENGINE] Gracefully stopping emulator (saving Quick Boot snapshot)..." : "[ENGINE] Stopping emulator...");
        if (!string.IsNullOrWhiteSpace(_currentSdkPath))
        {
            await RunAdbAsync($"-s {_currentSerial} emu kill", 8000);
        }

        // Wait up to 8s for graceful snapshot save & exit
        for (int i = 0; i < 16; i++)
        {
            if (!IsQemuRunning()) break;
            await Task.Delay(500);
        }

        if (IsQemuRunning())
        {
            Log("[WARN] Force-terminating lingering qemu process...");
            foreach (var p in Process.GetProcessesByName("qemu-system-x86_64"))
            {
                try { p.Kill(true); } catch { }
            }
        }

        SetState(EngineState.Stopped, "Engine stopped");
    }

    public bool IsQemuRunning()
    {
        try
        {
            return Process.GetProcessesByName("qemu-system-x86_64").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> DetectAlreadyRunningAsync(string sdkPath)
    {
        _currentSdkPath = sdkPath;
        if (!IsQemuRunning()) return false;

        var serial = await FindEmulatorSerialAsync();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            _currentSerial = serial;
            SetState(EngineState.Running, $"Connected ({_currentSerial})");
            StartProcessMonitorLoop();
            return true;
        }
        return false;
    }

    public async Task<(int ExitCode, string Output)> RunAdbAsync(string arguments, int timeoutMs = 15000)
    {
        var adbExe = _sdkService.GetAdbExe(_currentSdkPath);
        if (!File.Exists(adbExe)) return (-1, "adb.exe not found");

        return await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = adbExe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return (-1, "Failed to start adb");

                var sb = new StringBuilder();
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    return (-2, "ADB command timed out");
                }

                sb.Append(outTask.GetAwaiter().GetResult());
                var err = errTask.GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(err))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(err);
                }
                return (proc.ExitCode, sb.ToString().Trim());
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        });
    }

    public Task SendKeyEventAsync(int androidKeyCode)
        => RunAdbAsync($"-s {_currentSerial} shell input keyevent {androidKeyCode}", 4000);

    public Task SendBackAsync() => SendKeyEventAsync(4);
    public Task SendHomeAsync() => SendKeyEventAsync(3);
    public Task SendRecentsAsync() => SendKeyEventAsync(187);
    public Task SendVolumeUpAsync()
    {
        if (IsMuted) SetMutedState(false);
        return SendKeyEventAsync(24);
    }

    public Task SendVolumeDownAsync() => SendKeyEventAsync(25);

    public Task SendVolumeMuteAsync() => SendKeyEventAsync(164);

    public async Task ToggleMuteAsync(int restoreVolumePercent = 80)
    {
        if (State != EngineState.Running) return;
        if (IsMuted)
        {
            var vol = Math.Clamp(restoreVolumePercent > 0 ? restoreVolumePercent : 80, 1, 100);
            await SetMediaVolumePercentAsync(vol);
            SetMutedState(false);
            Log($"[AUDIO] Unmuted (volume {vol}%).");
        }
        else
        {
            await SetMediaVolumePercentAsync(0);
            SetMutedState(true);
            Log("[AUDIO] Muted.");
        }
    }

    public async Task<bool> SetMediaVolumePercentAsync(int percent)
    {
        if (State != EngineState.Running && string.IsNullOrWhiteSpace(_currentSerial)) return false;
        int clamped = Math.Clamp(percent, 0, 100);
        // Android media stream (STREAM_MUSIC = 3) typically uses 0..15 steps
        int level = (int)Math.Round(clamped / 100.0 * 15.0);
        var (code, output) = await RunAdbAsync($"-s {_currentSerial} shell cmd media_session volume --stream 3 --set {level}", 4000);
        if (code != 0)
        {
            (code, output) = await RunAdbAsync($"-s {_currentSerial} shell media volume --stream 3 --set {level}", 4000);
        }
        if (code == 0)
        {
            SetMutedState(clamped == 0);
            return true;
        }
        Log($"[AUDIO] Failed to set volume: {output}");
        return false;
    }

    private void SetMutedState(bool muted)
    {
        if (IsMuted == muted) return;
        IsMuted = muted;
        MuteStateChanged?.Invoke(muted);
    }

    public Task SendNormalizedTapAsync(double normX, double normY)
    {
        int x = (int)Math.Round(Math.Clamp(normX, 0.0, 1.0) * _screenWidth);
        int y = (int)Math.Round(Math.Clamp(normY, 0.0, 1.0) * _screenHeight);
        return RunAdbAsync($"-s {_currentSerial} shell input tap {x} {y}", 3000);
    }

    public Task SendNormalizedSwipeAsync(double x1, double y1, double x2, double y2, int durationMs = 160)
    {
        int px1 = (int)Math.Round(Math.Clamp(x1, 0.0, 1.0) * _screenWidth);
        int py1 = (int)Math.Round(Math.Clamp(y1, 0.0, 1.0) * _screenHeight);
        int px2 = (int)Math.Round(Math.Clamp(x2, 0.0, 1.0) * _screenWidth);
        int py2 = (int)Math.Round(Math.Clamp(y2, 0.0, 1.0) * _screenHeight);
        return RunAdbAsync($"-s {_currentSerial} shell input swipe {px1} {py1} {px2} {py2} {durationMs}", 3000);
    }

    public async Task<(bool Success, string Message)> SaveQuickSnapshotAsync()
    {
        if (State != EngineState.Running) return (false, "Engine is not running.");
        var (code, output) = await RunAdbAsync($"-s {_currentSerial} emu avd snapshot save default_boot", 15000);
        var ok = code == 0 && !output.Contains("KO:", StringComparison.OrdinalIgnoreCase);
        Log(ok ? "[SNAPSHOT] Saved Quick Boot snapshot (default_boot)." : $"[SNAPSHOT] Failed: {output}");
        return (ok, ok ? "Quick Boot snapshot saved." : output);
    }

    public async Task<(bool Success, string Message)> InstallApkAsync(string apkPath)
    {
        if (State != EngineState.Running) return (false, "Start the engine before installing an APK.");
        if (!File.Exists(apkPath)) return (false, "APK file not found.");

        Log($"[APK] Installing {Path.GetFileName(apkPath)}...");
        var (code, output) = await RunAdbAsync($"-s {_currentSerial} install -r \"{apkPath}\"", 120000);
        var ok = code == 0 && output.Contains("Success", StringComparison.OrdinalIgnoreCase);
        Log(ok ? $"[APK] Installed {Path.GetFileName(apkPath)} successfully." : $"[APK] Install failed: {output}");
        return (ok, ok ? $"Installed {Path.GetFileName(apkPath)}" : output);
    }

    public async Task<(bool Success, string Message)> UninstallPackageAsync(string packageName)
    {
        if (State != EngineState.Running) return (false, "Engine is not running.");
        if (string.IsNullOrWhiteSpace(packageName)) return (false, "Invalid package name.");

        Log($"[APP] Uninstalling {packageName}...");
        var (code, output) = await RunAdbAsync($"-s {_currentSerial} uninstall \"{packageName}\"", 30000);
        bool ok = (code == 0 && output.Contains("Success", StringComparison.OrdinalIgnoreCase))
                  || output.Contains("DELETE_FAILED_INTERNAL_ERROR", StringComparison.OrdinalIgnoreCase)
                  || output.Contains("Unknown package", StringComparison.OrdinalIgnoreCase);
        Log(ok ? $"[APP] Uninstalled {packageName}." : $"[APP] Uninstall failed: {output}");
        return (ok, ok ? $"Uninstalled {packageName}" : (string.IsNullOrWhiteSpace(output) ? "Uninstall failed" : output));
    }

    public async Task<(bool Success, string Message)> LaunchPackageAsync(string packageName)
    {
        if (State != EngineState.Running) return (false, "Engine is not running.");
        Log($"[LAUNCH] Starting {packageName}...");

        // Prefer monkey launcher intent (works for 99% of Android games/apps without knowing main activity)
        var (code, output) = await RunAdbAsync(
            $"-s {_currentSerial} shell monkey -p {packageName} -c android.intent.category.LAUNCHER 1", 10000);

        if (code == 0 && !output.Contains("No activities found", StringComparison.OrdinalIgnoreCase))
            return (true, $"Launched {packageName}");

        // Fallback for Play Store
        if (packageName.Equals("com.android.vending", StringComparison.OrdinalIgnoreCase))
        {
            var (c2, o2) = await RunAdbAsync(
                $"-s {_currentSerial} shell am start -a android.intent.action.MAIN -c android.intent.category.APP_MARKET", 8000);
            return (c2 == 0, c2 == 0 ? "Launched Google Play Store" : o2);
        }

        return (false, output);
    }

    public async Task<(bool Success, string PathOrError)> CaptureScreenshotAsync()
    {
        if (State != EngineState.Running) return (false, "Engine is not running.");

        var pics = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "xEmulator");
        Directory.CreateDirectory(pics);
        var file = Path.Combine(pics, $"xEmulator_{DateTime.Now:yyyyMMdd_HHmmss}.png");

        var adbExe = _sdkService.GetAdbExe(_currentSdkPath);
        return await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = adbExe,
                    Arguments = $"-s {_currentSerial} exec-out screencap -p",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return (false, "Failed to start adb");

                using var fs = File.Create(file);
                proc.StandardOutput.BaseStream.CopyTo(fs);
                proc.WaitForExit(8000);

                if (new FileInfo(file).Length > 100)
                {
                    Log($"[SCREENSHOT] Saved to {file}");
                    return (true, file);
                }
                return (false, "Empty screenshot output");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        });
    }

    private async Task<bool> WaitForBootCompletedAsync(CancellationToken ct, TimeSpan timeout)
    {
        var startUtc = DateTime.UtcNow;
        var deadline = startUtc + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            // Bail out early if qemu has already exited after the initial spawn window
            if ((DateTime.UtcNow - startUtc).TotalSeconds > 6 && !IsQemuRunning() && (_emulatorLauncherProcess?.HasExited ?? true))
            {
                return false;
            }

            var serial = await FindEmulatorSerialAsync();
            if (!string.IsNullOrWhiteSpace(serial))
            {
                _currentSerial = serial;
                var (code, outText) = await RunAdbAsync($"-s {_currentSerial} shell getprop sys.boot_completed", 3000);
                if (code == 0 && outText.Trim() == "1")
                {
                    // Also fetch actual display size from wm size
                    await RefreshActualScreenSizeAsync();
                    return true;
                }
            }
            await Task.Delay(600, ct);
        }
        return false;
    }

    private async Task RefreshActualScreenSizeAsync()
    {
        var (code, outText) = await RunAdbAsync($"-s {_currentSerial} shell wm size", 3000);
        if (code == 0 && !string.IsNullOrWhiteSpace(outText))
        {
            // e.g. "Physical size: 1920x1080"
            var match = System.Text.RegularExpressions.Regex.Match(outText, @"(\d+)x(\d+)");
            if (match.Success &&
                int.TryParse(match.Groups[1].Value, out int w) &&
                int.TryParse(match.Groups[2].Value, out int h))
            {
                _screenWidth = w;
                _screenHeight = h;
            }
        }
    }

    private async Task<string?> FindEmulatorSerialAsync()
    {
        var (code, output) = await RunAdbAsync("devices", 4000);
        if (code != 0) return null;
        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) && line.Contains("\tdevice"))
            {
                return line.Split('\t')[0].Trim();
            }
        }
        return null;
    }

    private void StartProcessMonitorLoop()
    {
        Task.Run(async () =>
        {
            while (State == EngineState.Running)
            {
                await Task.Delay(2500);
                if (!IsQemuRunning())
                {
                    SetState(EngineState.Stopped, "Engine stopped");
                    break;
                }
            }
        });
    }

    private void SetState(EngineState newState, string status)
    {
        State = newState;
        StateChanged?.Invoke(newState, status);
    }

    private void Log(string message) => LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");

    public static string NormalizeDnsServers(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var parts = raw
            .Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4);

        return string.Join(",", parts);
    }

    public void Dispose()
    {
        _bootCts?.Cancel();
        _bootCts?.Dispose();
    }
}
