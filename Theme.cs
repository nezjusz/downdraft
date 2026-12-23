using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

static class Theme
{
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public static void Apply(Window window)
    {
        var personalize = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
        bool dark = personalize is int && (int)personalize == 0;
        bool contrast = SystemParameters.HighContrast;

        // Windows stores 8 shades of the accent colour; Fluent uses a light one on dark and a dark one on light.
        var palette = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
        int i = dark ? 4 : 16;
        var accent = palette != null && palette.Length >= 32 ? Color.FromRgb(palette[i], palette[i + 1], palette[i + 2])
            : dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);

        Brush(window, "Text", contrast ? SystemColors.WindowTextColor : dark ? Colors.White : Color.FromArgb(0xE4, 0, 0, 0));
        Brush(window, "Subtle", contrast ? SystemColors.WindowTextColor : dark ? Color.FromArgb(0xC5, 255, 255, 255) : Color.FromArgb(0x9E, 0, 0, 0));
        Brush(window, "Card", contrast ? SystemColors.WindowColor : dark ? Color.FromArgb(0x0D, 255, 255, 255) : Color.FromArgb(0xB3, 255, 255, 255));
        Brush(window, "Stroke", contrast ? SystemColors.WindowTextColor : dark ? Color.FromArgb(0x19, 0, 0, 0) : Color.FromArgb(0x0F, 0, 0, 0));
        Brush(window, "Layer", contrast ? SystemColors.WindowColor : dark ? Color.FromArgb(0x4C, 0x3A, 0x3A, 0x3A) : Color.FromArgb(0x80, 255, 255, 255));
        Brush(window, "Hover", contrast ? SystemColors.ControlColor : dark ? Color.FromArgb(0x0F, 255, 255, 255) : Color.FromArgb(0x09, 0, 0, 0));
        Brush(window, "Error", contrast ? SystemColors.WindowTextColor : dark ? Color.FromRgb(0xFF, 0x99, 0xA4) : Color.FromRgb(0xC4, 0x2B, 0x1C));
        Brush(window, "Accent", contrast ? SystemColors.HighlightColor : accent);
        Brush(window, "OnAccent", contrast ? SystemColors.HighlightTextColor : dark ? Colors.Black : Colors.White);

        var source = (HwndSource)PresentationSource.FromVisual(window);
        int darkFlag = dark ? 1 : 0, mica = 2;
        DwmSetWindowAttribute(source.Handle, 20, ref darkFlag, 4);
        // Mica needs Windows 11 22H2; anywhere else use a plain background.
        if (!contrast && DwmSetWindowAttribute(source.Handle, 38, ref mica, 4) == 0)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            Brush(window, "Base", Colors.Transparent);
        }
        else Brush(window, "Base", contrast ? SystemColors.WindowColor : dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));
    }

    static void Brush(Window window, string key, Color color) { window.Resources[key] = new SolidColorBrush(color); }
}
