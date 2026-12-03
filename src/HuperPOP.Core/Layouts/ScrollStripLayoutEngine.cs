using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

/// <summary>
/// Niri/Hyprland-inspired horizontal infinite strip layout:
/// - 1 active tiled column stretches across 100% of the viewport.
/// - 2+ columns default to 50%/50% side-by-side and scroll horizontally without shrinking.
/// </summary>
public static class ScrollStripLayoutEngine
{
    public sealed record ActiveStripColumn(int SourceIndex, StripColumn Column, IReadOnlyList<nint> TiledHandles);

    public static IReadOnlyList<ActiveStripColumn> GetActiveColumns(WorkspaceState ws)
    {
        var list = new List<ActiveStripColumn>(ws.Columns.Count);
        for (int i = 0; i < ws.Columns.Count; i++)
        {
            var col = ws.Columns[i];
            var handles = col.WindowHandles
                .Where(h => ws.Windows.TryGetValue(h, out var w) && w.Mode == WindowMode.Tiled)
                .ToList();
            if (handles.Count > 0)
            {
                list.Add(new ActiveStripColumn(i, col, handles));
            }
        }
        return list;
    }

    public static int ComputeColumnWidthPx(double widthFraction, int viewportWidth, int gapsIn)
    {
        double raw = (Math.Clamp(widthFraction, 0.2, 1.0) * (viewportWidth + gapsIn)) - gapsIn;
        return Math.Max(220, (int)Math.Round(raw, MidpointRounding.AwayFromZero));
    }

    public static IReadOnlyList<int> ComputeAllColumnWidthsPx(
        IReadOnlyList<ActiveStripColumn> columns,
        RectPx viewport,
        HuperConfig config)
    {
        if (columns.Count == 1)
        {
            return [viewport.Width];
        }

        if (columns.Count == 2 && !columns[0].Column.IsMaximized && !columns[1].Column.IsMaximized)
        {
            double f0 = Math.Max(0.2, columns[0].Column.WidthFraction);
            double f1 = Math.Max(0.2, columns[1].Column.WidthFraction);
            if (f0 + f1 <= 1.01)
            {
                double ratio0 = f0 / (f0 + f1);
                int available = Math.Max(440, viewport.Width - config.GapsIn);
                int w0 = Math.Clamp((int)Math.Round(available * ratio0, MidpointRounding.AwayFromZero), 220, available - 220);
                int w1 = available - w0;
                return [w0, w1];
            }
        }

        var widths = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            widths[i] = ComputeColumnWidthPx(columns[i].Column.WidthFraction, viewport.Width, config.GapsIn);
        }

        // Prevent rounding seams when groups of columns partition viewport.Width cleanly (pairs summing to 1.0 or triplets of 1/3).
        int idx = 0;
        while (idx < columns.Count)
        {
            if (idx + 2 < columns.Count &&
                Math.Abs(columns[idx].Column.WidthFraction - 0.333333) < 0.01 &&
                Math.Abs(columns[idx + 1].Column.WidthFraction - 0.333333) < 0.01 &&
                Math.Abs(columns[idx + 2].Column.WidthFraction - 0.333333) < 0.01)
            {
                int sum3 = widths[idx] + widths[idx + 1] + widths[idx + 2] + (config.GapsIn * 2);
                if (sum3 != viewport.Width)
                {
                    widths[idx + 2] = Math.Max(220, viewport.Width - (config.GapsIn * 2) - widths[idx] - widths[idx + 1]);
                }
                idx += 3;
                continue;
            }

            if (idx + 1 < columns.Count &&
                Math.Abs(columns[idx].Column.WidthFraction + columns[idx + 1].Column.WidthFraction - 1.0) < 0.01)
            {
                int sum2 = widths[idx] + config.GapsIn + widths[idx + 1];
                if (sum2 != viewport.Width)
                {
                    widths[idx + 1] = Math.Max(220, viewport.Width - config.GapsIn - widths[idx]);
                }
                idx += 2;
                continue;
            }

            idx++;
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
        var activeCols = GetActiveColumns(ws);
        var widths = ComputeAllColumnWidthsPx(activeCols, viewport, config);
        int total = ComputeTotalStripWidth(widths, config.GapsIn);
        return Math.Max(0, total - viewport.Width);
    }

    public static double ClampScrollX(double scrollX, WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        double max = ComputeMaxScrollX(ws, viewport, config);
        return Math.Clamp(scrollX, 0.0, max);
    }

    public static IReadOnlyList<int> ComputeSnapStops(WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        var activeCols = GetActiveColumns(ws);
        if (activeCols.Count == 0)
        {
            return [0];
        }

        var widths = ComputeAllColumnWidthsPx(activeCols, viewport, config);
        int maxScroll = Math.Max(0, ComputeTotalStripWidth(widths, config.GapsIn) - viewport.Width);
        var rawStops = new List<int>((activeCols.Count * 2) + 2) { 0, maxScroll };

        int stripX = 0;
        for (int i = 0; i < activeCols.Count; i++)
        {
            int colLeft = stripX;
            rawStops.Add(Math.Clamp(colLeft, 0, maxScroll));
            if (widths[i] > viewport.Width)
            {
                rawStops.Add(Math.Clamp(colLeft + widths[i] - viewport.Width, 0, maxScroll));
            }
            stripX += widths[i] + config.GapsIn;
        }

        rawStops.Sort();
        var dedup = new List<int>(rawStops.Count);
        foreach (int s in rawStops)
        {
            if (dedup.Count == 0 || s - dedup[^1] > 2)
            {
                dedup.Add(s);
            }
        }
        return dedup;
    }

    public static double ComputeScrollXToRevealColumn(
        WorkspaceState ws,
        int sourceColumnIndex,
        RectPx viewport,
        HuperConfig config,
        bool center)
    {
        var activeCols = GetActiveColumns(ws);
        int activeIdx = -1;
        for (int i = 0; i < activeCols.Count; i++)
        {
            if (activeCols[i].SourceIndex == sourceColumnIndex)
            {
                activeIdx = i;
                break;
            }
        }

        if (activeIdx < 0)
        {
            return ClampScrollX(ws.TargetScrollX, ws, viewport, config);
        }

        var widths = ComputeAllColumnWidthsPx(activeCols, viewport, config);
        int colLeft = 0;
        for (int i = 0; i < activeIdx; i++)
        {
            colLeft += widths[i] + config.GapsIn;
        }
        int colWidth = widths[activeIdx];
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
        var activeCols = GetActiveColumns(ws);
        if (activeCols.Count == 0)
        {
            return result;
        }

        var widths = ComputeAllColumnWidthsPx(activeCols, viewport, config);
        int maxScroll = Math.Max(0, ComputeTotalStripWidth(widths, config.GapsIn) - viewport.Width);
        int scrollOffset = Math.Clamp((int)Math.Round(ws.ScrollX), 0, maxScroll);
        int stripX = 0;

        for (int c = 0; c < activeCols.Count; c++)
        {
            var handles = activeCols[c].TiledHandles;
            int colW = widths[c];
            int screenX = viewport.X + stripX - scrollOffset;

            int activeCount = handles.Count;
            int totalGapY = config.GapsIn * (activeCount - 1);
            int baseH = Math.Max(120, (viewport.Height - totalGapY) / activeCount);
            int curY = viewport.Y;

            for (int r = 0; r < activeCount; r++)
            {
                nint hwnd = handles[r];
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
        var activeCols = GetActiveColumns(ws);
        var widths = ComputeAllColumnWidthsPx(activeCols, viewport, config);
        int stripX = 0;

        for (int c = 0; c < activeCols.Count; c++)
        {
            var handles = activeCols[c].TiledHandles;
            int colW = widths[c];
            int totalGapY = config.GapsIn * (handles.Count - 1);
            int baseH = Math.Max(120, (viewport.Height - totalGapY) / handles.Count);
            int curY = viewport.Y;

            for (int r = 0; r < handles.Count; r++)
            {
                int h = (r == handles.Count - 1) ? Math.Max(120, viewport.Bottom - curY) : baseH;
                result.Add((handles[r], new RectPx(viewport.X + stripX, curY, colW, h)));
                curY += h + config.GapsIn;
            }

            stripX += colW + config.GapsIn;
        }

        return result;
    }
}
