using System.Runtime.InteropServices;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Positioning;

/// <summary>
/// High-performance Win32 window mover/resizer using DWM extended-frame compensation,
/// dirty-rect caching, BeginDeferWindowPos batching, and per-window UIPI fallback.
/// </summary>
public sealed class WindowPositioner
{
    private readonly Dictionary<nint, RectPx> _lastAppliedRects = [];

    public static FrameInsets QueryExtendedFrameDelta(nint hwnd)
    {
        if (!User32.GetWindowRect(hwnd, out RECT winRect))
        {
            return FrameInsets.Zero;
        }

        int hr = DwmApi.DwmGetWindowAttribute(
            hwnd,
            Win32Constants.DWMWA_EXTENDED_FRAME_BOUNDS,
            out RECT extRect,
            Marshal.SizeOf<RECT>());

        if (hr != 0 || extRect.Width <= 0 || extRect.Height <= 0 || winRect.Width <= 0 || winRect.Height <= 0)
        {
            return FrameInsets.Zero;
        }

        int left = Math.Clamp(extRect.Left - winRect.Left, 0, 24);
        int top = Math.Clamp(extRect.Top - winRect.Top, 0, 24);
        int right = Math.Clamp(winRect.Right - extRect.Right, 0, 24);
        int bottom = Math.Clamp(winRect.Bottom - extRect.Bottom, 0, 24);
        return new FrameInsets(left, top, right, bottom);
    }

    public static RectPx? QueryVisibleBounds(nint hwnd)
    {
        int hr = DwmApi.DwmGetWindowAttribute(
            hwnd,
            Win32Constants.DWMWA_EXTENDED_FRAME_BOUNDS,
            out RECT extRect,
            Marshal.SizeOf<RECT>());

        if (hr == 0 && extRect.Width > 0 && extRect.Height > 0)
        {
            return new RectPx(extRect.Left, extRect.Top, extRect.Width, extRect.Height);
        }

        return User32.GetWindowRect(hwnd, out RECT wr)
            ? new RectPx(wr.Left, wr.Top, wr.Width, wr.Height)
            : null;
    }

    public void InvalidateCache(nint hwnd) => _lastAppliedRects.Remove(hwnd);

    public void ClearCache() => _lastAppliedRects.Clear();

    public void ApplyPlacements(IReadOnlyList<WindowPlacementCommand> commands)
    {
        if (commands.Count == 0)
        {
            return;
        }

        var pending = new List<(nint Hwnd, RectPx Rect)>(commands.Count);
        foreach (var cmd in commands)
        {
            if (!User32.IsWindow(cmd.Hwnd))
            {
                _lastAppliedRects.Remove(cmd.Hwnd);
                continue;
            }

            if (cmd.Kind != PlacementKind.ParkedOffScreen && User32.IsZoomed(cmd.Hwnd))
            {
                User32.ShowWindowAsync(cmd.Hwnd, Win32Constants.SW_RESTORE);
                _lastAppliedRects.Remove(cmd.Hwnd);
            }

            var target = cmd.SetWindowPosRect;
            if (_lastAppliedRects.TryGetValue(cmd.Hwnd, out var cached) && cached == target)
            {
                continue;
            }

            pending.Add((cmd.Hwnd, target));
        }

        if (pending.Count == 0)
        {
            return;
        }

        const uint flags =
            Win32Constants.SWP_NOZORDER |
            Win32Constants.SWP_NOACTIVATE |
            Win32Constants.SWP_NOOWNERZORDER |
            Win32Constants.SWP_NOCOPYBITS;

        nint hdwp = User32.BeginDeferWindowPos(pending.Count);
        bool batchOk = hdwp != 0;

        if (batchOk)
        {
            foreach (var (hwnd, rect) in pending)
            {
                hdwp = User32.DeferWindowPos(hdwp, hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, flags);
                if (hdwp == 0)
                {
                    batchOk = false;
                    break;
                }
            }
        }

        if (batchOk && User32.EndDeferWindowPos(hdwp))
        {
            foreach (var (hwnd, rect) in pending)
            {
                _lastAppliedRects[hwnd] = rect;
            }
            return;
        }

        // Mandatory UIPI / single-HWND fallback: apply individually with SWP_ASYNCWINDOWPOS.
        const uint asyncFlags = flags | Win32Constants.SWP_ASYNCWINDOWPOS;
        foreach (var (hwnd, rect) in pending)
        {
            try
            {
                if (User32.SetWindowPos(hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, asyncFlags))
                {
                    _lastAppliedRects[hwnd] = rect;
                }
            }
            catch
            {
                // Elevated / protected window denied access; skip without breaking remaining windows.
            }
        }
    }

    public static void BringWindowToFront(nint hwnd)
    {
        if (!User32.IsWindow(hwnd))
        {
            return;
        }

        if (User32.IsIconic(hwnd))
        {
            User32.ShowWindowAsync(hwnd, Win32Constants.SW_RESTORE);
        }

        nint fg = User32.GetForegroundWindow();
        if (fg == hwnd)
        {
            return;
        }

        uint fgThread = fg != 0 ? User32.GetWindowThreadProcessId(fg, out _) : 0;
        uint curThread = User32.GetCurrentThreadId();
        bool attached = false;

        try
        {
            if (fgThread != 0 && fgThread != curThread)
            {
                attached = User32.AttachThreadInput(curThread, fgThread, true);
            }

            User32.BringWindowToTop(hwnd);
            User32.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                User32.AttachThreadInput(curThread, fgThread, false);
            }
        }
    }

    public static void CloseWindowGracefully(nint hwnd)
    {
        if (User32.IsWindow(hwnd))
        {
            User32.PostMessageW(hwnd, Win32Constants.WM_CLOSE, 0, 0);
        }
    }
}
