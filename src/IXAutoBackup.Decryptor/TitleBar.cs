using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace IXAutoBackup.Decryptor;

/// <summary>
/// Forces the light title bar (Windows 10 1903+ / Windows 11) so the window
/// chrome matches the light theme even when Windows itself runs in dark mode.
/// </summary>
internal static class TitleBar
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    public static void Apply(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                var light = 0; // 0 = light title bar, 1 = dark
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref light, sizeof(int));
            }
            catch
            {
                // cosmetic only
            }
        };
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
