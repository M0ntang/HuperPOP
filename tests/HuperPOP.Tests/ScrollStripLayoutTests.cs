using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class ScrollStripLayoutTests
{
    private static readonly RectPx WorkArea = new(0, 0, 1920, 1028);
    private static readonly RectPx MonitorBounds = new(0, 0, 1920, 1080);

    [Fact]
    public void SingleWindow_StretchesFullWorkArea_ZeroGaps()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        Assert.Equal(WorkArea, viewport);

        var ws = CreateWorkspaceWithWindows(1);
        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        Assert.Single(placements);
        Assert.Equal(WorkArea, placements[0].VisibleRect);
        Assert.Equal(PlacementKind.Visible, placements[0].Kind);
    }

    [Fact]
    public void TwoWindows_ZeroGaps_FitSideBySideWithExactEdgeTouch()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        Assert.Equal(WorkArea, viewport);

        var ws = CreateWorkspaceWithWindows(1, 2);
        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        Assert.Equal(2, placements.Count);
        var left = placements[0].VisibleRect;
        var right = placements[1].VisibleRect;

        Assert.Equal(new RectPx(0, 0, 960, 1028), left);
        Assert.Equal(new RectPx(960, 0, 960, 1028), right);
        Assert.Equal(left.Right, right.X);
        Assert.False(left.Intersects(right));
    }

    [Fact]
    public void TwoWindows_WithCustomGaps_FitSideBySideWithExactGap()
    {
        var config = new HuperConfig { GapsIn = 10, GapsOut = 12 };
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        Assert.Equal(new RectPx(12, 12, 1896, 1004), viewport);

        var ws = CreateWorkspaceWithWindows(1, 2);
        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        var left = placements[0].VisibleRect;
        var right = placements[1].VisibleRect;
        Assert.Equal(config.GapsIn, right.X - left.Right);
        Assert.Equal(viewport.Right, right.Right);
    }

    [Fact]
    public void OddViewportWidth_TwoHalfColumns_HaveZeroRoundingSeam()
    {
        var config = new HuperConfig();
        var oddWorkArea = new RectPx(0, 0, 1921, 1028);
        var viewport = ViewportCalculator.ComputeUsableViewport(oddWorkArea, config);
        var ws = CreateWorkspaceWithWindows(1, 2);

        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        var left = placements[0].VisibleRect;
        var right = placements[1].VisibleRect;
        Assert.Equal(0, right.X - left.Right);
        Assert.Equal(viewport.Right, right.Right);
    }

    [Fact]
    public void FourWindows_ExtendsInfinitelyBeyondViewport_AndScrollsCleanly()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        var ws = CreateWorkspaceWithWindows(1, 2, 3, 4);

        var initial = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);
        Assert.Equal(4, initial.Count);
        Assert.True(initial[2].VisibleRect.X >= viewport.Right);
        Assert.Equal(PlacementKind.EdgeSlide, initial[2].Kind);
        Assert.Equal(PlacementKind.ParkedOffScreen, initial[3].Kind);

        double colStep = initial[1].VisibleRect.X - initial[0].VisibleRect.X;
        ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(colStep, ws, viewport, config);
        ws.ScrollX = ws.TargetScrollX;

        var scrolled = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);
        Assert.Equal(viewport.X, scrolled[1].VisibleRect.X);
        Assert.Equal(viewport.Right, scrolled[2].VisibleRect.Right);
        Assert.Equal(PlacementKind.Visible, scrolled[1].Kind);
        Assert.Equal(PlacementKind.Visible, scrolled[2].Kind);
    }

    [Fact]
    public void StackedColumn_SplitsHeightEvenlyAcrossWindowsInColumn()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        var ws = CreateWorkspaceWithWindows(1, 2);
        ws.Columns[0].WindowHandles.Add(99);
        ws.Windows[99] = new ManagedWindow(99, "Stacked", "App", WindowMode.Tiled, FrameInsets.Zero);

        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);
        var top = placements.Single(p => p.Hwnd == 1).VisibleRect;
        var bottom = placements.Single(p => p.Hwnd == 99).VisibleRect;

        Assert.Equal(top.X, bottom.X);
        Assert.Equal(top.Width, bottom.Width);
        Assert.Equal(0, bottom.Y - top.Bottom);
        Assert.Equal(viewport.Bottom, bottom.Bottom);
    }

    [Fact]
    public void EnsureColumnVisible_ScrollsMinimalDistanceToRevealTargetColumn()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        var ws = CreateWorkspaceWithWindows(1, 2, 3, 4);

        double newScroll = ScrollStripLayoutEngine.ComputeScrollXToRevealColumn(ws, 2, viewport, config, center: false);
        ws.ScrollX = newScroll;
        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        Assert.True(placements[2].VisibleRect.X >= viewport.X);
        Assert.True(placements[2].VisibleRect.Right <= viewport.Right);
    }

    [Fact]
    public void ComputeAllColumnWidthsPx_TwoUnevenNonMaximizedColumns_AlwaysFillFullViewportZeroGap()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        var ws = new WorkspaceState(1);
        ws.Windows[1] = new ManagedWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        ws.Windows[2] = new ManagedWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        ws.Columns.Add(new StripColumn(0.35, [1]));
        ws.Columns.Add(new StripColumn(0.35, [2]));

        var placements = ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, config);

        Assert.Equal(2, placements.Count);
        Assert.Equal(viewport.X, placements[0].VisibleRect.X);
        Assert.Equal(0, placements[1].VisibleRect.X - placements[0].VisibleRect.Right);
        Assert.Equal(viewport.Right, placements[1].VisibleRect.Right);
    }

    [Fact]
    public void ComputeSnapStops_ReturnsColumnBoundaryAlignedPositions()
    {
        var config = new HuperConfig();
        var viewport = ViewportCalculator.ComputeUsableViewport(WorkArea, config);
        var ws = CreateWorkspaceWithWindows(1, 2, 3, 4);

        var stops = ScrollStripLayoutEngine.ComputeSnapStops(ws, viewport, config);

        Assert.Equal(new[] { 0, 960, 1920 }, stops);
    }

    private static WorkspaceState CreateWorkspaceWithWindows(params long[] hwnds)
    {
        var ws = new WorkspaceState(1);
        foreach (var h in hwnds)
        {
            var win = new ManagedWindow((nint)h, $"Win{h}", "TestApp", WindowMode.Tiled, FrameInsets.Zero);
            ws.Windows[(nint)h] = win;
            ws.Columns.Add(new StripColumn(0.5, [(nint)h]));
        }
        return ws;
    }
}
