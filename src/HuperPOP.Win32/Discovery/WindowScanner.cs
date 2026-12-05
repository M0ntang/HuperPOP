using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HuperPOP.Core.Rules;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Discovery;

public static class WindowScanner
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int GclHIcon = -14;
    private const int GclHIconSm = -34;

    public static IReadOnlyList<WindowCandidateInfo> EnumerateCandidateWindows()
    {
        var results = new List<WindowCandidateInfo>();
        EnumWindowsProc callback = (nint hwnd, nint _) =>
        {
            if (TryGetCandidateInfo(hwnd, out var info))
            {
                results.Add(info);
            }
            return true;
        };

        User32.EnumWindows(callback, 0);
        GC.KeepAlive(callback);
        return results;
    }

    public static bool TryGetCandidateInfo(nint hwnd, out WindowCandidateInfo info)
    {
        info = null!;
        if (hwnd == 0 || !User32.IsWindow(hwnd))
        {
            return false;
        }

        long style = User32.GetWindowLongPtr(hwnd, Win32Constants.GWL_STYLE).ToInt64();
        bool isChildWindow = (style & Win32Constants.WS_CHILD) != 0 || User32.GetAncestor(hwnd, Win32Constants.GA_ROOT) != hwnd;
        if (isChildWindow)
        {
            return false;
        }

        bool isVisible = User32.IsWindowVisible(hwnd);
        bool isMinimized = User32.IsIconic(hwnd);

        int cloaked = 0;
        DwmApi.DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out cloaked, sizeof(int));
        bool isCloaked = cloaked != 0;

        string title = GetWindowTitle(hwnd);
        string className = GetWindowClassName(hwnd);
        string processName = GetProcessName(hwnd);
        if (string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            nint coreChild = User32.FindWindowExW(hwnd, 0, "Windows.UI.Core.CoreWindow", null);
            if (coreChild != 0)
            {
                string childProc = GetProcessName(coreChild);
                if (!string.IsNullOrEmpty(childProc))
                {
                    processName = childProc;
                }
            }
        }

        long exStyle = User32.GetWindowLongPtr(hwnd, Win32Constants.GWL_EXSTYLE).ToInt64();

        bool isToolWindow = (exStyle & Win32Constants.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32Constants.WS_EX_APPWINDOW) == 0;
        bool isTopMost = (exStyle & Win32Constants.WS_EX_TOPMOST) != 0;
        bool isLayered = (exStyle & Win32Constants.WS_EX_LAYERED) != 0;
        bool isNoActivate = (exStyle & Win32Constants.WS_EX_NOACTIVATE) != 0;
        bool isTransparent = (exStyle & Win32Constants.WS_EX_TRANSPARENT) != 0;
        bool hasAppWindow = (exStyle & Win32Constants.WS_EX_APPWINDOW) != 0;
        bool hasCaption = (style & Win32Constants.WS_CAPTION) == Win32Constants.WS_CAPTION;
        bool hasThickFrame = (style & Win32Constants.WS_THICKFRAME) != 0;
        bool hasMaximizeBox = (style & Win32Constants.WS_MAXIMIZEBOX) != 0;
        bool isPopup = (style & Win32Constants.WS_POPUP) != 0;
        nint owner = User32.GetWindow(hwnd, Win32Constants.GW_OWNER);
        bool hasVisibleOwner = owner != 0 && User32.IsWindowVisible(owner);

        User32.GetWindowRect(hwnd, out RECT rect);

        info = new WindowCandidateInfo(
            Hwnd: hwnd,
            Title: title,
            ClassName: className,
            ProcessName: processName,
            IsVisible: isVisible,
            IsCloaked: isCloaked,
            IsMinimized: isMinimized,
            IsToolWindow: isToolWindow,
            IsTopMost: isTopMost,
            HasCaption: hasCaption,
            HasThickFrame: hasThickFrame,
            HasMaximizeBox: hasMaximizeBox,
            HasVisibleOwner: hasVisibleOwner,
            IsPopup: isPopup,
            IsChildWindow: isChildWindow,
            Width: rect.Width,
            Height: rect.Height,
            IsLayered: isLayered,
            IsNoActivate: isNoActivate,
            IsTransparent: isTransparent,
            HasAppWindow: hasAppWindow);
        return true;
    }

    public static string GetWindowTitle(nint hwnd)
    {
        int len = User32.GetWindowTextLengthW(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(len + 1);
        User32.GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetWindowClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        User32.GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetProcessName(nint hwnd)
    {
        User32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return string.Empty;
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string? GetProcessExecutablePath(nint hwnd)
    {
        User32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return null;
        }

        nint hProc = User32.OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == 0)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return User32.QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            User32.CloseHandle(hProc);
        }
    }

    public static ImageSource? TryExtractWindowIcon(nint hwnd)
    {
        try
        {
            nint hIcon = 0;
            User32.SendMessageTimeoutW(hwnd, Win32Constants.WM_GETICON, 2, 0, 2, 40, out hIcon); // ICON_SMALL2
            if (hIcon == 0)
            {
                User32.SendMessageTimeoutW(hwnd, Win32Constants.WM_GETICON, 1, 0, 2, 40, out hIcon); // ICON_BIG
            }
            if (hIcon == 0)
            {
                hIcon = User32.GetClassLongPtr(hwnd, GclHIcon);
            }
            if (hIcon == 0)
            {
                hIcon = User32.GetClassLongPtr(hwnd, GclHIconSm);
            }

            bool destroyAfter = false;
            if (hIcon == 0)
            {
                string? exePath = GetProcessExecutablePath(hwnd);
                if (!string.IsNullOrEmpty(exePath))
                {
                    var shfi = new SHFILEINFOW();
                    if (Shell32.SHGetFileInfoW(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), Shell32.SHGFI_ICON | Shell32.SHGFI_LARGEICON) != 0 && shfi.hIcon != 0)
                    {
                        hIcon = shfi.hIcon;
                        destroyAfter = true;
                    }
                }
            }

            if (hIcon == 0)
            {
                return null;
            }

            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(32, 32));
                src.Freeze();
                return src;
            }
            finally
            {
                if (destroyAfter)
                {
                    User32.DestroyIcon(hIcon);
                }
            }
        }
        catch
        {
            return null;
        }
    }
}
