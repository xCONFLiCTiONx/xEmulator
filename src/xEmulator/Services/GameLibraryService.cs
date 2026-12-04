using System.Globalization;
using xEmulator.Models;

namespace xEmulator.Services;

public sealed class GameLibraryService
{
    private readonly EmulatorEngineService _engine;

    private static readonly string[] Palette =
    {
        "#F38020", "#FAAD3F", "#22C55E", "#38BDF8", "#A78BFA", "#F472B6", "#FB7185", "#34D399"
    };

    public GameLibraryService(EmulatorEngineService engine)
    {
        _engine = engine;
    }

    public async Task<List<GameEntry>> LoadInstalledGamesAsync(AppSettings settings)
    {
        var items = new List<GameEntry>
        {
            new GameEntry
            {
                PackageName = "com.android.vending",
                DisplayName = "Google Play Store",
                Category = "Store",
                IsSystemApp = true,
                AccentHex = "#22C55E",
                IsFavorite = settings.FavoritePackages.Contains("com.android.vending")
            }
        };

        if (_engine.State != EngineState.Running)
        {
            // Return cached/custom games plus Play Store so launcher is always populated
            foreach (var pkg in settings.CustomGamePackages.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (pkg.Equals("com.android.vending", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(BuildEntry(pkg, settings));
            }
            return items;
        }

        // Query third-party installed packages
        var (code, output) = await _engine.RunAdbAsync($"-s {_engine.ActiveSerial} shell pm list packages -3", 10000);
        if (code == 0 && !string.IsNullOrWhiteSpace(output))
        {
            var packages = output
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Replace("package:", "", StringComparison.OrdinalIgnoreCase).Trim())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p)
                .ToList();

            foreach (var pkg in packages)
            {
                items.Add(BuildEntry(pkg, settings));
                if (!settings.CustomGamePackages.Contains(pkg, StringComparer.OrdinalIgnoreCase))
                    settings.CustomGamePackages.Add(pkg);
            }
        }

        return items
            .OrderByDescending(g => g.IsFavorite)
            .ThenBy(g => g.IsSystemApp ? 1 : 0)
            .ThenBy(g => g.DisplayName)
            .ToList();
    }

    private static GameEntry BuildEntry(string packageName, AppSettings settings)
    {
        var hash = Math.Abs(packageName.GetHashCode());
        return new GameEntry
        {
            PackageName = packageName,
            DisplayName = FormatFriendlyName(packageName),
            Category = "Installed Game / App",
            IsSystemApp = false,
            AccentHex = Palette[hash % Palette.Length],
            IsFavorite = settings.FavoritePackages.Contains(packageName, StringComparer.OrdinalIgnoreCase)
        };
    }

    public static string FormatFriendlyName(string packageName)
    {
        if (packageName.Equals("com.android.vending", StringComparison.OrdinalIgnoreCase))
            return "Google Play Store";

        var segments = packageName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return packageName;

        // Skip generic prefixes like com, org, net, io, android, game, games, app
        var raw = segments[^1];
        if ((raw.Equals("android", StringComparison.OrdinalIgnoreCase) ||
             raw.Equals("game", StringComparison.OrdinalIgnoreCase) ||
             raw.Equals("app", StringComparison.OrdinalIgnoreCase) ||
             raw.Equals("client", StringComparison.OrdinalIgnoreCase)) && segments.Length >= 2)
        {
            raw = segments[^2];
        }

        var cleaned = raw.Replace('_', ' ').Replace('-', ' ');
        // Insert spaces before camelCase capitals
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, "([a-z])([A-Z])", "$1 $2");
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(cleaned.ToLowerInvariant());
    }
}
