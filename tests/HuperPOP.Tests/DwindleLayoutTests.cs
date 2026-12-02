using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class DwindleLayoutTests
{
    [Fact]
    public void Dwindle_ThreeWindows_SplitsFirstLeftAndTwoRightStacked()
    {
        var config = new HuperConfig { GapsIn = 10 };
        var viewport = new RectPx(12, 12, 1896, 938);
        var ws = new WorkspaceState(1) { LayoutKind = WorkspaceLayoutKind.Dwindle };
        for (int i = 1; i <= 3; i++)
        {
            ws.Windows[i] = new ManagedWindow(i, $"W{i}", "App", WindowMode.Tiled, FrameInsets.Zero);
            ws.Columns.Add(new StripColumn(0.5, [i]));
        }

        var placements = DwindleLayoutEngine.ComputeDwindlePlacements(ws, viewport, config);
        Assert.Equal(3, placements.Count);

        var r1 = placements[0].VisibleRect;
        var r2 = placements[1].VisibleRect;
        var r3 = placements[2].VisibleRect;

        Assert.Equal(viewport.X, r1.X);
        Assert.Equal(viewport.Height, r1.Height);
        Assert.Equal(config.GapsIn, r2.X - r1.Right);
        Assert.Equal(r2.X, r3.X);
        Assert.Equal(config.GapsIn, r3.Y - r2.Bottom);
        Assert.False(r1.Intersects(r2));
        Assert.False(r2.Intersects(r3));
    }

    [Fact]
    public void Monocle_AllTiledWindowsFillFullViewport()
    {
        var viewport = new RectPx(12, 12, 1896, 938);
        var ws = new WorkspaceState(1) { LayoutKind = WorkspaceLayoutKind.Monocle };
        ws.Windows[1] = new ManagedWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        ws.Windows[2] = new ManagedWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        ws.Columns.Add(new StripColumn(0.5, [1]));
        ws.Columns.Add(new StripColumn(0.5, [2]));

        var placements = DwindleLayoutEngine.ComputeMonoclePlacements(ws, viewport);
        Assert.All(placements, p => Assert.Equal(viewport, p.VisibleRect));
    }
}
