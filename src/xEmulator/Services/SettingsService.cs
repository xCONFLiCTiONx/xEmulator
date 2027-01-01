using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string SettingsDirectory { get; }
    public string SettingsFilePath { get; }

    public SettingsService()
    {
        SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "xEmulator");
        SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");
    }

    public AppSettings Load()
    {
        AppSettings settings;
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            else
            {
                settings = new AppSettings();
            }
        }
        catch
        {
            settings = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(settings.AndroidSdkPath) || !Directory.Exists(settings.AndroidSdkPath))
        {
            settings.AndroidSdkPath = DetectAndroidSdkPath();
        }

        if (settings.KeymapProfiles.Count == 0)
        {
            settings.KeymapProfiles.Add(new KeymapProfile());
        }

        // One-time migration to schema v2 (gaming performance + anti-clipping audio defaults)
        if (settings.SettingsSchemaVersion < 2)
        {
            if (string.IsNullOrWhiteSpace(settings.AudioBackend) ||
                settings.AudioBackend.Equals("winwave", StringComparison.OrdinalIgnoreCase) ||
                settings.AudioBackend.Equals("dsound", StringComparison.OrdinalIgnoreCase))
            {
                settings.AudioBackend = "winaudio";
            }

            if (settings.DefaultMediaVolume > 75)
                settings.DefaultMediaVolume = 70;

            settings.AutoSetupOnStartup = true;
            settings.PreferStandard4KbImage = true;
            settings.HighSpeedGlPipeline = true;
            settings.EnableCudaVideoDecoder = true;
            settings.EnableVulkan14 = true;
            settings.DisableAndroidAnimations = true;
            settings.EnableFixedPerformanceMode = true;
            settings.DisableAndroidUiSounds = true;
            settings.ProcessPriority = "High";
            settings.VsyncRate = "auto";
            settings.PerformanceProfile = PerformanceProfile.UltraGaming;
            settings.SettingsSchemaVersion = 2;
            try { Save(settings); } catch { }
        }
        else if (string.Equals(settings.AudioBackend, "winwave", StringComparison.OrdinalIgnoreCase))
        {
            settings.AudioBackend = "winaudio";
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(SettingsDirectory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsFilePath, json);
    }

    public static string DetectAndroidSdkPath()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
            @"C:\Android\Sdk"
        };

        foreach (var path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) &&
                File.Exists(Path.Combine(path, "emulator", "emulator.exe")))
            {
                return path;
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk");
    }
}
