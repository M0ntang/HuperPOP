using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Workspace;
using Xunit;

namespace HuperPOP.Tests;

public sealed class WorkspaceManagerTests
{
    private static readonly RectPx WorkArea = new(0, 0, 1920, 1028);
    private static readonly RectPx MonitorBounds = new(0, 0, 1920, 1080);

    [Fact]
    public void AdoptWindows_InsertsBesideFocusedAndMaintainsTwoUpSideBySide()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "Alpha", "Code", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Beta", "wt", WindowMode.Tiled, FrameInsets.Zero);

        var placements = mgr.ComputeTargetPlacements();
        var a = placements.Single(p => p.Hwnd == 1);
        var b = placements.Single(p => p.Hwnd == 2);

        Assert.Equal(PlacementKind.Visible, a.Kind);
        Assert.Equal(PlacementKind.Visible, b.Kind);
        Assert.Equal(0, b.VisibleRect.X - a.VisibleRect.Right);
    }

    [Fact]
    public void ClosingOrFloatingSecondWindow_StretchesRemainingWindowToFullWorkArea()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "Alpha", "Code", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Beta", "AmneziaVPN", WindowMode.Tiled, FrameInsets.Zero);

        mgr.ApplyFloatingAppsPolicy(["AmneziaVPN"], []);
        var placements = mgr.ComputeTargetPlacements();
        var alpha = placements.Single(p => p.Hwnd == 1);
        var beta = placements.Single(p => p.Hwnd == 2);

        Assert.Equal(WorkArea, alpha.VisibleRect);
        Assert.Equal(WindowMode.Floating, mgr.FindWindow(2)!.Mode);
        Assert.Equal(PlacementKind.Visible, beta.Kind);

        mgr.ApplyFloatingAppsPolicy([], []);
        placements = mgr.ComputeTargetPlacements();
        Assert.Equal(WindowMode.Tiled, mgr.FindWindow(2)!.Mode);
        Assert.Equal(960, placements.Single(p => p.Hwnd == 1).VisibleRect.Width);
    }

    [Fact]
    public void SwitchWorkspace_ParksInactiveWindowsPreservingSizeAndRestoresOnReturn()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "Alpha", "Code", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Beta", "wt", WindowMode.Tiled, FrameInsets.Zero);

        var before = mgr.ComputeTargetPlacements().ToDictionary(p => p.Hwnd, p => p.VisibleRect);

        mgr.SwitchWorkspace(2);
        var parked = mgr.ComputeTargetPlacements().ToDictionary(p => p.Hwnd, p => p);

        Assert.Equal(2, mgr.ActiveWorkspaceId);
        Assert.Equal(PlacementKind.ParkedOffScreen, parked[1].Kind);
        Assert.True(parked[1].VisibleRect.Y > MonitorBounds.Bottom);
        Assert.Equal(before[1].Width, parked[1].VisibleRect.Width);
        Assert.Equal(before[1].Height, parked[1].VisibleRect.Height);

        mgr.SwitchWorkspace(1);
        var restored = mgr.ComputeTargetPlacements().ToDictionary(p => p.Hwnd, p => p.VisibleRect);
        Assert.Equal(before[1], restored[1]);
        Assert.Equal(before[2], restored[2]);
    }

    [Fact]
    public void MoveWindowToWorkspace_AndScratchpad_WorkAsExpected()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "Alpha", "Code", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Beta", "wt", WindowMode.Tiled, FrameInsets.Zero);

        mgr.MoveFocusedToWorkspace(3);
        Assert.Single(mgr.GetWorkspace(1).Windows);
        Assert.Single(mgr.GetWorkspace(3).Windows);
        Assert.Equal(3, mgr.ActiveWorkspaceId);
        Assert.Equal((nint)2, mgr.GetFocusedHwnd());

        mgr.ToggleScratchpad();
        mgr.MoveFocusedToScratchpad();
        Assert.True(mgr.IsScratchpadOpen);
        Assert.Single(mgr.ScratchpadWindows);
        Assert.Empty(mgr.GetWorkspace(3).Windows);
    }

    [Fact]
    public void WorkspaceHistory_BackAndForward_FollowsMruOrder()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.SwitchWorkspace(5);
        mgr.SwitchWorkspace(3);
        mgr.SwitchWorkspace(7);

        Assert.Equal(7, mgr.ActiveWorkspaceId);
        mgr.SwitchWorkspaceHistoryBack();
        Assert.Equal(3, mgr.ActiveWorkspaceId);
        mgr.SwitchWorkspaceHistoryBack();
        Assert.Equal(5, mgr.ActiveWorkspaceId);
        mgr.SwitchWorkspaceHistoryBack();
        Assert.Equal(1, mgr.ActiveWorkspaceId);

        mgr.SwitchWorkspaceHistoryForward();
        Assert.Equal(5, mgr.ActiveWorkspaceId);
        mgr.SwitchWorkspaceHistoryForward();
        Assert.Equal(3, mgr.ActiveWorkspaceId);
    }

    [Fact]
    public void ApplyColumnPreset_OneTwoThreeFour_LayoutsCorrectly()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "C", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(4, "D", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.ApplyColumnPreset(3);
        var three = mgr.ComputeTargetPlacements();
        Assert.Equal(1920, three[0].VisibleRect.Width + three[1].VisibleRect.Width + three[2].VisibleRect.Width);
        Assert.Equal(PlacementKind.Visible, three[2].Kind);

        mgr.ApplyColumnPreset(1);
        var one = mgr.ComputeTargetPlacements();
        Assert.Equal(1920, one.Single(p => p.IsFocused).VisibleRect.Width);

        mgr.ApplyColumnPreset(4);
        var four = mgr.ComputeTargetPlacements();
        Assert.Equal(WorkspaceLayoutKind.Grid2x2, mgr.ActiveWorkspace.LayoutKind);
        Assert.Equal(new RectPx(0, 0, 960, 514), four[0].VisibleRect);
        Assert.Equal(new RectPx(960, 514, 960, 514), four[3].VisibleRect);
    }

    [Fact]
    public void ResizePairedColumnWidth_AdjustsNeighborSimultaneouslyPreservingPairSum()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.ResizePairedColumnWidth(1, 0.70, draggedLeftEdge: false);
        var placements = mgr.ComputeTargetPlacements();
        var left = placements.Single(p => p.Hwnd == 1).VisibleRect;
        var right = placements.Single(p => p.Hwnd == 2).VisibleRect;

        Assert.Equal(0, right.X - left.Right);
        Assert.Equal(1920, left.Width + right.Width);
        Assert.InRange(left.Width, 1340, 1348);
        Assert.InRange(right.Width, 572, 580);
    }

    [Fact]
    public void SetFocusWithoutEnsureScroll_DoesNotAutoScrollStrip()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "B", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "C", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetStripScrollAbsolute(0);

        mgr.SetFocus(2, ensureScroll: false);
        Assert.Equal(0.0, mgr.ActiveWorkspace.TargetScrollX);
        Assert.Equal((nint)2, mgr.GetFocusedHwnd());
    }

    [Fact]
    public void PinWindow_FollowsUserAcrossWorkspaces()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(10, "PiP", "firefox", WindowMode.Floating, FrameInsets.Zero);
        mgr.TogglePin(10);

        mgr.SwitchWorkspace(4);
        var placements = mgr.ComputeTargetPlacements();
        var pip = placements.Single(p => p.Hwnd == 10);
        Assert.NotEqual(PlacementKind.ParkedOffScreen, pip.Kind);
    }

    [Fact]
    public void ConsumeAndExpel_StacksAndUnstacksColumns()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "One", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Two", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1);

        mgr.ConsumeOrExpelRight();
        Assert.Single(mgr.GetWorkspace(1).Columns);
        Assert.Equal(2, mgr.GetWorkspace(1).Columns[0].WindowHandles.Count);

        mgr.ConsumeOrExpelRight();
        Assert.Equal(2, mgr.GetWorkspace(1).Columns.Count);
    }

    [Fact]
    public void AdoptWindow_OpensOnRightAndScrollsToReveal_EvenWhenLeftWindowFocused()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(1); // Focus leftmost window

        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);

        var ws = mgr.GetWorkspace(1);
        Assert.Equal([1, 2, 3], ws.Columns.Select(c => c.WindowHandles[0]).ToArray());
        Assert.Equal(3, ws.FocusedHwnd);
        Assert.True(ws.TargetScrollX > 0);
        ws.ScrollX = ws.TargetScrollX;
        var visible = ScrollStripLayoutEngine.ComputePlacements(ws, mgr.GetUsableViewport(), MonitorBounds, mgr.Config);
        Assert.Equal(WorkArea.Right, visible.Single(p => p.Hwnd == 3).VisibleRect.Right);
    }

    [Fact]
    public void ResizedWindow_ThenNewWindowOrClosing_NeverLeavesEmptySpace()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.ResizePairedColumnWidth(1, 0.70, draggedLeftEdge: false);

        // Open W3 -> W3 gets 1.0 - 0.30 = 0.70 and fits alongside W2 without overflow
        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);
        var ws = mgr.GetWorkspace(1);
        ws.ScrollX = ws.TargetScrollX;
        var placements3 = mgr.ComputeTargetPlacements().Where(p => p.Kind == PlacementKind.Visible).ToList();
        Assert.Equal(WorkArea.Width, placements3.Sum(p => p.VisibleRect.Width));

        // Remove W3 and W2 while W1 had resized smaller -> reopening W4 stretches full 50/50
        mgr.ResizePairedColumnWidth(1, 0.35, draggedLeftEdge: false);
        mgr.RemoveWindow(3);
        mgr.RemoveWindow(2);
        mgr.AdoptWindow(4, "W4", "App", WindowMode.Tiled, FrameInsets.Zero);
        var p14 = mgr.ComputeTargetPlacements().Where(p => p.Kind == PlacementKind.Visible).ToList();
        Assert.Equal(WorkArea.X, p14[0].VisibleRect.X);
        Assert.Equal(WorkArea.Right, p14[1].VisibleRect.Right);
        Assert.Equal(0, p14[1].VisibleRect.X - p14[0].VisibleRect.Right);
    }

    [Fact]
    public void ScrollStripStepSnap_SnapsToSeamsAndFitsIncomingPair()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(4, "W4", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.ResizePairedColumnWidth(2, 0.70, draggedLeftEdge: false);

        mgr.SetStripScrollAbsolute(0);
        mgr.ScrollStripStepSnap(1); // Snap to [W2(0.70) | W3(adjusted to 0.30)]

        var ws = mgr.GetWorkspace(1);
        ws.ScrollX = ws.TargetScrollX;
        var visible = ScrollStripLayoutEngine.ComputePlacements(ws, mgr.GetUsableViewport(), MonitorBounds, mgr.Config)
            .Where(p => p.Kind == PlacementKind.Visible)
            .OrderBy(p => p.VisibleRect.X)
            .ToList();

        Assert.Equal(2, visible.Count);
        Assert.Equal(WorkArea.X, visible[0].VisibleRect.X);
        Assert.Equal(0, visible[1].VisibleRect.X - visible[0].VisibleRect.Right);
        Assert.Equal(WorkArea.Right, visible[1].VisibleRect.Right);
    }

    [Fact]
    public void ToggleColumnMaximize_ExpandsToFullViewport_StillScrollable_AndRestores()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.SetFocus(2);

        mgr.ToggleColumnMaximize(2);
        var ws = mgr.GetWorkspace(1);
        ws.ScrollX = ws.TargetScrollX;
        var maxPlacements = ScrollStripLayoutEngine.ComputePlacements(ws, mgr.GetUsableViewport(), MonitorBounds, mgr.Config);
        Assert.Equal(WorkArea, maxPlacements.Single(p => p.Hwnd == 2).VisibleRect);

        // User can still scroll left to window 1 even while window 2 is strip-maximized!
        mgr.ScrollStripStepSnap(-1);
        Assert.True(ws.TargetScrollX < 960);

        mgr.ToggleColumnMaximize(2);
        Assert.False(ws.Columns[1].IsMaximized);
    }

    [Fact]
    public void SwapWindows_ExchangesWindowSlotsCleanly()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);

        Assert.True(mgr.SwapWindows(1, 2));
        var ws = mgr.GetWorkspace(1);
        Assert.Equal(2, ws.Columns[0].WindowHandles[0]);
        Assert.Equal(1, ws.Columns[1].WindowHandles[0]);
    }

    [Fact]
    public void TrySoftMagneticSnap_SnapsWhenWithinThreshold_AndLeavesMidStripUntouched()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(4, "W4", "App", WindowMode.Tiled, FrameInsets.Zero);

        // Far from any seam (stops at 0, 960, 1920): remains untouched
        mgr.SetStripScrollAbsolute(450);
        Assert.False(mgr.TrySoftMagneticSnap(76.0));
        Assert.Equal(450, mgr.GetWorkspace(1).TargetScrollX);

        // Within threshold of seam at 960: snaps cleanly onto 960
        mgr.SetStripScrollAbsolute(915);
        Assert.True(mgr.TrySoftMagneticSnap(76.0));
        Assert.Equal(960, mgr.GetWorkspace(1).TargetScrollX);
    }

    [Fact]
    public void ToggleMaximizeWindow_OnFloatingWindow_ExpandsToFullViewportAndRestoresOriginalRect()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        var floatRect = new RectPx(200, 150, 900, 620);
        mgr.AdoptWindow(10, "FloatApp", "App", WindowMode.Floating, FrameInsets.Zero, currentRect: floatRect);

        mgr.ToggleMaximizeWindow(10);
        var maxPlacements = mgr.ComputeTargetPlacements();
        var maxCmd = Assert.Single(maxPlacements);
        Assert.Equal(WorkArea, maxCmd.VisibleRect);
        Assert.Equal(WindowMode.Floating, maxCmd.Mode);
        Assert.True(maxCmd.IsMaximizedVisual);

        mgr.ToggleMaximizeWindow(10);
        var restoredPlacements = mgr.ComputeTargetPlacements();
        var restoredCmd = Assert.Single(restoredPlacements);
        Assert.Equal(floatRect, restoredCmd.VisibleRect);
        Assert.False(restoredCmd.IsMaximizedVisual);
    }

    [Fact]
    public void ApplyTiledMinWidth_ExpandsColumnAndPreventsNeighborOverlap()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);

        Assert.True(mgr.ApplyTiledMinWidth(1, 1040));
        var placements = mgr.ComputeTargetPlacements()
            .Where(p => p.Kind == PlacementKind.Visible)
            .OrderBy(p => p.VisibleRect.X)
            .ToList();

        Assert.Equal(2, placements.Count);
        Assert.True(placements[0].VisibleRect.Width >= 1040);
        Assert.Equal(placements[0].VisibleRect.Right, placements[1].VisibleRect.X);
        Assert.Equal(WorkArea.Right, placements[1].VisibleRect.Right);
    }

    [Fact]
    public void ResizePairedColumnWidth_AndSoftSnap_NeverCrushesNeighborBelowMinimum()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(4, "W4", "App", WindowMode.Tiled, FrameInsets.Zero);

        mgr.ResizePairedColumnWidth(1, 0.68, draggedLeftEdge: false);
        mgr.ResizePairedColumnWidth(3, 0.65, draggedLeftEdge: true);

        var ws = mgr.GetWorkspace(1);
        Assert.All(ws.Columns, c => Assert.True(c.WidthFraction >= 0.28, $"Column width {c.WidthFraction} crushed below 0.28"));

        // Narrow left column (< 0.49) must not bloat right neighbor on soft snap
        mgr.SetStripScrollAbsolute(1310); // Near col 1 boundary (~1305)
        mgr.TrySoftMagneticSnap(76.0);
        Assert.True(ws.Columns[2].WidthFraction <= 0.66);
    }

    [Fact]
    public void MinimizeWindow_AndAdopt_RestoresExactColumnIndexAndWidthFraction()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "W1", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(3, "W3", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.ResizePairedColumnWidth(2, 0.36, draggedLeftEdge: true);

        Assert.True(mgr.MinimizeWindow(2));
        var ws = mgr.GetWorkspace(1);
        Assert.Equal([1L, 3L], ws.Columns.Select(c => (long)c.WindowHandles[0]).ToArray());

        // Restoring W2 must place it back at index 1 between W1 and W3 with its prior width fraction!
        mgr.AdoptWindow(2, "W2", "App", WindowMode.Tiled, FrameInsets.Zero);
        Assert.Equal([1L, 2L, 3L], ws.Columns.Select(c => (long)c.WindowHandles[0]).ToArray());
        Assert.Equal(0.36, ws.Columns[1].WidthFraction, precision: 3);
    }

    [Fact]
    public void ApplyTiledMinWidth_WhenNeighborAlsoClamped_ExpandsWithoutCrushingNeighbor()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), WorkArea, MonitorBounds);
        mgr.AdoptWindow(1, "Antigravity", "App", WindowMode.Tiled, FrameInsets.Zero);
        mgr.AdoptWindow(2, "Spotify", "App", WindowMode.Tiled, FrameInsets.Zero);

        var clampedSet = new HashSet<nint> { 1, 2 };
        Assert.True(mgr.ApplyTiledMinWidth(2, 1050, clampedSet));

        var ws = mgr.GetWorkspace(1);
        Assert.Equal(0.5, ws.Columns[0].WidthFraction, precision: 3);
        Assert.True(ws.Columns[1].WidthFraction >= 1050.0 / WorkArea.Width - 0.005);
        Assert.True(ws.TargetScrollX > 0);
    }
}
