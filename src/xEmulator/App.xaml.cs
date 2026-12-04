using System.Windows;
using System.Windows.Input;

namespace xEmulator;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(
            typeof(FrameworkElement),
            UIElement.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler((s, _) =>
            {
                if (s is FrameworkElement fe && fe.FocusVisualStyle != null)
                {
                    fe.FocusVisualStyle = null;
                }
            }),
            handledEventsToo: true);

        base.OnStartup(e);
    }
}
