using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

/// <summary>
/// Unbounded 2D infinite desktop canvas: windows retain full comfortable sizes and pan freely across (ScrollX, ScrollY).
/// </summary>
public static class InfiniteCanvasLayoutEngine
{
    public static RectPx AllocateInitialWorldRect(WorkspaceState ws, RectPx viewport, HuperConfig config)
    {
        int defaultW = Math.Clamp((int)Math.Round(viewport.Width * 0.48), 520, 960);
        int defaultH = Math.Clamp((int)Math.Round(viewport.Height * 0.88), 440, viewport.Height);

        int baseX = (int)Math.Round(ws.TargetScrollX) + viewport.X;
        int baseY = (int)Math.Round(ws.TargetScrollY) + viewport.Y;

        var existing = ws.Windows.Values
            .Where(w => w.Mode == WindowMode.Tiled && w.CanvasWorldRect is not null)
            .Select(w => w.CanvasWorldRect!.Value)
            .ToList();

        if (existing.Count == 0)
        {
            return new RectPx(baseX, baseY, defaultW, defaultH);
        }

        // Try placing beside the rightmost visible or focused window first, then cascade rows.
        int candidateX = existing.Max(r => r.Right) + config.GapsIn;
        int candidateY = baseY;
        var candidate = new RectPx(candidateX, candidateY, defaultW, defaultH);

        for (int attempt = 0; attempt < 64; attempt++)
        {
            if (!existing.Any(r => r.Intersects(candidate)))
            {
                return candidate;
            }
            candidate = new RectPx(candidate.X + defaultW + config.GapsIn, candidate.Y, defaultW, defaultH);
        }

        return candidate;
    }

    public static IReadOnlyList<WindowPlacementCommand> ComputePlacements(
        WorkspaceState ws,
        RectPx viewport,
        RectPx monitorBounds,
        HuperConfig config)
    {
        var result = new List<WindowPlacementCommand>();
        int scrollX = (int)Math.Round(ws.ScrollX);
        int scrollY = (int)Math.Round(ws.ScrollY);

        foreach (var win in ws.Windows.Values)
        {
            if (win.Mode != WindowMode.Tiled)
            {
                continue;
            }

            var world = win.CanvasWorldRect ?? AllocateInitialWorldRect(ws, viewport, config);
            win.CanvasWorldRect ??= world;

            var screenRect = new RectPx(world.X - scrollX, world.Y - scrollY, world.Width, world.Height);
            var kind = ViewportCalculator.ClassifyScreenRect(screenRect, viewport, monitorBounds);

            if (kind == PlacementKind.ParkedOffScreen)
            {
                screenRect = ViewportCalculator.ComputeParkRect(viewport, monitorBounds, screenRect);
            }

            result.Add(new WindowPlacementCommand(
                win.Hwnd,
                screenRect,
                win.FrameInsets,
                kind,
                ws.FocusedHwnd == win.Hwnd));
        }

        return result;
    }
}
