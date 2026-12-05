using System.Diagnostics;
using System.Runtime.InteropServices;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Appearance;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Positioning;

public sealed record ApplyPlacementsResult(
    IReadOnlyList<nint> AccessDeniedHwnds,
    IReadOnlyList<nint> UnresizableHwnds,
    IReadOnlyList<(nint Hwnd, FrameInsets UpdatedInsets)> UpdatedInsets,
    IReadOnlyList<nint> ZoomedHwnds,
    IReadOnlyList<(nint Hwnd, int MinVisibleWidthPx)> ClampedMinWidths,
    IReadOnlyList<nint> SlowResizeHwnds);

/// <summary>
/// High-performance Win32 window mover/resizer using DWM extended-frame compensation,
/// smooth GPU surface sliding (no SWP_NOCOPYBITS), corner-preference & Topmost sync,
/// SWP_HIDEWINDOW workspace parking, actual-rect drift detection, BeginDeferWindowPos batching, and per-window UIPI fallback.
/// </summary>
public sealed class WindowPositioner
{
    private const int ErrorAccessDenied = 5;
    private readonly Dictionary<nint, RectPx> _lastAppliedRects = [];
    private readonly Dictionary<nint, int> _sizeMismatchCounts = [];
    private readonly Dictionary<nint, uint> _lastCornerPref = [];
    private readonly HashSet<nint> _hiddenByWm = [];
    private readonly Dictionary<nint, long> _lastWmHideTickMs = [];
    private readonly Dictionary<nint, long> _lastWmShowTickMs = [];
    private readonly Dictionary<nint, long> _lastInsetRefreshTickMs = [];
    private readonly Dictionary<nint, int> _minWidthClampCounts = [];
    private readonly Dictionary<nint, long> _slowResizeUntilTickMs = [];

    public void InvalidateRectCache(nint hwnd) => _lastAppliedRects.Remove(hwnd);

    public bool IsKnownSlowResizer(nint hwnd) =>
        _slowResizeUntilTickMs.TryGetValue(hwnd, out long until) && Environment.TickCount64 < until;

    public bool IsHiddenByWm(nint hwnd) => _hiddenByWm.Contains(hwnd);
    public bool WasRecentlyHiddenByWm(nint hwnd, long windowMs = 600) =>
        _hiddenByWm.Contains(hwnd) ||
        (_lastWmHideTickMs.TryGetValue(hwnd, out long t) && Environment.TickCount64 - t < windowMs);
    public bool WasRecentlyVisibilityChangedByWm(nint hwnd, long windowMs = 800)
    {
        if (_hiddenByWm.Contains(hwnd)) return true;
        long now = Environment.TickCount64;
        if (_lastWmHideTickMs.TryGetValue(hwnd, out long th) && now - th < windowMs) return true;
        if (_lastWmShowTickMs.TryGetValue(hwnd, out long ts) && now - ts < windowMs) return true;
        return false;
    }
    public void MarkUnhidden(nint hwnd) => _hiddenByWm.Remove(hwnd);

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
        _minWidthClampCounts.Remove(hwnd);
        _lastCornerPref.Remove(hwnd);
        _hiddenByWm.Remove(hwnd);
        _lastWmHideTickMs.Remove(hwnd);
        _lastWmShowTickMs.Remove(hwnd);
        _lastInsetRefreshTickMs.Remove(hwnd);
        _slowResizeUntilTickMs.Remove(hwnd);
    }

    public void ClearCache()
    {
        _lastAppliedRects.Clear();
        _sizeMismatchCounts.Clear();
        _minWidthClampCounts.Clear();
        _lastCornerPref.Clear();
        _hiddenByWm.Clear();
        _lastWmHideTickMs.Clear();
        _lastWmShowTickMs.Clear();
        _lastInsetRefreshTickMs.Clear();
        _slowResizeUntilTickMs.Clear();
    }

    public ApplyPlacementsResult ApplyPlacements(
        IReadOnlyList<WindowPlacementCommand> commands,
        nint skipHwnd = 0,
        bool isScrolling = false)
    {
        var denied = new List<nint>();
        var unresizable = new List<nint>();
        var refreshedInsets = new List<(nint, FrameInsets)>();
        var zoomedHwnds = new List<nint>();
        var clampedMinWidths = new List<(nint, int)>();
        var slowResizeHwnds = new List<nint>();

        if (commands.Count == 0)
        {
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets, zoomedHwnds, clampedMinWidths, slowResizeHwnds);
        }

        var pending = new List<(WindowPlacementCommand Cmd, RectPx Target, bool SameSize, bool NeedsShow)>(commands.Count);
        foreach (var cmd in commands)
        {
            if (cmd.Hwnd == skipHwnd)
            {
                continue;
            }

            if (!User32.IsWindow(cmd.Hwnd))
            {
                InvalidateCache(cmd.Hwnd);
                continue;
            }

            if (cmd.Kind == PlacementKind.ParkedOffScreen && cmd.HideWhenParked)
            {
                bool alreadyHidden = _hiddenByWm.Contains(cmd.Hwnd) && !User32.IsWindowVisible(cmd.Hwnd);
                if (!alreadyHidden)
                {
                    _hiddenByWm.Add(cmd.Hwnd);
                    _lastWmHideTickMs[cmd.Hwnd] = Environment.TickCount64;
                    long exStyle = (long)User32.GetWindowLongPtr(cmd.Hwnd, Win32Constants.GWL_EXSTYLE);
                    if ((exStyle & Win32Constants.WS_EX_TOPMOST) != 0)
                    {
                        User32.SetWindowPos(
                            cmd.Hwnd,
                            -2, // HWND_NOTOPMOST
                            0, 0, 0, 0,
                            Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE |
                            Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_ASYNCWINDOWPOS);
                    }
                    User32.SetWindowPos(
                        cmd.Hwnd,
                        0,
                        0, 0, 0, 0,
                        Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOZORDER |
                        Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_HIDEWINDOW);
                }
                continue;
            }

            bool needsShow = _hiddenByWm.Remove(cmd.Hwnd) || !User32.IsWindowVisible(cmd.Hwnd);
            if (needsShow)
            {
                _lastWmShowTickMs[cmd.Hwnd] = Environment.TickCount64;
            }
            if (!isScrolling || needsShow)
            {
                SyncCornerAndZOrder(cmd);
            }

            if (cmd.Mode != WindowMode.Fullscreen && User32.IsZoomed(cmd.Hwnd))
            {
                // Defer to zero-flicker in-place SetWindowPlacement handler in HuperEngineService
                zoomedHwnds.Add(cmd.Hwnd);
                continue;
            }

            bool insetChanged = false;
            var effectiveCmd = cmd;
            bool hasActual = User32.GetWindowRect(cmd.Hwnd, out RECT actual);
            var target = effectiveCmd.SetWindowPosRect;

            if (!isScrolling &&
                !needsShow &&
                hasActual &&
                IsRectWithinTolerance(actual, target) &&
                cmd.Kind == PlacementKind.Visible &&
                cmd.Mode != WindowMode.Fullscreen)
            {
                long nowTick = Environment.TickCount64;
                if (!_lastInsetRefreshTickMs.TryGetValue(cmd.Hwnd, out long prevTick) || nowTick - prevTick >= 600)
                {
                    _lastInsetRefreshTickMs[cmd.Hwnd] = nowTick;
                    if (!User32.IsZoomed(cmd.Hwnd))
                    {
                        var freshInsets = QueryExtendedFrameDelta(cmd.Hwnd);
                        if (freshInsets != cmd.Insets)
                        {
                            refreshedInsets.Add((cmd.Hwnd, freshInsets));
                            effectiveCmd = cmd with { Insets = freshInsets };
                            target = effectiveCmd.SetWindowPosRect;
                            _lastAppliedRects.Remove(cmd.Hwnd);
                            insetChanged = true;
                        }
                    }
                }
            }

            if (!needsShow &&
                !insetChanged &&
                _lastAppliedRects.TryGetValue(cmd.Hwnd, out var cached) &&
                cached == target &&
                hasActual &&
                IsRectWithinTolerance(actual, target))
            {
                _sizeMismatchCounts.Remove(cmd.Hwnd);
                _minWidthClampCounts.Remove(cmd.Hwnd);
                continue;
            }

            bool sameSize = hasActual && actual.Width == target.Width && actual.Height == target.Height;
            pending.Add((effectiveCmd, target, sameSize, needsShow));
        }

        if (pending.Count == 0)
        {
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets, zoomedHwnds, clampedMinWidths, slowResizeHwnds);
        }

        uint baseFlags =
            Win32Constants.SWP_NOZORDER |
            Win32Constants.SWP_NOACTIVATE |
            Win32Constants.SWP_NOOWNERZORDER;

        nint hdwp = User32.BeginDeferWindowPos(pending.Count);
        bool batchOk = hdwp != 0;
        bool hasAnyResize = false;

        if (batchOk)
        {
            foreach (var (cmd, rect, sameSize, needsShow) in pending)
            {
                if (!sameSize)
                {
                    hasAnyResize = true;
                }
                uint flags = baseFlags;
                if (isScrolling && !needsShow) flags |= Win32Constants.SWP_ASYNCWINDOWPOS;
                if (sameSize) flags |= Win32Constants.SWP_NOSIZE;
                if (needsShow) flags |= Win32Constants.SWP_SHOWWINDOW;
                hdwp = User32.DeferWindowPos(hdwp, cmd.Hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, flags);
                if (hdwp == 0)
                {
                    batchOk = false;
                    break;
                }
            }
        }

        long batchStartTs = hasAnyResize ? Stopwatch.GetTimestamp() : 0;
        if (batchOk && User32.EndDeferWindowPos(hdwp))
        {
            bool batchWasSlow = hasAnyResize && Stopwatch.GetElapsedTime(batchStartTs).TotalMilliseconds >= 22.0;
            long slowUntil = batchWasSlow ? Environment.TickCount64 + 6000 : 0;
            foreach (var (cmd, rect, sameSize, _) in pending)
            {
                _lastAppliedRects[cmd.Hwnd] = rect;
                if (!sameSize && (batchWasSlow || (!isScrolling && IsKnownSlowResizer(cmd.Hwnd))))
                {
                    if (batchWasSlow)
                    {
                        _slowResizeUntilTickMs[cmd.Hwnd] = slowUntil;
                    }
                    if (!slowResizeHwnds.Contains(cmd.Hwnd))
                    {
                        slowResizeHwnds.Add(cmd.Hwnd);
                    }
                }
                if (!isScrolling)
                {
                    CheckFixedSizeConstraint(cmd, rect, unresizable, clampedMinWidths);
                }
            }
            return new ApplyPlacementsResult(denied, unresizable, refreshedInsets, zoomedHwnds, clampedMinWidths, slowResizeHwnds);
        }

        // UIPI / single-HWND fallback: apply individually with SWP_ASYNCWINDOWPOS when not showing.
        foreach (var (cmd, rect, sameSize, needsShow) in pending)
        {
            uint asyncFlags = needsShow ? baseFlags : (baseFlags | Win32Constants.SWP_ASYNCWINDOWPOS);
            if (sameSize) asyncFlags |= Win32Constants.SWP_NOSIZE;
            if (needsShow) asyncFlags |= Win32Constants.SWP_SHOWWINDOW;
            long singleStartTs = !sameSize ? Stopwatch.GetTimestamp() : 0;
            if (User32.SetWindowPos(cmd.Hwnd, 0, rect.X, rect.Y, rect.Width, rect.Height, asyncFlags))
            {
                _lastAppliedRects[cmd.Hwnd] = rect;
                bool singleWasSlow = !sameSize && Stopwatch.GetElapsedTime(singleStartTs).TotalMilliseconds >= 22.0;
                if (!sameSize && (singleWasSlow || (!isScrolling && IsKnownSlowResizer(cmd.Hwnd))))
                {
                    if (singleWasSlow)
                    {
                        _slowResizeUntilTickMs[cmd.Hwnd] = Environment.TickCount64 + 6000;
                    }
                    if (!slowResizeHwnds.Contains(cmd.Hwnd))
                    {
                        slowResizeHwnds.Add(cmd.Hwnd);
                    }
                }
                if (!isScrolling)
                {
                    CheckFixedSizeConstraint(cmd, rect, unresizable, clampedMinWidths);
                }
            }
            else if (Marshal.GetLastWin32Error() == ErrorAccessDenied)
            {
                denied.Add(cmd.Hwnd);
            }
        }

        return new ApplyPlacementsResult(denied, unresizable, refreshedInsets, zoomedHwnds, clampedMinWidths, slowResizeHwnds);
    }

    /// <summary>
    /// Clears Windows WS_MAXIMIZE in-place at the exact target rect via SetWindowPlacement,
    /// completely eliminating the classic SW_RESTORE shrink-back flicker.
    /// </summary>
    public void RestoreFromZoomedAtRect(nint hwnd, RectPx targetSwpRect)
    {
        if (!User32.IsWindow(hwnd))
        {
            return;
        }

        var wp = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (User32.GetWindowPlacement(hwnd, ref wp))
        {
            wp.Length = Marshal.SizeOf<WINDOWPLACEMENT>();
            wp.ShowCmd = Win32Constants.SW_SHOWNORMAL;
            wp.RcNormalPosition = new RECT
            {
                Left = targetSwpRect.X,
                Top = targetSwpRect.Y,
                Right = targetSwpRect.Right,
                Bottom = targetSwpRect.Bottom
            };
            User32.SetWindowPlacement(hwnd, ref wp);
        }
        else if (User32.IsZoomed(hwnd))
        {
            User32.ShowWindowAsync(hwnd, Win32Constants.SW_SHOWNORMAL);
        }

        User32.SetWindowPos(
            hwnd,
            0,
            targetSwpRect.X,
            targetSwpRect.Y,
            targetSwpRect.Width,
            targetSwpRect.Height,
            Win32Constants.SWP_NOZORDER | Win32Constants.SWP_NOACTIVATE |
            Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_ASYNCWINDOWPOS);

        _lastAppliedRects[hwnd] = targetSwpRect;
        _sizeMismatchCounts.Remove(hwnd);
    }

    public static void EnsureWindowTopMost(nint hwnd)
    {
        if (!User32.IsWindow(hwnd) || !User32.IsWindowVisible(hwnd))
        {
            return;
        }

        long exStyle = (long)User32.GetWindowLongPtr(hwnd, Win32Constants.GWL_EXSTYLE);
        if ((exStyle & Win32Constants.WS_EX_TOPMOST) == 0)
        {
            User32.SetWindowPos(
                hwnd,
                -1, // HWND_TOPMOST
                0, 0, 0, 0,
                Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE |
                Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_NOSENDCHANGING);
        }
    }

    public void SyncWindowAppearance(WindowPlacementCommand cmd) => SyncCornerAndZOrder(cmd);

    private void SyncCornerAndZOrder(WindowPlacementCommand cmd)
    {
        bool isFloatingLayer = cmd.Mode is WindowMode.Floating or WindowMode.Scratchpad;
        bool wantRounded = isFloatingLayer && !cmd.IsMaximizedVisual;
        uint desiredCorner = wantRounded ? Win32Constants.DWMWCP_ROUND : Win32Constants.DWMWCP_DONOTROUND;
        if (!_lastCornerPref.TryGetValue(cmd.Hwnd, out uint prevCorner) || prevCorner != desiredCorner)
        {
            DwmFluentStyler.SetWindowCornerPreference(cmd.Hwnd, desiredCorner);
            _lastCornerPref[cmd.Hwnd] = desiredCorner;
        }

        bool isCurrentlyTopMost = ((long)User32.GetWindowLongPtr(cmd.Hwnd, Win32Constants.GWL_EXSTYLE) & Win32Constants.WS_EX_TOPMOST) != 0;
        if (isFloatingLayer != isCurrentlyTopMost)
        {
            nint zAfter = isFloatingLayer ? -1 : -2; // HWND_TOPMOST vs HWND_NOTOPMOST
            User32.SetWindowPos(
                cmd.Hwnd,
                zAfter,
                0, 0, 0, 0,
                Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE |
                Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_NOSENDCHANGING);
        }
    }

    private void CheckFixedSizeConstraint(
        WindowPlacementCommand cmd,
        RectPx target,
        List<nint> unresizable,
        List<(nint Hwnd, int MinVisibleWidthPx)> clampedMinWidths)
    {
        if (cmd.Kind != PlacementKind.Visible ||
            WasRecentlyVisibilityChangedByWm(cmd.Hwnd, 500) ||
            !User32.GetWindowRect(cmd.Hwnd, out RECT actual))
        {
            return;
        }

        int dw = Math.Abs(target.Width - actual.Width);
        int dh = Math.Abs(target.Height - actual.Height);
        if (dw > 100 || dh > 100)
        {
            _minWidthClampCounts.Remove(cmd.Hwnd);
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
            if (cmd.Mode == WindowMode.Tiled &&
                QueryVisibleBounds(cmd.Hwnd) is { } actualVis &&
                actualVis.Width > cmd.VisibleRect.Width + 6 &&
                dw <= 100)
            {
                int clampCount = _minWidthClampCounts.GetValueOrDefault(cmd.Hwnd) + 1;
                _minWidthClampCounts[cmd.Hwnd] = clampCount;
                if (clampCount >= 5)
                {
                    _minWidthClampCounts.Remove(cmd.Hwnd);
                    clampedMinWidths.Add((cmd.Hwnd, actualVis.Width));
                }
            }
            else
            {
                _minWidthClampCounts.Remove(cmd.Hwnd);
            }
        }
    }

    private static bool IsRectWithinTolerance(RECT actual, RectPx target) =>
        Math.Abs(actual.Left - target.X) <= 1 &&
        Math.Abs(actual.Top - target.Y) <= 1 &&
        Math.Abs(actual.Width - target.Width) <= 1 &&
        Math.Abs(actual.Height - target.Height) <= 1;

    public static void BringWindowToFront(nint hwnd, bool isFloatingTopMost = false)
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

            if (isFloatingTopMost)
            {
                User32.SetWindowPos(hwnd, -1, 0, 0, 0, 0,
                    Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE |
                    Win32Constants.SWP_NOOWNERZORDER | Win32Constants.SWP_NOSENDCHANGING);
            }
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
