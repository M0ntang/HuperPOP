using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

/// <summary>
/// Niri/Hyprland-inspired horizontal infinite strip layout defaulting to 2 windows side-by-side.
/// </summary>
public static class ScrollStripLayoutEngine
{
    public static int ComputeColumnWidthPx(double widthFraction, int viewportWidth, int gapsIn)
    {
        double raw = (Math.Clamp(widthFraction, 0.2, 1.0) * (viewportWidth + gapsIn)) - gapsIn;
        return Math.Max(220, (int)Math.Round(raw, MidpointRounding.AwayFromZero));
    }

    public static IReadOnlyList<int> ComputeAllColumnWidthsPx(
        IReadOnlyList<StripColumn> columns,
        RectPx viewport,
        HuperConfig config)
    {
        var widths = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            widths[i] = ComputeColumnWidthPx(columns[i].WidthFraction, viewport.Width, config.GapsIn);
        }

        // Prevent 1px rounding seam on odd viewport widths when two 0.5 columns sit side-by-side.
        for (int i = 0; i + 1 < columns.Count; i += 2)
        {
            if (Math.Abs(columns[i].WidthFraction - 0.5) < 0.001 &&
                Math.Abs(columns[i + 1].WidthFraction - 0.5) < 0.001)
            {
                int sum = widths[i] + config.GapsIn + widths[i + 1];
                if (sum != viewport.Width)
                {
                    widths[i + 1] = Math.Max(220, viewport.Width - config.GapsIn - widths[i]);
                }
            }
        }

        return widths;
    }

    public static int ComputeTotalStripWidth(IReadOnlyList<int> colWidths, int gapsIn)
    {
        if (colWidths.Count == 0)
        {
            return 0;
        }

        int total = 0;
        for (int i = 0; i < colWidths.Count; i++)
        {
            total += colWidths[i];
            if (i + 1 < colWidths.Count)
            {
                total += gapsIn;
            }
        }
        return total;
    }

    public static double ComputeMaxScrollX(WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        var widths = ComputeAllColumnWidthsPx(ws.Columns, viewport, config);
        int total = ComputeTotalStripWidth(widths, config.GapsIn);
        return Math.Max(0, total - viewport.Width);
    }

    public static double ClampScrollX(double scrollX, WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        double max = ComputeMaxScrollX(ws, viewport, config);
        return Math.Clamp(scrollX, 0.0, max);
    }

    public static double ComputeScrollXToRevealColumn(
        WorkspaceState ws,
        int columnIndex,
        RectPx viewport,
        HuperConfig config,
        bool center)
    {
        if (columnIndex < 0 || columnIndex >= ws.Columns.Count)
        {
            return ws.TargetScrollX;
        }

        var widths = ComputeAllColumnWidthsPx(ws.Columns, viewport, config);
        int colLeft = 0;
        for (int i = 0; i < columnIndex; i++)
        {
            colLeft += widths[i] + config.GapsIn;
        }
        int colWidth = widths[columnIndex];
        int colRight = colLeft + colWidth;

        double target = ws.TargetScrollX;
        if (center)
        {
            target = colLeft - ((viewport.Width - colWidth) / 2.0);
        }
        else if (colLeft < target)
        {
            target = colLeft;
        }
        else if (colRight > target + viewport.Width)
        {
            target = colRight - viewport.Width;
        }

        return ClampScrollX(target, ws, viewport, config);
    }

    public static IReadOnlyList<WindowPlacementCommand> ComputePlacements(
        WorkspaceState ws,
        RectPx viewport,
        RectPx monitorBounds,
        HuperConfig config)
    {
        var result = new List<WindowPlacementCommand>();
        var widths = ComputeAllColumnWidthsPx(ws.Columns, viewport, config);
        int scrollOffset = (int)Math.Round(ws.ScrollX);
        int stripX = 0;

        for (int c = 0; c < ws.Columns.Count; c++)
        {
            var col = ws.Columns[c];
            int colW = widths[c];
            int screenX = viewport.X + stripX - scrollOffset;

            int count = col.WindowHandles.Count;
            var activeHandles = new List<nint>(count);
            for (int r = 0; r < count; r++)
            {
                nint hnd = col.WindowHandles[r];
                if (ws.Windows.TryGetValue(hnd, out var w) && w.Mode == WindowMode.Tiled)
                {
                    activeHandles.Add(hnd);
                }
            }

            int activeCount = activeHandles.Count;
            if (activeCount > 0)
            {
                int totalGapY = config.GapsIn * (activeCount - 1);
                int baseH = Math.Max(120, (viewport.Height - totalGapY) / activeCount);
                int curY = viewport.Y;

                for (int r = 0; r < activeCount; r++)
                {
                    nint hwnd = activeHandles[r];
                    var win = ws.Windows[hwnd];

                    int h = (r == activeCount - 1) ? Math.Max(120, viewport.Bottom - curY) : baseH;
                    var visibleRect = new RectPx(screenX, curY, colW, h);
                    var kind = ViewportCalculator.ClassifyScreenRect(visibleRect, viewport, monitorBounds);

                    if (kind == PlacementKind.ParkedOffScreen)
                    {
                        visibleRect = ViewportCalculator.ComputeParkRect(viewport, monitorBounds, win.LastVisibleRect ?? visibleRect);
                    }
                    else
                    {
                        win.LastVisibleRect = visibleRect;
                    }

                    result.Add(new WindowPlacementCommand(
                        hwnd,
                        visibleRect,
                        win.FrameInsets,
                        kind,
                        ws.FocusedHwnd == hwnd));

                    curY += h + config.GapsIn;
                }
            }

            stripX += colW + config.GapsIn;
        }

        return result;
    }

    public static IReadOnlyList<(nint Hwnd, RectPx StripRect)> ComputeUnclampedStripRects(
        WorkspaceState ws,
        RectPx viewport,
        HuperConfig config)
    {
        var result = new List<(nint, RectPx)>();
        var widths = ComputeAllColumnWidthsPx(ws.Columns, viewport, config);
        int stripX = 0;

        for (int c = 0; c < ws.Columns.Count; c++)
        {
            var col = ws.Columns[c];
            int colW = widths[c];
            var activeHandles = col.WindowHandles
                .Where(h => ws.Windows.TryGetValue(h, out var w) && w.Mode == WindowMode.Tiled)
                .ToList();

            if (activeHandles.Count > 0)
            {
                int totalGapY = config.GapsIn * (activeHandles.Count - 1);
                int baseH = Math.Max(120, (viewport.Height - totalGapY) / activeHandles.Count);
                int curY = viewport.Y;

                for (int r = 0; r < activeHandles.Count; r++)
                {
                    int h = (r == activeHandles.Count - 1) ? Math.Max(120, viewport.Bottom - curY) : baseH;
                    result.Add((activeHandles[r], new RectPx(viewport.X + stripX, curY, colW, h)));
                    curY += h + config.GapsIn;
                }
            }

            stripX += colW + config.GapsIn;
        }

        return result;
    }
}
