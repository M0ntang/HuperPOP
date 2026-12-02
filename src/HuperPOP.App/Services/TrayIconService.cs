using System.Runtime.InteropServices;
using System.Windows.Interop;
using HuperPOP.Win32.Native;

namespace HuperPOP.App.Services;

/// <summary>
/// Lightweight Win32 System Tray icon with programmatic Windows 11 Fluent glyph icon.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = 0x8001; // WM_APP + 1
    private const uint TrayIconId = 1;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern nint CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    private readonly HwndSource _messageWindow;
    private readonly Action _onLeftClick;
    private readonly Action _onRightClick;
    private bool _added;
    private nint _hIcon;
    private bool _ownsIcon;

    public TrayIconService(Action onLeftClick, Action onRightClick)
    {
        _onLeftClick = onLeftClick;
        _onRightClick = onRightClick;

        var p = new HwndSourceParameters("HuperPOP_TrayMsg")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(p);
        _messageWindow.AddHook(WndProc);

        _hIcon = CreateFluentTrayIcon();
        _ownsIcon = _hIcon != 0;
        if (_hIcon == 0)
        {
            _hIcon = LoadIconW(0, 32512);
        }

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow.Handle,
            uID = TrayIconId,
            uFlags = Shell32.NIF_MESSAGE | Shell32.NIF_ICON | Shell32.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _hIcon,
            szTip = "HuperPOP — Меню и плавающие окна (Alt+M)"
        };

        _added = Shell32.Shell_NotifyIconW(Shell32.NIM_ADD, ref nid);
    }

    private static nint CreateFluentTrayIcon()
    {
        const int s = 32;
        var bgra = new byte[s * s * 4];
        for (int y = 0; y < s; y++)
        {
            for (int x = 0; x < s; x++)
            {
                bool inRounded = IsInsideRoundedRect(x, y, s, s, 7);
                int idx = (y * s + x) * 4;
                if (!inRounded)
                {
                    continue;
                }

                // Windows 11 Fluent blue-violet gradient tile
                double t = (x + y) / (2.0 * (s - 1));
                byte r = (byte)(0x38 + t * (0x8B - 0x38));
                byte g = (byte)(0xBD + t * (0x5C - 0xBD));
                byte b = (byte)(0xF8 + t * (0xF6 - 0xF8));
                byte a = 255;

                // Crisp white "H" tiling glyph (two side-by-side panes)
                bool leftBar = x >= 7 && x <= 11 && y >= 7 && y <= 24;
                bool rightBar = x >= 20 && x <= 24 && y >= 7 && y <= 24;
                bool crossBar = x >= 11 && x <= 20 && y >= 14 && y <= 17;
                if (leftBar || rightBar || crossBar)
                {
                    r = g = b = 255;
                }

                bgra[idx + 0] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = a;
            }
        }

        nint colorBmp = CreateBitmap(s, s, 1, 32, bgra);
        nint maskBmp = CreateBitmap(s, s, 1, 1, new byte[(s / 8) * s]);
        if (colorBmp == 0 || maskBmp == 0)
        {
            if (colorBmp != 0) DeleteObject(colorBmp);
            if (maskBmp != 0) DeleteObject(maskBmp);
            return 0;
        }

        var ii = new ICONINFO { fIcon = true, hbmColor = colorBmp, hbmMask = maskBmp };
        nint icon = CreateIconIndirect(ref ii);
        DeleteObject(colorBmp);
        DeleteObject(maskBmp);
        return icon;
    }

    private static bool IsInsideRoundedRect(int x, int y, int w, int h, int radius)
    {
        int cx = Math.Clamp(x, radius, w - 1 - radius);
        int cy = Math.Clamp(y, radius, h - 1 - radius);
        int dx = x - cx;
        int dy = y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if ((uint)msg == TrayCallbackMessage)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WmLButtonUp)
            {
                _onLeftClick();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                _onRightClick();
                handled = true;
            }
        }
        return 0;
    }

    public void Dispose()
    {
        if (_added)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _messageWindow.Handle,
                uID = TrayIconId
            };
            Shell32.Shell_NotifyIconW(Shell32.NIM_DELETE, ref nid);
            _added = false;
        }
        if (_ownsIcon && _hIcon != 0)
        {
            User32.DestroyIcon(_hIcon);
            _hIcon = 0;
        }
        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();
    }
}
