using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace xEmulator;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Use software rendering for the lightweight launcher UI so WPF's D3D9 dirty-rect
        // presentation cannot desync or ghost buttons when the fullscreen OpenGL/Vulkan
        // Android Emulator (qemu) is running on the GPU.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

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
