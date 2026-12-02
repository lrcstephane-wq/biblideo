using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Biblideo.App.Services;

internal static class WindowAppearance
{
    internal static void ApplyDarkTitleBar(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var enabled = 1;
        var handle = new WindowInteropHelper(window).Handle;
        if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
