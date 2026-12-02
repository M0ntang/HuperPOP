using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Appearance;
using HuperPOP.Win32.Native;

namespace HuperPOP.App.Views;

public static class FluentWindowHelper
{
    public static nint EnableAcrylicSurface(
        Window window,
        FluentThemeColors theme,
        bool noActivateToolWindow = false,
        bool clickThrough = false)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource src)
        {
            return 0;
        }

        src.CompositionTarget.BackgroundColor = Colors.Transparent;
        nint hwnd = src.Handle;

        long exStyle = User32.GetWindowLongPtr(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();
        if (noActivateToolWindow)
        {
            exStyle |= Win32Constants.WS_EX_TOOLWINDOW | Win32Constants.WS_EX_NOACTIVATE;
        }
        if (clickThrough)
        {
            exStyle |= Win32Constants.WS_EX_TRANSPARENT | Win32Constants.WS_EX_LAYERED | Win32Constants.WS_EX_TOOLWINDOW | Win32Constants.WS_EX_NOACTIVATE;
        }
        User32.SetWindowLongPtr(hwnd, Win32Constants.GWL_EXSTYLE, (nint)exStyle);

        if (!clickThrough)
        {
            DwmFluentStyler.ApplyFluentAcrylicWindow(hwnd, theme.IsDarkMode, DwmFluentStyler.ToColorRef(theme.AccentColor));
        }

        return hwnd;
    }

    public static void PositionPhysicalRect(nint hwnd, RectPx rect, bool topmost = true)
    {
        if (hwnd == 0) return;
        nint insertAfter = topmost ? -1 : 0; // HWND_TOPMOST = -1
        User32.SetWindowPos(
            hwnd,
            insertAfter,
            rect.X,
            rect.Y,
            rect.Width,
            rect.Height,
            Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_SHOWWINDOW);
    }

    public static void MovePhysicalPosition(nint hwnd, int x, int y, bool topmost = true)
    {
        if (hwnd == 0) return;
        nint insertAfter = topmost ? -1 : 0; // HWND_TOPMOST = -1
        User32.SetWindowPos(
            hwnd,
            insertAfter,
            x,
            y,
            0,
            0,
            Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_SHOWWINDOW);
    }

    public static void SyncAppResourceTheme(ResourceDictionary resources, FluentThemeColors theme)
    {
        resources["HuperAccentBrush"] = new SolidColorBrush(theme.AccentColor);
        resources["HuperSecondaryAccentBrush"] = new SolidColorBrush(theme.SecondaryAccentColor);
        resources["HuperAccentSubtleBrush"] = new SolidColorBrush(Color.FromArgb(44, theme.AccentColor.R, theme.AccentColor.G, theme.AccentColor.B));

        if (theme.IsDarkMode)
        {
            resources["HuperSurfaceBrush"] = new SolidColorBrush(Color.FromArgb(0x96, 0x1B, 0x1C, 0x22));
            resources["HuperCardBrush"] = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            resources["HuperCardHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            resources["HuperCardPressedBrush"] = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
            resources["HuperBorderStrokeBrush"] = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            resources["HuperDividerBrush"] = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            resources["HuperTextPrimaryBrush"] = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
            resources["HuperTextSecondaryBrush"] = new SolidColorBrush(Color.FromArgb(0xB8, 0xD0, 0xD8, 0xE4));
        }
        else
        {
            resources["HuperSurfaceBrush"] = new SolidColorBrush(Color.FromArgb(0xB0, 0xF3, 0xF6, 0xFA));
            resources["HuperCardBrush"] = new SolidColorBrush(Color.FromArgb(0x68, 0xFF, 0xFF, 0xFF));
            resources["HuperCardHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x9A, 0xFF, 0xFF, 0xFF));
            resources["HuperCardPressedBrush"] = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
            resources["HuperBorderStrokeBrush"] = new SolidColorBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00));
            resources["HuperDividerBrush"] = new SolidColorBrush(Color.FromArgb(0x1E, 0x00, 0x00, 0x00));
            resources["HuperTextPrimaryBrush"] = new SolidColorBrush(Color.FromRgb(0x18, 0x19, 0x1D));
            resources["HuperTextSecondaryBrush"] = new SolidColorBrush(Color.FromArgb(0xB8, 0x4B, 0x55, 0x63));
        }
    }
}
