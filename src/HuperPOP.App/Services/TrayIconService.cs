using System.Runtime.InteropServices;
using System.Windows.Interop;
using HuperPOP.Win32.Native;

namespace HuperPOP.App.Services;

/// <summary>
/// Lightweight Win32 System Tray icon using Shell_NotifyIconW (no WinForms dependency).
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = 0x8001; // WM_APP + 1
    private const uint TrayIconId = 1;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;

    private readonly HwndSource _messageWindow;
    private readonly Action _onLeftClick;
    private readonly Action _onRightClick;
    private bool _added;
    private nint _hIcon;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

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

        _hIcon = LoadIconW(0, 32512); // IDI_APPLICATION
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow.Handle,
            uID = TrayIconId,
            uFlags = Shell32.NIF_MESSAGE | Shell32.NIF_ICON | Shell32.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _hIcon,
            szTip = "HuperPOP — Hyprland + Infinite Scroll WM (Alt+Space)"
        };

        _added = Shell32.Shell_NotifyIconW(Shell32.NIM_ADD, ref nid);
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
        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();
    }
}
