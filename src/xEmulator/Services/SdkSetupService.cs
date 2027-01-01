using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Xml.Linq;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class SdkPackageRemote
{
    public string Id { get; init; } = string.Empty;
    public string PackagePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string ChecksumType { get; init; } = string.Empty;
    public string ChecksumValue { get; init; } = string.Empty;
    public string TargetRelativeDir { get; init; } = string.Empty;
    public string ExpectedArchiveTopFolder { get; init; } = string.Empty;
    public bool IsPs16k { get; init; }
    public bool IsSystemImage { get; init; }
}

public sealed class SdkSetupStatus
{
    public bool PlatformToolsInstalled { get; set; }
    public string PlatformToolsVersion { get; set; } = string.Empty;
    public string PlatformToolsLatestVersion { get; set; } = string.Empty;
    public bool PlatformToolsUpdateAvailable { get; set; }

    public bool EmulatorInstalled { get; set; }
    public string EmulatorVersion { get; set; } = string.Empty;
    public string EmulatorLatestVersion { get; set; } = string.Empty;
    public bool EmulatorUpdateAvailable { get; set; }

    public bool SystemImageInstalled { get; set; }
    public bool SystemImageIsPs16k { get; set; }
    public bool HasStandard4KbImageInstalled { get; set; }
    public string SystemImagePath { get; set; } = string.Empty;
    public string SystemImageVersion { get; set; } = string.Empty;
    public string SystemImageLatestId { get; set; } = string.Empty;
    public string SystemImageLatestVersion { get; set; } = string.Empty;
    public bool SystemImageUpdateAvailable { get; set; }

    public bool AvdExists { get; set; }
    public bool WhpxReady { get; set; }

    public bool MissingRequiredComponents => !PlatformToolsInstalled || !EmulatorInstalled || !SystemImageInstalled;
    public bool AnyUpdateAvailable => PlatformToolsUpdateAvailable || EmulatorUpdateAvailable || SystemImageUpdateAvailable;

    public SdkPackageRemote? RemotePlatformTools { get; set; }
    public SdkPackageRemote? RemoteEmulator { get; set; }
    public SdkPackageRemote? RemoteSystemImage { get; set; }
}

public sealed class SdkSetupProgress
{
    public string Stage { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public double Percent { get; init; }
    public bool IsIndeterminate { get; init; }
    public bool IsCompleted { get; init; }
    public bool IsError { get; init; }
}

public sealed class SdkSetupService
{
    private const string RepoBaseUrl = "https://dl.google.com/android/repository/";
    private const string RepoXmlUrl = RepoBaseUrl + "repository2-3.xml";
    private const string PlayStoreSysImgBaseUrl = RepoBaseUrl + "sys-img/google_apis_playstore/";
    private const string PlayStoreSysImgXmlUrl = PlayStoreSysImgBaseUrl + "sys-img2-3.xml";

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly AndroidSdkService _sdkService;
    private readonly HardwareService _hardwareService;

    public SdkSetupService(AndroidSdkService sdkService, HardwareService hardwareService)
    {
        _sdkService = sdkService;
        _hardwareService = hardwareService;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("xEmulator/1.1 (Windows; Android SDK Auto-Setup)");
        return client;
    }

    public SdkSetupStatus InspectLocal(AppSettings settings, bool whpxReady)
    {
        var sdkPath = settings.AndroidSdkPath;
        var ptExe = _sdkService.GetAdbExe(sdkPath);
        var emuExe = _sdkService.GetEmulatorExe(sdkPath);

        bool ptOk = File.Exists(ptExe);
        bool emuOk = File.Exists(emuExe);

        var bestImg = _sdkService.FindBestGamingSystemImageInfo(sdkPath, settings.PreferStandard4KbImage);
        var best4Kb = _sdkService.FindBestGamingSystemImageInfo(sdkPath, preferStandard4Kb: true);

        return new SdkSetupStatus
        {
            PlatformToolsInstalled = ptOk,
            PlatformToolsVersion = ptOk ? AndroidSdkService.ReadPackageRevision(Path.Combine(sdkPath, "platform-tools")) : string.Empty,
            EmulatorInstalled = emuOk,
            EmulatorVersion = emuOk ? AndroidSdkService.ReadPackageRevision(Path.Combine(sdkPath, "emulator")) : string.Empty,
            SystemImageInstalled = bestImg != null,
            SystemImageIsPs16k = bestImg?.IsPs16k ?? false,
            HasStandard4KbImageInstalled = best4Kb != null && !best4Kb.IsPs16k,
            SystemImagePath = bestImg?.RelativeDir ?? string.Empty,
            SystemImageVersion = bestImg != null ? $"{bestImg.ApiLabel} ({(bestImg.IsPs16k ? "16KB" : "4KB")})" : string.Empty,
            AvdExists = _sdkService.AvdExists(settings.AvdName),
            WhpxReady = whpxReady
        };
    }

    public async Task<SdkSetupStatus> CheckRemoteUpdatesAsync(AppSettings settings, bool whpxReady, CancellationToken ct = default)
    {
        var status = InspectLocal(settings, whpxReady);

        using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        shortCts.CancelAfter(TimeSpan.FromSeconds(25));

        var repoXml = await Http.GetStringAsync(RepoXmlUrl, shortCts.Token);
        var repoDoc = XDocument.Parse(repoXml);

        status.RemotePlatformTools = ParseLatestRepoPackage(repoDoc, "platform-tools", "Platform-Tools (ADB)", "platform-tools", "platform-tools");
        status.RemoteEmulator = ParseLatestRepoPackage(repoDoc, "emulator", "Android Emulator", "emulator", "emulator");

        var sysXml = await Http.GetStringAsync(PlayStoreSysImgXmlUrl, shortCts.Token);
        var sysDoc = XDocument.Parse(sysXml);
        status.RemoteSystemImage = ParseLatestPlayStoreSystemImage(sysDoc, settings.PreferStandard4KbImage);

        if (status.RemotePlatformTools != null)
        {
            status.PlatformToolsLatestVersion = status.RemotePlatformTools.Version;
            status.PlatformToolsUpdateAvailable = !status.PlatformToolsInstalled ||
                CompareVersions(status.RemotePlatformTools.Version, status.PlatformToolsVersion) > 0;
        }

        if (status.RemoteEmulator != null)
        {
            status.EmulatorLatestVersion = status.RemoteEmulator.Version;
            status.EmulatorUpdateAvailable = !status.EmulatorInstalled ||
                CompareVersions(status.RemoteEmulator.Version, status.EmulatorVersion) > 0;
        }

        if (status.RemoteSystemImage != null)
        {
            status.SystemImageLatestId = status.RemoteSystemImage.PackagePath;
            status.SystemImageLatestVersion = status.RemoteSystemImage.Version;
            bool missing4Kb = settings.PreferStandard4KbImage && !status.HasStandard4KbImageInstalled;
            status.SystemImageUpdateAvailable = !status.SystemImageInstalled || missing4Kb;
        }

        return status;
    }

    public async Task<(bool Success, string Message, SdkSetupStatus Status)> InstallOrUpdateAsync(
        AppSettings settings,
        HardwareInfo hw,
        bool missingOnly,
        bool includeSystemImage,
        IProgress<SdkSetupProgress> progress,
        Action<string>? log,
        CancellationToken ct = default)
    {
        var sdkPath = string.IsNullOrWhiteSpace(settings.AndroidSdkPath)
            ? SettingsService.DetectAndroidSdkPath()
            : settings.AndroidSdkPath;
        settings.AndroidSdkPath = sdkPath;

        SdkSetupStatus status;
        try
        {
            progress.Report(new SdkSetupProgress
            {
                Stage = "Checking Google Android SDK Repository...",
                Detail = "Resolving latest stable emulator, platform-tools, and Play Store image...",
                IsIndeterminate = true
            });

            status = await CheckRemoteUpdatesAsync(settings, hw.WhpxReady, ct);
        }
        catch (OperationCanceledException)
        {
            return (false, "Setup canceled.", InspectLocal(settings, hw.WhpxReady));
        }
        catch (Exception ex)
        {
            var msg = $"Could not reach Google Android SDK repository: {ex.Message}";
            log?.Invoke($"[SETUP] {msg}");
            progress.Report(new SdkSetupProgress { Stage = "Setup Failed", Detail = msg, IsError = true });
            return (false, msg, InspectLocal(settings, hw.WhpxReady));
        }

        var queue = new List<SdkPackageRemote>();

        bool needPt = missingOnly ? !status.PlatformToolsInstalled : status.PlatformToolsUpdateAvailable;
        bool needEmu = missingOnly ? !status.EmulatorInstalled : status.EmulatorUpdateAvailable;
        bool needImg = includeSystemImage && (missingOnly ? !status.SystemImageInstalled : status.SystemImageUpdateAvailable);

        if (needPt && status.RemotePlatformTools != null) queue.Add(status.RemotePlatformTools);
        if (needEmu && status.RemoteEmulator != null) queue.Add(status.RemoteEmulator);
        if (needImg && status.RemoteSystemImage != null) queue.Add(status.RemoteSystemImage);

        if (queue.Count == 0)
        {
            // Still ensure GPU pin and AVD exist!
            FinishPostInstallConfiguration(settings, hw, log);
            var finalLocal = InspectLocal(settings, hw.WhpxReady);
            progress.Report(new SdkSetupProgress
            {
                Stage = "Everything is up to date",
                Detail = "Android SDK, emulator, and gaming AVD are ready.",
                Percent = 100,
                IsCompleted = true
            });
            return (true, "All required Android SDK components are already installed and ready.", finalLocal);
        }

        // Prevent overwriting emulator binaries while QEMU is actively running
        if (queue.Any(p => p.Id == "emulator") && IsQemuRunning())
        {
            var msg = "Stop the running Android Emulator before updating emulator binaries.";
            progress.Report(new SdkSetupProgress { Stage = "Stop Engine First", Detail = msg, IsError = true });
            return (false, msg, status);
        }

        // Check disk space (download + extracted headroom)
        long totalDownloadBytes = queue.Sum(q => q.SizeBytes);
        long requiredBytes = Math.Max(totalDownloadBytes * 3L, 2L * 1024 * 1024 * 1024);
        try
        {
            Directory.CreateDirectory(sdkPath);
            var root = Path.GetPathRoot(Path.GetFullPath(sdkPath));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
                {
                    double needGb = Math.Round(requiredBytes / (1024.0 * 1024 * 1024), 1);
                    double freeGb = Math.Round(drive.AvailableFreeSpace / (1024.0 * 1024 * 1024), 1);
                    var msg = $"Not enough free disk space on {root} (need ~{needGb:0.0} GB, have {freeGb:0.0} GB).";
                    progress.Report(new SdkSetupProgress { Stage = "Low Disk Space", Detail = msg, IsError = true });
                    return (false, msg, status);
                }
            }
        }
        catch { }

        var stagingRoot = Path.Combine(sdkPath, ".xemulator_staging");
        try
        {
            Directory.CreateDirectory(stagingRoot);

            for (int i = 0; i < queue.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var pkg = queue[i];
                double sliceStart = i * (100.0 / queue.Count);
                double sliceWidth = 100.0 / queue.Count;

                var zipPath = Path.Combine(stagingRoot, $"{pkg.Id.Replace(';', '_')}_{Guid.NewGuid():N}.zip");
                var extractDir = Path.Combine(stagingRoot, $"extract_{Guid.NewGuid():N}");

                try
                {
                    log?.Invoke($"[SETUP] Downloading {pkg.DisplayName} ({pkg.Version}) — {FormatMb(pkg.SizeBytes)}...");
                    await DownloadFileAsync(pkg, zipPath, sliceStart, sliceWidth * 0.68, i + 1, queue.Count, progress, ct);

                    if (!string.IsNullOrWhiteSpace(pkg.ChecksumValue))
                    {
                        progress.Report(new SdkSetupProgress
                        {
                            Stage = $"[{i + 1}/{queue.Count}] Verifying {pkg.DisplayName}...",
                            Detail = $"Checking {pkg.ChecksumType.ToUpperInvariant()} integrity...",
                            Percent = sliceStart + sliceWidth * 0.72,
                            IsIndeterminate = true
                        });

                        bool hashOk = await VerifyChecksumAsync(zipPath, pkg.ChecksumType, pkg.ChecksumValue, ct);
                        if (!hashOk)
                            throw new InvalidDataException($"Checksum verification failed for {pkg.DisplayName}.");
                    }

                    progress.Report(new SdkSetupProgress
                    {
                        Stage = $"[{i + 1}/{queue.Count}] Installing {pkg.DisplayName}...",
                        Detail = "Extracting archive safely into Android SDK...",
                        Percent = sliceStart + sliceWidth * 0.80,
                        IsIndeterminate = true
                    });

                    Directory.CreateDirectory(extractDir);
                    await Task.Run(() => ExtractZipSafely(zipPath, extractDir, ct), ct);

                    if (pkg.Id == "platform-tools")
                        TryStopAdbServer(sdkPath);

                    var sourceDir = ResolveExtractedSourceDir(extractDir, pkg.ExpectedArchiveTopFolder);
                    var destDir = Path.Combine(sdkPath, pkg.TargetRelativeDir);
                    await Task.Run(() => SwapDirectorySafely(sourceDir, destDir, stagingRoot), ct);

                    log?.Invoke($"[SETUP] Installed {pkg.DisplayName} ({pkg.Version}) → {destDir}");
                }
                finally
                {
                    TryDeleteFile(zipPath);
                    TryDeleteDirectory(extractDir);
                }
            }

            progress.Report(new SdkSetupProgress
            {
                Stage = "Applying gaming optimizations...",
                Detail = "Pinning High-Performance GPU and configuring gaming AVD...",
                Percent = 96,
                IsIndeterminate = true
            });

            FinishPostInstallConfiguration(settings, hw, log);

            var updated = InspectLocal(settings, hw.WhpxReady);
            // Re-stamp latest versions so UI immediately shows "Up to date"
            updated.PlatformToolsLatestVersion = status.PlatformToolsLatestVersion;
            updated.EmulatorLatestVersion = status.EmulatorLatestVersion;
            updated.SystemImageLatestId = status.SystemImageLatestId;
            updated.SystemImageLatestVersion = status.SystemImageLatestVersion;
            updated.PlatformToolsUpdateAvailable = updated.PlatformToolsInstalled &&
                CompareVersions(updated.PlatformToolsLatestVersion, updated.PlatformToolsVersion) > 0;
            updated.EmulatorUpdateAvailable = updated.EmulatorInstalled &&
                CompareVersions(updated.EmulatorLatestVersion, updated.EmulatorVersion) > 0;
            updated.SystemImageUpdateAvailable = !updated.SystemImageInstalled ||
                (settings.PreferStandard4KbImage && !updated.HasStandard4KbImageInstalled);

            var summary = $"Installed {queue.Count} SDK component(s) successfully. Ready to play!";
            progress.Report(new SdkSetupProgress
            {
                Stage = "Setup Complete",
                Detail = summary,
                Percent = 100,
                IsCompleted = true
            });
            log?.Invoke($"[SETUP] {summary}");
            return (true, summary, updated);
        }
        catch (OperationCanceledException)
        {
            log?.Invoke("[SETUP] SDK setup canceled by user.");
            progress.Report(new SdkSetupProgress { Stage = "Canceled", Detail = "SDK download canceled.", IsError = true });
            return (false, "SDK setup was canceled.", InspectLocal(settings, hw.WhpxReady));
        }
        catch (Exception ex)
        {
            var msg = $"SDK setup failed: {ex.Message}";
            log?.Invoke($"[SETUP] {msg}");
            progress.Report(new SdkSetupProgress { Stage = "Setup Failed", Detail = msg, IsError = true });
            return (false, msg, InspectLocal(settings, hw.WhpxReady));
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    public static (bool Started, string Message) LaunchEnableWhpxElevated()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dism.exe",
                Arguments = "/online /enable-feature /featurename:HypervisorPlatform /all /norestart",
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return (true, "Opened Windows Hypervisor Platform (WHPX) installer prompt. After it finishes, restart your PC and re-check hardware.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not start WHPX enablement: {ex.Message}");
        }
    }

    private void FinishPostInstallConfiguration(AppSettings settings, HardwareInfo hw, Action<string>? log)
    {
        if (hw.HasNvidiaGpu || hw.GpuCount > 1)
        {
            var (gpuOk, gpuMsg) = _hardwareService.ApplyHighPerformanceGpuPreference(settings.AndroidSdkPath);
            log?.Invoke($"[GPU] {gpuMsg}");
        }

        // Only auto-create the AVD if it doesn't exist yet (never silently switch an existing AVD's OS image)
        if (!_sdkService.AvdExists(settings.AvdName))
        {
            if (settings.CpuCores <= 0 || settings.CpuCores > hw.PhysicalCores)
                settings.CpuCores = hw.RecommendedCpuCores;
            if (settings.RamMb <= 0)
                settings.RamMb = hw.RecommendedRamMb;

            var (avdOk, avdMsg) = _sdkService.EnsureOrTuneGamingAvd(settings, hw.PhysicalCores, hw.MonitorRefreshRateHz);
            log?.Invoke($"[AVD] {avdMsg}");
        }
    }

    private static async Task DownloadFileAsync(
        SdkPackageRemote pkg,
        string destZipPath,
        double basePercent,
        double percentSpan,
        int itemIndex,
        int totalItems,
        IProgress<SdkSetupProgress> progress,
        CancellationToken ct)
    {
        using var resp = await Http.GetAsync(pkg.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? pkg.SizeBytes;
        long readBytes = 0;
        var buffer = new byte[128 * 1024];
        var sw = Stopwatch.StartNew();
        long lastReportMs = -500;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(destZipPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);

        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            readBytes += n;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (elapsedMs - lastReportMs >= 150 || (totalBytes > 0 && readBytes >= totalBytes))
            {
                lastReportMs = elapsedMs;
                double mbps = elapsedMs > 100 ? (readBytes / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                double frac = totalBytes > 0 ? Math.Clamp((double)readBytes / totalBytes, 0, 1) : 0;
                string eta = (mbps > 0.1 && totalBytes > readBytes)
                    ? $" • ~{Math.Max(1, (int)Math.Round(((totalBytes - readBytes) / (1024.0 * 1024.0)) / mbps))}s left"
                    : string.Empty;

                progress.Report(new SdkSetupProgress
                {
                    Stage = $"[{itemIndex}/{totalItems}] Downloading {pkg.DisplayName} ({pkg.Version})",
                    Detail = totalBytes > 0
                        ? $"{FormatMb(readBytes)} / {FormatMb(totalBytes)} ({mbps:0.0} MB/s{eta})"
                        : $"{FormatMb(readBytes)} ({mbps:0.0} MB/s)",
                    Percent = basePercent + frac * percentSpan,
                    IsIndeterminate = totalBytes <= 0
                });
            }
        }
    }

    private static async Task<bool> VerifyChecksumAsync(string filePath, string type, string expectedHex, CancellationToken ct)
    {
        string actualHex;
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        if (type.Equals("sha256", StringComparison.OrdinalIgnoreCase))
        {
            var hash = await SHA256.HashDataAsync(fs, ct);
            actualHex = Convert.ToHexString(hash);
        }
        else if (type.Equals("sha1", StringComparison.OrdinalIgnoreCase))
        {
            var hash = await SHA1.HashDataAsync(fs, ct);
            actualHex = Convert.ToHexString(hash);
        }
        else
        {
            return true;
        }
        return actualHex.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void ExtractZipSafely(string zipPath, string destDir, CancellationToken ct)
    {
        string fullDestRoot = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.FullName)) continue;

            var targetPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!targetPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Refusing unsafe zip entry path: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static string ResolveExtractedSourceDir(string extractDir, string expectedTopFolder)
    {
        var candidate = Path.Combine(extractDir, expectedTopFolder);
        if (Directory.Exists(candidate)) return candidate;

        var dirs = Directory.GetDirectories(extractDir);
        var files = Directory.GetFiles(extractDir);
        if (dirs.Length == 1 && files.Length == 0)
            return dirs[0];

        return extractDir;
    }

    private static void SwapDirectorySafely(string sourceDir, string destDir, string stagingRoot)
    {
        var parent = Path.GetDirectoryName(destDir);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        string? backupDir = null;
        if (Directory.Exists(destDir))
        {
            backupDir = Path.Combine(stagingRoot, $"backup_{Guid.NewGuid():N}");
            Directory.Move(destDir, backupDir);
        }

        try
        {
            Directory.Move(sourceDir, destDir);
            if (backupDir != null)
                TryDeleteDirectory(backupDir);
        }
        catch
        {
            if (backupDir != null && Directory.Exists(backupDir) && !Directory.Exists(destDir))
            {
                try { Directory.Move(backupDir, destDir); } catch { }
            }
            throw;
        }
    }

    private static SdkPackageRemote? ParseLatestRepoPackage(
        XDocument doc,
        string packagePath,
        string displayName,
        string targetRelativeDir,
        string expectedTopFolder)
    {
        var pkg = doc.Descendants()
            .Where(e => e.Name.LocalName == "remotePackage" &&
                        string.Equals((string?)e.Attribute("path"), packagePath, StringComparison.OrdinalIgnoreCase))
            .Where(e => string.Equals((string?)e.Elements().FirstOrDefault(x => x.Name.LocalName == "channelRef")?.Attribute("ref"), "channel-0", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => ParseRevisionTuple(e.Elements().FirstOrDefault(x => x.Name.LocalName == "revision")))
            .FirstOrDefault();

        if (pkg == null) return null;

        var archive = pkg.Descendants()
            .Where(e => e.Name.LocalName == "archive")
            .FirstOrDefault(a =>
            {
                var os = a.Elements().FirstOrDefault(x => x.Name.LocalName == "host-os")?.Value;
                return string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);
            });

        if (archive == null) return null;

        var complete = archive.Elements().FirstOrDefault(x => x.Name.LocalName == "complete");
        var urlRaw = complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "url")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(urlRaw)) return null;

        var fullUrl = urlRaw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? urlRaw : RepoBaseUrl + urlRaw;
        long.TryParse(complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "size")?.Value, out long size);
        var checksumElem = complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "checksum");
        var rev = FormatRevision(pkg.Elements().FirstOrDefault(x => x.Name.LocalName == "revision"));

        return new SdkPackageRemote
        {
            Id = packagePath,
            PackagePath = packagePath,
            DisplayName = displayName,
            Version = rev,
            DownloadUrl = fullUrl,
            SizeBytes = size,
            ChecksumType = (string?)checksumElem?.Attribute("type") ?? "sha1",
            ChecksumValue = checksumElem?.Value?.Trim() ?? string.Empty,
            TargetRelativeDir = targetRelativeDir,
            ExpectedArchiveTopFolder = expectedTopFolder
        };
    }

    private static SdkPackageRemote? ParseLatestPlayStoreSystemImage(XDocument doc, bool preferStandard4Kb)
    {
        var candidates = doc.Descendants()
            .Where(e => e.Name.LocalName == "remotePackage")
            .Where(e =>
            {
                var ch = (string?)e.Elements().FirstOrDefault(x => x.Name.LocalName == "channelRef")?.Attribute("ref");
                return string.Equals(ch, "channel-0", StringComparison.OrdinalIgnoreCase);
            })
            .Select(e =>
            {
                var path = (string?)e.Attribute("path") ?? string.Empty;
                return (Element: e, Path: path);
            })
            .Where(x => x.Path.EndsWith(";x86_64", StringComparison.OrdinalIgnoreCase))
            .Where(x =>
            {
                var lower = x.Path.ToLowerInvariant();
                return lower.Contains("google_apis_playstore") &&
                       !lower.Contains("canary") &&
                       !lower.Contains("beta") &&
                       !lower.Contains("alpha") &&
                       !lower.Contains("preview") &&
                       !lower.Contains("wear") &&
                       !lower.Contains("tv") &&
                       !lower.Contains("automotive") &&
                       !lower.Contains("-ext");
            })
            .Select(x =>
            {
                var parts = x.Path.Split(';');
                if (parts.Length < 4) return (Valid: false, Score: (0, 0, 0, 0), Elem: x.Element, Path: x.Path, ApiDir: "", TagDir: "", IsPs16k: false);

                string apiDir = parts[1];
                string tagDir = parts[2];
                bool isPs16k = tagDir.Contains("ps16k", StringComparison.OrdinalIgnoreCase);
                var (major, minor) = AndroidSdkService.ParseApiVersion(apiDir);
                var rev = ParseRevisionTuple(x.Element.Elements().FirstOrDefault(e => e.Name.LocalName == "revision"));

                // Prefer standard 4KB page size for maximum gaming compatibility and performance.
                int pageBonus = (!preferStandard4Kb || !isPs16k) ? 1 : 0;
                return (Valid: true, Score: (pageBonus, major, minor, rev.Major * 10000 + rev.Minor * 100 + rev.Micro), Elem: x.Element, Path: x.Path, ApiDir: apiDir, TagDir: tagDir, IsPs16k: isPs16k);
            })
            .Where(x => x.Valid)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (!candidates.Valid) return null;

        var archive = candidates.Elem.Descendants()
            .Where(e => e.Name.LocalName == "archive")
            .FirstOrDefault(a =>
            {
                var os = a.Elements().FirstOrDefault(x => x.Name.LocalName == "host-os")?.Value;
                return string.IsNullOrWhiteSpace(os) || string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);
            });

        if (archive == null) return null;

        var complete = archive.Elements().FirstOrDefault(x => x.Name.LocalName == "complete");
        var urlRaw = complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "url")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(urlRaw)) return null;

        var fullUrl = urlRaw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? urlRaw : PlayStoreSysImgBaseUrl + urlRaw;
        long.TryParse(complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "size")?.Value, out long size);
        var checksumElem = complete?.Elements().FirstOrDefault(x => x.Name.LocalName == "checksum");
        var revStr = FormatRevision(candidates.Elem.Elements().FirstOrDefault(x => x.Name.LocalName == "revision"));

        return new SdkPackageRemote
        {
            Id = "system-image",
            PackagePath = candidates.Path,
            DisplayName = $"Google Play Store Image ({candidates.ApiDir}{(candidates.IsPs16k ? " 16KB" : " 4KB")})",
            Version = $"{candidates.ApiDir} r{revStr} ({(candidates.IsPs16k ? "16KB" : "4KB")})",
            DownloadUrl = fullUrl,
            SizeBytes = size,
            ChecksumType = (string?)checksumElem?.Attribute("type") ?? "sha1",
            ChecksumValue = checksumElem?.Value?.Trim() ?? string.Empty,
            TargetRelativeDir = Path.Combine("system-images", candidates.ApiDir, candidates.TagDir, "x86_64"),
            ExpectedArchiveTopFolder = "x86_64",
            IsPs16k = candidates.IsPs16k,
            IsSystemImage = true
        };
    }

    private static (int Major, int Minor, int Micro) ParseRevisionTuple(XElement? rev)
    {
        if (rev == null) return (0, 0, 0);
        int.TryParse(rev.Elements().FirstOrDefault(x => x.Name.LocalName == "major")?.Value, out int maj);
        int.TryParse(rev.Elements().FirstOrDefault(x => x.Name.LocalName == "minor")?.Value, out int min);
        int.TryParse(rev.Elements().FirstOrDefault(x => x.Name.LocalName == "micro")?.Value, out int mic);
        return (maj, min, mic);
    }

    private static string FormatRevision(XElement? rev)
    {
        var (maj, min, mic) = ParseRevisionTuple(rev);
        if (min == 0 && mic == 0) return maj.ToString();
        if (mic == 0) return $"{maj}.{min}";
        return $"{maj}.{min}.{mic}";
    }

    private static int CompareVersions(string a, string b)
    {
        static int[] ParseParts(string s)
        {
            var numParts = s.Split(new[] { '.', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Take(3)
                .Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int v) ? v : 0)
                .ToArray();
            var arr = new int[3];
            Array.Copy(numParts, arr, Math.Min(3, numParts.Length));
            return arr;
        }

        var pa = ParseParts(a);
        var pb = ParseParts(b);
        for (int i = 0; i < 3; i++)
        {
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        }
        return 0;
    }

    private static void TryStopAdbServer(string sdkPath)
    {
        try
        {
            var adb = Path.Combine(sdkPath, "platform-tools", "adb.exe");
            if (!File.Exists(adb)) return;
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = adb,
                Arguments = "kill-server",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(3000);
        }
        catch { }
    }

    private static bool IsQemuRunning()
    {
        try { return Process.GetProcessesByName("qemu-system-x86_64").Length > 0; }
        catch { return false; }
    }

    private static string FormatMb(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 1024.0 ? $"{mb / 1024.0:0.00} GB" : $"{mb:0.0} MB";
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
