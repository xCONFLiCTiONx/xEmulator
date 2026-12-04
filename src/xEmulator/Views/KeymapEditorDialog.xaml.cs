using System.Windows;
using System.Windows.Controls;
using xEmulator.Models;
using xEmulator.Services;

namespace xEmulator.Views;

public partial class KeymapEditorDialog : Window
{
    public KeyBindingEntry ResultBinding { get; private set; }

    public KeymapEditorDialog(KeyBindingEntry? existing = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Win32Native.ApplyDarkWindowChrome(this);
        Loaded += (_, _) => Win32Native.ClampWindowToWorkArea(this);

        ResultBinding = existing != null
            ? new KeyBindingEntry
            {
                KeyName = existing.KeyName,
                Label = existing.Label,
                ActionType = existing.ActionType,
                NormX = existing.NormX,
                NormY = existing.NormY
            }
            : new KeyBindingEntry();

        KeyBox.Text = ResultBinding.KeyName;
        LabelBox.Text = ResultBinding.Label;
        ActionCombo.SelectedIndex = (int)ResultBinding.ActionType;
        XSlider.Value = Math.Clamp(ResultBinding.NormX * 100.0, 5, 95);
        YSlider.Value = Math.Clamp(ResultBinding.NormY * 100.0, 5, 95);
        UpdateLabels();
    }

    private void CoordSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void UpdateLabels()
    {
        if (XLabel != null) XLabel.Text = $"Horizontal X: {(int)XSlider.Value}%";
        if (YLabel != null) YLabel.Text = $"Vertical Y: {(int)YSlider.Value}%";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var key = KeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            DarkDialogWindow.ShowInfo(this, "Missing Key", "Please enter a keyboard key name (for example: Space, E, Q, R, F).");
            return;
        }

        ResultBinding.KeyName = key;
        ResultBinding.Label = string.IsNullOrWhiteSpace(LabelBox.Text) ? $"{key} Action" : LabelBox.Text.Trim();
        ResultBinding.ActionType = (KeyActionType)Math.Max(0, ActionCombo.SelectedIndex);
        ResultBinding.NormX = Math.Round(XSlider.Value / 100.0, 2);
        ResultBinding.NormY = Math.Round(YSlider.Value / 100.0, 2);

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
