using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Workspace;
using Xunit;

namespace HuperPOP.Tests;

public sealed class WorkspaceNavigationAndModesTests
{
    private static readonly RectPx WorkArea = new(0, 0, 1920, 1028);
    private static readonly RectPx MonitorBounds = new(0, 0, 1920, 1080);

    [Fact]
    public void FocusAndMoveDirection_NavigatesStripAndSwapsColumns()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "C", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.SetFocus(1);
        var next = mgr.FocusDirection(Direction.Right);
        Assert.Equal((nint)2, next);

        mgr.MoveWindowDirection(Direction.Right);
        var cols = mgr.GetWorkspace(1).Columns;
        Assert.Equal((nint)1, cols[0].WindowHandles[0]);
        Assert.Equal((nint)3, cols[1].WindowHandles[0]);
        Assert.Equal((nint)2, cols[2].WindowHandles[0]);
    }

    [Fact]
    public void CycleColumnWidth_CyclesThroughPresetsAndUpdatesWidths()
    {
        var config = new HuperConfig();
        var mgr = new WorkspaceManager(config, WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        Assert.Equal(0.5, mgr.GetWorkspace(1).Columns[0].WidthFraction, precision: 3);

        mgr.CycleColumnWidth();
        Assert.Equal(config.WidthPresets[2], mgr.GetWorkspace(1).Columns[0].WidthFraction, precision: 3);

        mgr.CycleColumnWidth();
        Assert.Equal(1.0, mgr.GetWorkspace(1).Columns[0].WidthFraction, precision: 3);

        mgr.CycleColumnWidth();
        Assert.Equal(config.WidthPresets[0], mgr.GetWorkspace(1).Columns[0].WidthFraction, precision: 3);
    }

    [Fact]
    public void ToggleFullscreen_FillsEntireMonitorBoundsAndRestoresPreviousMode()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        mgr.ToggleFullscreen();
        var placements = mgr.ComputeTargetPlacements();
        Assert.Equal(MonitorBounds, placements.Single(p => p.Hwnd == 1).VisibleRect);

        mgr.ToggleFullscreen();
        placements = mgr.ComputeTargetPlacements();
        Assert.NotEqual(MonitorBounds, placements.Single(p => p.Hwnd == 1).VisibleRect);
    }

    [Fact]
    public void ToggleFloating_AndCenterColumn_WorkCleanly()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        mgr.ToggleFloating();
        Assert.Equal(WindowMode.Floating, mgr.GetWorkspace(1).Windows[1].Mode);

        mgr.ToggleFloating();
        Assert.Equal(WindowMode.Tiled, mgr.GetWorkspace(1).Windows[1].Mode);

        mgr.CenterFocusedColumn();
        Assert.Equal(0.0, mgr.GetWorkspace(1).TargetScrollX);
    }

    [Fact]
    public void CycleLayoutMode_TransitionsThroughAllFourLayouts()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        Assert.Equal(WorkspaceLayoutKind.ScrollStrip, mgr.GetWorkspace(1).LayoutKind);

        mgr.CycleLayoutMode();
        Assert.Equal(WorkspaceLayoutKind.InfiniteCanvas2D, mgr.GetWorkspace(1).LayoutKind);

        mgr.CycleLayoutMode();
        Assert.Equal(WorkspaceLayoutKind.Dwindle, mgr.GetWorkspace(1).LayoutKind);

        mgr.CycleLayoutMode();
        Assert.Equal(WorkspaceLayoutKind.Monocle, mgr.GetWorkspace(1).LayoutKind);

        mgr.CycleLayoutMode();
        Assert.Equal(WorkspaceLayoutKind.ScrollStrip, mgr.GetWorkspace(1).LayoutKind);
    }

    [Fact]
    public void RemoveWindow_PromotesNeighborAndClearsEmptyColumn()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        mgr.RemoveWindow(1);

        Assert.Single(mgr.GetWorkspace(1).Columns);
        Assert.Equal((nint)2, mgr.GetWorkspace(1).FocusedHwnd);
    }

    [Fact]
    public void FocusDirection_RecoversFromFloatingFocusToActiveTiledColumn()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "Float", "App", WindowMode.Floating, FrameInsets.Zero);

        mgr.SetFocus(3);
        Assert.Equal((nint)3, mgr.GetWorkspace(1).FocusedHwnd);

        var nextRight = mgr.FocusDirection(Direction.Right);
        Assert.Equal((nint)1, nextRight);

        mgr.SetFocus(3);
        var nextLeft = mgr.FocusDirection(Direction.Left);
        Assert.Equal((nint)2, nextLeft);
    }

    [Fact]
    public void MoveWindowDirection_SkipsFullscreenColumns_PreservesFocusAndScrollsStripAndGrid2x2()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "FS", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "C", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(4, "D", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.SetFocus(2);
        mgr.ToggleFullscreen();
        Assert.Equal(WindowMode.Fullscreen, mgr.GetWorkspace(1).Windows[2].Mode);

        mgr.SetFocus(1);
        Assert.False(mgr.MoveWindowDirection(Direction.Left));
        Assert.True(mgr.MoveWindowDirection(Direction.Right));
        Assert.True(mgr.MoveWindowDirection(Direction.Right));
        Assert.Equal((nint)1, mgr.GetWorkspace(1).FocusedHwnd);

        var cols = mgr.GetWorkspace(1).Columns;
        Assert.Equal((nint)3, cols[0].WindowHandles[0]);
        Assert.Equal((nint)2, cols[1].WindowHandles[0]);
        Assert.Equal((nint)4, cols[2].WindowHandles[0]);
        Assert.Equal((nint)1, cols[3].WindowHandles[0]);
        Assert.True(mgr.GetWorkspace(1).TargetScrollX > 0);

        mgr.AdoptWindow(5, "E", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(6, "F", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.ApplyColumnPreset(4);
        mgr.SetFocus(3);
        mgr.GetWorkspace(1).TargetScrollX = 900;
        Assert.True(mgr.MoveWindowDirection(Direction.Right));
        Assert.True(mgr.GetWorkspace(1).TargetScrollX < 900);
    }

    [Fact]
    public void MoveWindowDirection_InInfiniteCanvas2D_NudgesCanvasWorldRect()
    {
        var mgr = new WorkspaceManager(new HuperConfig { WheelScrollStepPx = 120 }, WorkArea, MonitorBounds);
        mgr.SetLayoutMode(WorkspaceLayoutKind.InfiniteCanvas2D);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        var before = mgr.GetWorkspace(1).Windows[1].CanvasWorldRect!.Value;
        Assert.True(mgr.MoveWindowDirection(Direction.Right));
        Assert.True(mgr.MoveWindowDirection(Direction.Down));
        var after = mgr.GetWorkspace(1).Windows[1].CanvasWorldRect!.Value;

        Assert.Equal(before.X + 120, after.X);
        Assert.Equal(before.Y + 120, after.Y);
    }
}
