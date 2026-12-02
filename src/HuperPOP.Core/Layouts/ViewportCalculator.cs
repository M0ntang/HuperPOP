using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Layouts;

public static class ViewportCalculator
{
    public static RectPx ComputeUsableViewport(RectPx workArea, HuperConfig config, bool dockVisible)
    {
        int bottomReserve = dockVisible
            ? config.DockHeightPx + config.DockBottomMarginPx + config.GapsOut
            : config.GapsOut;

        return workArea.Deflate(
            config.GapsOut,
            config.GapsOut,
            config.GapsOut,
            bottomReserve);
    }

    public static RectPx ComputeParkRect(RectPx workArea, RectPx monitorBounds, RectPx? currentRect = null)
    {
        int w = currentRect?.Width > 0 ? currentRect.Value.Width : Math.Max(640, workArea.Width / 2);
        int h = currentRect?.Height > 0 ? currentRect.Value.Height : Math.Max(480, workArea.Height - 100);
        return new RectPx(workArea.X, monitorBounds.Bottom + 240, w, h);
    }

    public static PlacementKind ClassifyScreenRect(RectPx rect, RectPx viewport, RectPx monitorBounds)
    {
        if (rect.X >= viewport.X - 2 &&
            rect.Right <= viewport.Right + 2 &&
            rect.Y >= viewport.Y - 2 &&
            rect.Bottom <= viewport.Bottom + 2)
        {
            return PlacementKind.Visible;
        }

        int marginX = Math.Max(480, monitorBounds.Width / 3);
        int marginY = Math.Max(360, monitorBounds.Height / 3);
        if (rect.Right < monitorBounds.X - marginX ||
            rect.X > monitorBounds.Right + marginX ||
            rect.Bottom < monitorBounds.Y - marginY ||
            rect.Y > monitorBounds.Bottom + marginY)
        {
            return PlacementKind.ParkedOffScreen;
        }

        return PlacementKind.EdgeSlide;
    }
}
