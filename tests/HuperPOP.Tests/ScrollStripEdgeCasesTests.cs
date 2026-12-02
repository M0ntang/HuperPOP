using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Workspace;
using Xunit;

namespace HuperPOP.Tests;

public sealed class ScrollStripEdgeCasesTests
{
    private static readonly RectPx WorkArea = new(0, 0, 1920, 1028);
    private static readonly RectPx MonitorBounds = new(0, 0, 1920, 1080);

    [Fact]
    public void AutoHideDock_ReclaimsDockHeightIntoViewport()
    {
        var config = new HuperConfig { GapsOut = 12, DockHeightPx = 56, DockBottomMarginPx = 10 };
        var visible = ViewportCalculator.ComputeUsableViewport(WorkArea, config, dockVisible: true);
        var hidden = ViewportCalculator.ComputeUsableViewport(WorkArea, config, dockVisible: false);

        Assert.Equal(56 + 10, hidden.Height - visible.Height);
    }

    [Fact]
    public void ScrollStripByPixels_ScrollsAndClampsAtStripBounds()
    {
        var config = new HuperConfig();
        var mgr = new WorkspaceManager(config, WorkArea, MonitorBounds);
        for (int i = 1; i <= 5; i++)
        {
            mgr.AdoptWindow(i, $"W{i}", "App", WindowMode.Tiled, FrameInsets.Zero);
        }

        mgr.ScrollStripByPixels(-99999);
        Assert.Equal(0, mgr.GetWorkspace(1).TargetScrollX);

        mgr.ScrollStripByPixels(99999);
        double maxScroll = ScrollStripLayoutEngine.ComputeMaxScrollX(mgr.GetWorkspace(1),
            ViewportCalculator.ComputeUsableViewport(WorkArea, config, true), config);
        Assert.Equal(maxScroll, mgr.GetWorkspace(1).TargetScrollX);
        Assert.True(maxScroll > 0);
    }

    [Fact]
    public void PanCanvas_AllowsUnboundedNegativeAndPositiveCoordinates()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.SetLayoutMode(WorkspaceLayoutKind.InfiniteCanvas2D);
        mgr.AdoptWindow(1, "CanvasWin", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.PanCanvas(-1500, -800);
        Assert.Equal(-1500, mgr.GetWorkspace(1).TargetScrollX);
        Assert.Equal(-800, mgr.GetWorkspace(1).TargetScrollY);

        mgr.PanCanvas(4000, 2000);
        Assert.Equal(2500, mgr.GetWorkspace(1).TargetScrollX);
        Assert.Equal(1200, mgr.GetWorkspace(1).TargetScrollY);
    }

    [Fact]
    public void ResizeColumnWidthDelta_ClampsBetweenMinAndMaxFraction()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        mgr.AdjustColumnWidthFraction(1, 5.0);
        Assert.Equal(1.0, mgr.GetWorkspace(1).Columns[0].WidthFraction);

        mgr.AdjustColumnWidthFraction(1, -5.0);
        Assert.Equal(0.2, mgr.GetWorkspace(1).Columns[0].WidthFraction);
    }
}
