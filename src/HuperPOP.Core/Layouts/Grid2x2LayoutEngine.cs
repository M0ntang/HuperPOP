using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

/// <summary>
/// 2-row x 2-column grid layout (4 equal rectangles on screen, extending horizontally for 5+ windows).
/// 1 window = 100%, 2 windows = 50/50 columns, 3 windows = left full + right 2 rows, 4 windows = 2x2 grid.
/// </summary>
public static class Grid2x2LayoutEngine
{
    public static double ComputeMaxScrollX(WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        var tiled = GetOrderedTiledWindows(ws);
        int colCount = ComputeColumnCount(tiled.Count);
        if (colCount <= 2) return 0;

        int colW = ScrollStripLayoutEngine.ComputeColumnWidthPx(0.5, viewport.Width, config.GapsIn);
        int total = (colW * colCount) + (config.GapsIn * (colCount - 1));
        return Math.Max(0, total - viewport.Width);
    }

    public static IReadOnlyList<int> ComputeSnapStops(WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        var tiled = GetOrderedTiledWindows(ws);
        int colCount = ComputeColumnCount(tiled.Count);
        int maxScroll = (int)Math.Round(ComputeMaxScrollX(ws, viewport, config));
        if (colCount <= 2 || maxScroll <= 0)
        {
            return [0];
        }

        int colW1 = ScrollStripLayoutEngine.ComputeColumnWidthPx(0.5, viewport.Width, config.GapsIn);
        int colW2 = Math.Max(220, viewport.Width - config.GapsIn - colW1);
        var stops = new List<int> { 0, maxScroll };
        int stripX = 0;
        for (int c = 0; c < colCount; c++)
        {
            int colW = (c % 2 == 0) ? colW1 : colW2;
            stops.Add(Math.Clamp(stripX, 0, maxScroll));
            stripX += colW + config.GapsIn;
        }
        stops.Sort();
        var dedup = new List<int>(stops.Count);
        foreach (int s in stops)
        {
            if (dedup.Count == 0 || s - dedup[^1] > 2)
            {
                dedup.Add(s);
            }
        }
        return dedup;
    }

    public static double ComputeScrollXToRevealWindow(
        WorkspaceState ws,
        nint hwnd,
        RectPx viewport,
        HuperConfig config)
    {
        var tiled = GetOrderedTiledWindows(ws);
        int maxScroll = (int)Math.Round(ComputeMaxScrollX(ws, viewport, config));
        if (tiled.Count <= 2 || maxScroll <= 0)
        {
            return Math.Clamp(ws.TargetScrollX, 0.0, maxScroll);
        }

        var columns = PartitionIntoGridColumns(tiled);
        int colIdx = -1;
        for (int c = 0; c < columns.Count; c++)
        {
            if (columns[c].Any(w => w.Hwnd == hwnd))
            {
                colIdx = c;
                break;
            }
        }

        if (colIdx < 0)
        {
            return Math.Clamp(ws.TargetScrollX, 0.0, maxScroll);
        }

        int colW1 = ScrollStripLayoutEngine.ComputeColumnWidthPx(0.5, viewport.Width, config.GapsIn);
        int colW2 = Math.Max(220, viewport.Width - config.GapsIn - colW1);
        int colLeft = 0;
        for (int c = 0; c < colIdx; c++)
        {
            colLeft += ((c % 2 == 0) ? colW1 : colW2) + config.GapsIn;
        }
        int colWidth = (colIdx % 2 == 0) ? colW1 : colW2;
        int colRight = colLeft + colWidth;

        double target = ws.TargetScrollX;
        if (colLeft < target)
        {
            target = colLeft;
        }
        else if (colRight > target + viewport.Width)
        {
            target = colRight - viewport.Width;
        }

        return Math.Clamp(target, 0.0, maxScroll);
    }

    public static IReadOnlyList<WindowPlacementCommand> ComputePlacements(
        WorkspaceState ws,
        RectPx viewport,
        RectPx monitorBounds,
        HuperConfig config)
    {
        var tiled = GetOrderedTiledWindows(ws);
        var result = new List<WindowPlacementCommand>(tiled.Count);
        if (tiled.Count == 0)
        {
            return result;
        }

        if (tiled.Count == 1)
        {
            var win = tiled[0];
            win.LastVisibleRect = viewport;
            result.Add(new WindowPlacementCommand(win.Hwnd, viewport, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd));
            return result;
        }

        var columns = PartitionIntoGridColumns(tiled);
        int colW1 = ScrollStripLayoutEngine.ComputeColumnWidthPx(0.5, viewport.Width, config.GapsIn);
        int colW2 = Math.Max(220, viewport.Width - config.GapsIn - colW1);

        int maxScroll = (int)Math.Round(ComputeMaxScrollX(ws, viewport, config));
        int scrollOffset = Math.Clamp((int)Math.Round(ws.ScrollX), 0, maxScroll);
        int stripX = 0;

        for (int c = 0; c < columns.Count; c++)
        {
            int colW = (c % 2 == 0) ? colW1 : colW2;
            int screenX = viewport.X + stripX - scrollOffset;
            var group = columns[c];

            if (group.Count == 1)
            {
                var win = group[0];
                var rect = new RectPx(screenX, viewport.Y, colW, viewport.Height);
                AddPlacement(result, ws, win, rect, viewport, monitorBounds);
            }
            else
            {
                int topH = Math.Max(120, (viewport.Height - config.GapsIn) / 2);
                int bottomH = Math.Max(120, viewport.Height - config.GapsIn - topH);

                AddPlacement(result, ws, group[0], new RectPx(screenX, viewport.Y, colW, topH), viewport, monitorBounds);
                AddPlacement(result, ws, group[1], new RectPx(screenX, viewport.Y + topH + config.GapsIn, colW, bottomH), viewport, monitorBounds);
            }

            stripX += colW + config.GapsIn;
        }

        return result;
    }

    private static int ComputeColumnCount(int windowCount) => windowCount switch
    {
        0 => 0,
        1 => 1,
        2 => 2,
        3 => 2,
        _ => (windowCount + 1) / 2
    };

    private static List<List<ManagedWindow>> PartitionIntoGridColumns(List<ManagedWindow> tiled)
    {
        var cols = new List<List<ManagedWindow>>();
        if (tiled.Count == 2)
        {
            cols.Add([tiled[0]]);
            cols.Add([tiled[1]]);
            return cols;
        }

        if (tiled.Count == 3)
        {
            cols.Add([tiled[0]]);
            cols.Add([tiled[1], tiled[2]]);
            return cols;
        }

        for (int i = 0; i < tiled.Count; i += 2)
        {
            if (i + 1 < tiled.Count)
            {
                cols.Add([tiled[i], tiled[i + 1]]);
            }
            else
            {
                cols.Add([tiled[i]]);
            }
        }
        return cols;
    }

    private static void AddPlacement(
        List<WindowPlacementCommand> result,
        WorkspaceState ws,
        ManagedWindow win,
        RectPx visibleRect,
        RectPx viewport,
        RectPx monitorBounds)
    {
        var kind = ViewportCalculator.ClassifyScreenRect(visibleRect, viewport, monitorBounds);
        if (kind == PlacementKind.ParkedOffScreen)
        {
            visibleRect = ViewportCalculator.ComputeParkRect(viewport, monitorBounds, win.LastVisibleRect ?? visibleRect);
        }
        else
        {
            win.LastVisibleRect = visibleRect;
        }

        result.Add(new WindowPlacementCommand(win.Hwnd, visibleRect, win.FrameInsets, kind, ws.FocusedHwnd == win.Hwnd));
    }

    private static List<ManagedWindow> GetOrderedTiledWindows(WorkspaceState ws)
    {
        var list = new List<ManagedWindow>();
        var seen = new HashSet<nint>();

        foreach (var col in ws.Columns)
        {
            foreach (nint hwnd in col.WindowHandles)
            {
                if (ws.Windows.TryGetValue(hwnd, out var win) && win.Mode == WindowMode.Tiled && seen.Add(hwnd))
                {
                    list.Add(win);
                }
            }
        }

        foreach (var win in ws.Windows.Values)
        {
            if (win.Mode == WindowMode.Tiled && seen.Add(win.Hwnd))
            {
                list.Add(win);
            }
        }

        return list;
    }
}
