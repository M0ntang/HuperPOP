using System.Globalization;
using System.Windows.Media;
using HuperPOP.Win32.Native;
using Microsoft.Win32;

namespace HuperPOP.Win32.Appearance;

public sealed record FluentThemeColors(
    bool IsDarkMode,
    Color AccentColor,
    uint FocusBorderColorRef,
    uint UnfocusedBorderColorRef);

/// <summary>
/// Integrates Windows 11 Fluent Design (DWM Acrylic backdrop, rounded corners, dark/light theme,
/// system AccentColor sync, and crisp native DWMWA_BORDER_COLOR on the focused window).
/// </summary>
public static class DwmFluentStyler
{
    public static FluentThemeColors ReadSystemTheme(
        bool useSystemAccent,
        string customAccentHex)
    {
        bool isDark = true;
        Color accent = ParseHexColor(customAccentHex, Color.FromRgb(0x60, 0xCD, 0xFF));

        try
        {
            using var personalize = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (personalize?.GetValue("AppsUseLightTheme") is int lightVal)
            {
                isDark = lightVal == 0;
            }

            if (useSystemAccent)
            {
                using var dwmKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
                if (dwmKey?.GetValue("ColorizationColor") is int argb)
                {
                    byte r = (byte)((argb >> 16) & 0xFF);
                    byte g = (byte)((argb >> 8) & 0xFF);
                    byte b = (byte)(argb & 0xFF);
                    accent = isDark ? LightenForDarkMode(Color.FromRgb(r, g, b)) : Color.FromRgb(r, g, b);
                }
            }
        }
        catch
        {
            // Fall back to safe Fluent defaults.
        }

        uint focusRef = ToColorRef(accent);
        return new FluentThemeColors(isDark, accent, focusRef, Win32Constants.DWMWA_COLOR_DEFAULT);
    }

    public static void ApplyFluentAcrylicWindow(nint hwnd, bool isDark, uint? borderColorRef = null)
    {
        if (hwnd == 0)
        {
            return;
        }

        int darkVal = isDark ? 1 : 0;
        DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

        uint corner = Win32Constants.DWMWCP_ROUND;
        DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(uint));

        uint backdrop = Win32Constants.DWMSBT_TRANSIENTWINDOW;
        DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(uint));

        if (borderColorRef is uint border)
        {
            DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_BORDER_COLOR, ref border, sizeof(uint));
        }
    }

    public static void SetWindowBorderColor(nint hwnd, uint colorRef)
    {
        if (hwnd != 0 && User32.IsWindow(hwnd))
        {
            DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_BORDER_COLOR, ref colorRef, sizeof(uint));
        }
    }

    public static void ResetWindowBorderColor(nint hwnd) =>
        SetWindowBorderColor(hwnd, Win32Constants.DWMWA_COLOR_DEFAULT);

    public static void SetWindowCornerPreference(nint hwnd, uint cornerPreference)
    {
        if (hwnd != 0 && User32.IsWindow(hwnd))
        {
            DwmApi.DwmSetWindowAttribute(hwnd, Win32Constants.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(uint));
        }
    }

    public static void ResetWindowCornerPreference(nint hwnd) =>
        SetWindowCornerPreference(hwnd, Win32Constants.DWMWCP_DEFAULT);

    public static uint ToColorRef(Color c) =>
        (uint)(c.R | (c.G << 8) | (c.B << 16));

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        string clean = hex.Trim().TrimStart('#');
        if (clean.Length == 6 && uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        }

        return fallback;
    }

    private static Color LightenForDarkMode(Color c)
    {
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        if (lum >= 0.45)
        {
            return c;
        }

        return Color.FromRgb(
            (byte)Math.Min(255, c.R + 60),
            (byte)Math.Min(255, c.G + 60),
            (byte)Math.Min(255, c.B + 60));
    }
}
