using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class Grid2x2LayoutTests
{
    private static readonly RectPx WorkArea = new(0, 0, 1920, 1028);
    private static readonly RectPx MonitorBounds = new(0, 0, 1920, 1080);

    [Fact]
    public void Grid2x2_OneWindow_FillsFullWorkArea()
    {
        var ws = CreateGridWorkspace(1);
        var placements = Grid2x2LayoutEngine.ComputePlacements(ws, WorkArea, MonitorBounds, new HuperConfig());

        Assert.Single(placements);
        Assert.Equal(WorkArea, placements[0].VisibleRect);
    }

    [Fact]
    public void Grid2x2_ThreeWindows_LeftFullAndRightStackedTwoRows()
    {
        var ws = CreateGridWorkspace(1, 2, 3);
        var placements = Grid2x2LayoutEngine.ComputePlacements(ws, WorkArea, MonitorBounds, new HuperConfig());

        Assert.Equal(3, placements.Count);
        Assert.Equal(new RectPx(0, 0, 960, 1028), placements[0].VisibleRect);
        Assert.Equal(new RectPx(960, 0, 960, 514), placements[1].VisibleRect);
        Assert.Equal(new RectPx(960, 514, 960, 514), placements[2].VisibleRect);
    }

    [Fact]
    public void Grid2x2_FourWindows_FormsExactFourEqualRectanglesWithZeroGaps()
    {
        var ws = CreateGridWorkspace(1, 2, 3, 4);
        var placements = Grid2x2LayoutEngine.ComputePlacements(ws, WorkArea, MonitorBounds, new HuperConfig());

        Assert.Equal(4, placements.Count);
        Assert.Equal(new RectPx(0, 0, 960, 514), placements[0].VisibleRect);
        Assert.Equal(new RectPx(0, 514, 960, 514), placements[1].VisibleRect);
        Assert.Equal(new RectPx(960, 0, 960, 514), placements[2].VisibleRect);
        Assert.Equal(new RectPx(960, 514, 960, 514), placements[3].VisibleRect);
    }

    [Fact]
    public void Grid2x2_SixWindows_ExtendsScrollableThirdColumn()
    {
        var ws = CreateGridWorkspace(1, 2, 3, 4, 5, 6);
        var initial = Grid2x2LayoutEngine.ComputePlacements(ws, WorkArea, MonitorBounds, new HuperConfig());

        Assert.Equal(6, initial.Count);
        Assert.Equal(PlacementKind.EdgeSlide, initial[4].Kind);
        Assert.Equal(1920, initial[4].VisibleRect.X);
        Assert.Equal(new RectPx(1920, 514, 960, 514), initial[5].VisibleRect);
    }

    private static WorkspaceState CreateGridWorkspace(params long[] hwnds)
    {
        var ws = new WorkspaceState(1) { LayoutKind = WorkspaceLayoutKind.Grid2x2 };
        foreach (var h in hwnds)
        {
            ws.Windows[(nint)h] = new ManagedWindow((nint)h, $"W{h}", "App", WindowMode.Tiled, FrameInsets.Zero);
            ws.Columns.Add(new StripColumn(0.5, [(nint)h]));
        }
        return ws;
    }
}
