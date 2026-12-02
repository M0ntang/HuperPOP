using System.Runtime.InteropServices;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Positioning;

public sealed record ApplyPlacementsResult(
    IReadOnlyList<nint> AccessDeniedHwnds,
    IReadOnlyList<nint> UnresizableHwnds,
    IReadOnlyList<(nint Hwnd, FrameInsets UpdatedInsets)> UpdatedInsets);

/// <summary>
/// High-performance Win32 window mover/resizer using DWM extended-frame compensation,
/// actual-rect drift detection, synchronous zoom restore, BeginDeferWindowPos batching,
/// per-window UIPI fallback, and MINMAXINFO unresizable detection.
/// </summary>
public sealed class WindowPositioner
{
    private const int ErrorAccessDenied = 5;
    private readonly Dictionary<nint, RectPx> _lastAppliedRects = [];
    private readonly Dictionary<nint, int> _sizeMismatchCounts = [];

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

    public void InvalidateCache(nint hwnd)
    {
        _lastAppliedRects.Remove(hwnd);
        _sizeMismatchCounts.Remove(hwnd);
    }

    public void ClearCache()
    {
        _lastAppliedRects.Clear();
        _sizeMismatchCounts.Clear();
    }

    public ApplyPlacementsResult ApplyPlacements(IReadOnlyList<WindowPlacementCommand> commands)
    {
        var denied = new List<nint>();
        var unresizable = new List<nint>();
        var refreshedInsets = new List<(nint, FrameInsets)>();

        if (commands.Count == 0)
        {
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets);
        }

        var pending = new List<(WindowPlacementCommand Cmd, RectPx Target)>(commands.Count);
        foreach (var cmd in commands)
        {
            if (!User32.IsWindow(cmd.Hwnd))
            {
                InvalidateCache(cmd.Hwnd);
                continue;
            }

            var effectiveCmd = cmd;
            if (User32.IsZoomed(cmd.Hwnd))
            {
                // Synchronous restore ensures maximized (8,8,8,8) bounds are cleared before tiling/parking.
                User32.ShowWindow(cmd.Hwnd, Win32Constants.SW_RESTORE);
                _lastAppliedRects.Remove(cmd.Hwnd);
                var freshInsets = QueryExtendedFrameDelta(cmd.Hwnd);
                refreshedInsets.Add((cmd.Hwnd, freshInsets));
                effectiveCmd = cmd with { Insets = freshInsets };
            }

            var target = effectiveCmd.SetWindowPosRect;
            if (_lastAppliedRects.TryGetValue(effectiveCmd.Hwnd, out var cached) &&
                cached == target &&
                IsActualRectAligned(effectiveCmd.Hwnd, target))
            {
                _sizeMismatchCounts.Remove(effectiveCmd.Hwnd);
                continue;
            }

            pending.Add((effectiveCmd, target));
        }

        if (pending.Count == 0)
        {
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets);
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
            foreach (var (cmd, rect) in pending)
            {
                hdwp = User32.DeferWindowPos(hdwp, cmd.Hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, flags);
                if (hdwp == 0)
                {
                    batchOk = false;
                    break;
                }
            }
        }

        if (batchOk && User32.EndDeferWindowPos(hdwp))
        {
            foreach (var (cmd, rect) in pending)
            {
                _lastAppliedRects[cmd.Hwnd] = rect;
                CheckFixedSizeConstraint(cmd, rect, unresizable);
            }
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets);
        }

        // UIPI / single-HWND fallback: apply individually with SWP_ASYNCWINDOWPOS.
        const uint asyncFlags = flags | Win32Constants.SWP_ASYNCWINDOWPOS;
        foreach (var (cmd, rect) in pending)
        {
            if (User32.SetWindowPos(cmd.Hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, asyncFlags))
            {
                _lastAppliedRects[cmd.Hwnd] = rect;
                CheckFixedSizeConstraint(cmd, rect, unresizable);
            }
            else if (Marshal.GetLastWin32Error() == ErrorAccessDenied)
            {
                denied.Add(cmd.Hwnd);
            }
        }

        return new ApplyPlacementsResult(denied, unresizable, refreshedInsets);
    }

    private void CheckFixedSizeConstraint(WindowPlacementCommand cmd, RectPx target, List<nint> unresizable)
    {
        if (cmd.Kind != PlacementKind.Visible || !User32.GetWindowRect(cmd.Hwnd, out RECT actual))
        {
            return;
        }

        int dw = Math.Abs(target.Width - actual.Width);
        int dh = Math.Abs(target.Height - actual.Height);
        if (dw > 100 || dh > 100)
        {
            int count = _sizeMismatchCounts.GetValueOrDefault(cmd.Hwnd) + 1;
            _sizeMismatchCounts[cmd.Hwnd] = count;
            if (count >= 4)
            {
                _sizeMismatchCounts.Remove(cmd.Hwnd);
                unresizable.Add(cmd.Hwnd);
            }
        }
        else
        {
            _sizeMismatchCounts.Remove(cmd.Hwnd);
        }
    }

    private static bool IsActualRectAligned(nint hwnd, RectPx target)
    {
        if (!User32.GetWindowRect(hwnd, out RECT actual))
        {
            return false;
        }

        return Math.Abs(actual.Left - target.X) <= 4 &&
               Math.Abs(actual.Top - target.Y) <= 4 &&
               Math.Abs(actual.Width - target.Width) <= 4 &&
               Math.Abs(actual.Height - target.Height) <= 4;
    }

    public static void BringWindowToFront(nint hwnd)
    {
        if (!User32.IsWindow(hwnd))
        {
            return;
        }

        if (User32.IsIconic(hwnd))
        {
            User32.ShowWindow(hwnd, Win32Constants.SW_RESTORE);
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
