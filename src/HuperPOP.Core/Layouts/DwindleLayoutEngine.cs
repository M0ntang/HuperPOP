using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

/// <summary>
/// Hyprland-style binary spiral Dwindle layout and Monocle full-viewport layout.
/// </summary>
public static class DwindleLayoutEngine
{
    public static IReadOnlyList<WindowPlacementCommand> ComputeDwindlePlacements(
        WorkspaceState ws,
        RectPx viewport,
        HuperConfig config)
    {
        var tiled = GetOrderedTiledWindows(ws);
        var result = new List<WindowPlacementCommand>(tiled.Count);
        if (tiled.Count == 0)
        {
            return result;
        }

        RectPx remaining = viewport;
        for (int i = 0; i < tiled.Count; i++)
        {
            var win = tiled[i];
            RectPx cell;
            if (i == tiled.Count - 1)
            {
                cell = remaining;
            }
            else if (i % 2 == 0)
            {
                // Split horizontally (left / right)
                int leftW = Math.Max(180, (remaining.Width - config.GapsIn) / 2);
                cell = new RectPx(remaining.X, remaining.Y, leftW, remaining.Height);
                remaining = new RectPx(
                    cell.Right + config.GapsIn,
                    remaining.Y,
                    Math.Max(180, remaining.Right - (cell.Right + config.GapsIn)),
                    remaining.Height);
            }
            else
            {
                // Split vertically (top / bottom)
                int topH = Math.Max(120, (remaining.Height - config.GapsIn) / 2);
                cell = new RectPx(remaining.X, remaining.Y, remaining.Width, topH);
                remaining = new RectPx(
                    remaining.X,
                    cell.Bottom + config.GapsIn,
                    remaining.Width,
                    Math.Max(120, remaining.Bottom - (cell.Bottom + config.GapsIn)));
            }

            result.Add(new WindowPlacementCommand(
                win.Hwnd,
                cell,
                win.FrameInsets,
                PlacementKind.Visible,
                ws.FocusedHwnd == win.Hwnd));
        }

        return result;
    }

    public static IReadOnlyList<WindowPlacementCommand> ComputeMonoclePlacements(
        WorkspaceState ws,
        RectPx viewport)
    {
        var tiled = GetOrderedTiledWindows(ws);
        var result = new List<WindowPlacementCommand>(tiled.Count);
        foreach (var win in tiled)
        {
            result.Add(new WindowPlacementCommand(
                win.Hwnd,
                viewport,
                win.FrameInsets,
                PlacementKind.Visible,
                ws.FocusedHwnd == win.Hwnd));
        }
        return result;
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
