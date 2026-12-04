namespace xEmulator.Models;

public enum KeyActionType
{
    Tap,
    SwipeUp,
    SwipeDown,
    SwipeLeft,
    SwipeRight
}

public sealed class KeyBindingEntry
{
    public string KeyName { get; set; } = "Space";
    public string Label { get; set; } = "Action / Jump";
    public KeyActionType ActionType { get; set; } = KeyActionType.Tap;
    /// <summary>Normalized 0.0 to 1.0 horizontal screen position.</summary>
    public double NormX { get; set; } = 0.85;
    /// <summary>Normalized 0.0 to 1.0 vertical screen position.</summary>
    public double NormY { get; set; } = 0.78;
}

public sealed class KeymapProfile
{
    public string Name { get; set; } = "Default Two-Thumb (WASD + Space)";
    public bool EnableWasdThumbStick { get; set; } = true;
    public double StickCenterX { get; set; } = 0.16;
    public double StickCenterY { get; set; } = 0.74;
    public double StickRadius { get; set; } = 0.09;
    public List<KeyBindingEntry> Bindings { get; set; } = new()
    {
        new KeyBindingEntry { KeyName = "Space", Label = "Primary Action / Jump", ActionType = KeyActionType.Tap, NormX = 0.86, NormY = 0.80 },
        new KeyBindingEntry { KeyName = "E", Label = "Secondary Action / Skill", ActionType = KeyActionType.Tap, NormX = 0.76, NormY = 0.70 },
        new KeyBindingEntry { KeyName = "Q", Label = "Special / Ultimate", ActionType = KeyActionType.Tap, NormX = 0.84, NormY = 0.60 },
        new KeyBindingEntry { KeyName = "R", Label = "Reload / Interact", ActionType = KeyActionType.Tap, NormX = 0.72, NormY = 0.82 }
    };
}
