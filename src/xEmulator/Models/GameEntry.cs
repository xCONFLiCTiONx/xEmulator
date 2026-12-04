using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace xEmulator.Models;

public sealed class GameEntry : INotifyPropertyChanged
{
    private bool _isFavorite;
    private string _displayName = string.Empty;

    public string PackageName { get; set; } = string.Empty;

    public string DisplayName
    {
        get => _displayName;
        set { _displayName = value; OnPropertyChanged(); OnPropertyChanged(nameof(Initials)); }
    }

    public string Category { get; set; } = "Game";
    public bool IsSystemApp { get; set; }
    public string AccentHex { get; set; } = "#F38020";

    public bool IsFavorite
    {
        get => _isFavorite;
        set { _isFavorite = value; OnPropertyChanged(); }
    }

    public string Initials
    {
        get
        {
            if (string.IsNullOrWhiteSpace(DisplayName)) return "APP";
            var parts = DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
