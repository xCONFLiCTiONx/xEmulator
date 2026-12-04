using System.Windows;
using xEmulator.Services;

namespace xEmulator.Views;

public partial class DarkDialogWindow : Window
{
    public DarkDialogWindow(string title, string message, bool showCancel = false, string okText = "OK")
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        OkBtn.Content = okText;
        CancelBtn.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;

        SourceInitialized += (_, _) => Win32Native.ApplyDarkWindowChrome(this);
        Loaded += (_, _) => Win32Native.ClampWindowToWorkArea(this);
    }

    public static void ShowInfo(Window owner, string title, string message)
    {
        var dlg = new DarkDialogWindow(title, message, false, "OK") { Owner = owner };
        dlg.ShowDialog();
    }

    public static bool ShowConfirm(Window owner, string title, string message, string confirmText = "Confirm")
    {
        var dlg = new DarkDialogWindow(title, message, true, confirmText) { Owner = owner };
        return dlg.ShowDialog() == true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
