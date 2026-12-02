using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class InfiniteCanvasLayoutTests
{
    [Fact]
    public void PlaceNewWindow_AvoidsOverlapWithExistingWindows()
    {
        var config = new HuperConfig();
        var viewport = new RectPx(12, 12, 1896, 938);
        var ws = new WorkspaceState(1) { LayoutKind = WorkspaceLayoutKind.InfiniteCanvas2D };

        var firstRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ws, viewport, config);
        ws.Windows[1] = new ManagedWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero) { CanvasWorldRect = firstRect };

        var secondRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ws, viewport, config);
        Assert.False(firstRect.Intersects(secondRect));
        Assert.True(secondRect.X >= firstRect.Right + config.GapsIn);
    }

    [Fact]
    public void ComputePlacements_AppliesArbitraryNegativeAndPositivePanCoordinates()
    {
        var config = new HuperConfig();
        var viewport = new RectPx(12, 12, 1896, 938);
        var monitor = new RectPx(0, 0, 1920, 1080);
        var ws = new WorkspaceState(1) { LayoutKind = WorkspaceLayoutKind.InfiniteCanvas2D };

        ws.Windows[1] = new ManagedWindow(1, "Origin", "App", WindowMode.Tiled, FrameInsets.Zero)
        {
            CanvasWorldRect = new RectPx(20, 20, 900, 800)
        };
        ws.Windows[2] = new ManagedWindow(2, "FarAway", "App", WindowMode.Tiled, FrameInsets.Zero)
        {
            CanvasWorldRect = new RectPx(50000, -40000, 900, 800)
        };

        ws.ScrollX = -100;
        ws.ScrollY = 50;

        var placements = InfiniteCanvasLayoutEngine.ComputePlacements(ws, viewport, monitor, config);

        var p1 = placements.Single(p => p.Hwnd == 1);
        Assert.Equal(new RectPx(120, -30, 900, 800), p1.VisibleRect);
        Assert.Equal(PlacementKind.EdgeSlide, p1.Kind);

        var p2 = placements.Single(p => p.Hwnd == 2);
        Assert.Equal(PlacementKind.ParkedOffScreen, p2.Kind);
    }
}
