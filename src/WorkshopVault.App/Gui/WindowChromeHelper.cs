using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WorkshopVault.App.Gui;

/// <summary>Applies native Windows 10/11 dark titlebar and M3 surface caption color via DwmSetWindowAttribute.</summary>
public static partial class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int DwmwaBorderColor = 34;

    // COLORREF is 0x00BBGGRR: #111318 -> 0x00181311, #E3E2E9 -> 0x00E9E2E3, #282B34 -> 0x00342B28
    private const uint M3SurfaceColorRef = 0x00181311;
    private const uint M3OnSurfaceColorRef = 0x00E9E2E3;
    private const uint M3BorderColorRef = 0x00342B28;

    public static readonly DependencyProperty UseDarkTitleBarProperty =
        DependencyProperty.RegisterAttached(
            "UseDarkTitleBar",
            typeof(bool),
            typeof(WindowChromeHelper),
            new PropertyMetadata(false, OnUseDarkTitleBarChanged));

    public static bool GetUseDarkTitleBar(DependencyObject obj) => (bool)obj.GetValue(UseDarkTitleBarProperty);
    public static void SetUseDarkTitleBar(DependencyObject obj, bool value) => obj.SetValue(UseDarkTitleBarProperty, value);

    private static void OnUseDarkTitleBarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window window) return;
        window.SourceInitialized -= OnWindowSourceInitialized;
        if (e.NewValue is true)
        {
            if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
                ApplyDarkTitleBar(window);
            else
                window.SourceInitialized += OnWindowSourceInitialized;
        }
    }

    private static void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.SourceInitialized -= OnWindowSourceInitialized;
            ApplyDarkTitleBar(window);
        }
    }

    public static void ApplyDarkTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var useDark = 1;
            var hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            if (hr != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref useDark, sizeof(int));

            var caption = M3SurfaceColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(uint));

            var text = M3OnSurfaceColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(uint));

            var border = M3BorderColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(uint));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);
}
