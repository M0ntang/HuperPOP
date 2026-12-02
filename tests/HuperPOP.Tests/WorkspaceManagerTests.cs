using HuperPOP.Core.Config;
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

        mgr.SwitchWorkspace(3);
        mgr.ToggleScratchpad();
        mgr.MoveFocusedToScratchpad();
        Assert.True(mgr.IsScratchpadOpen);
        Assert.Single(mgr.ScratchpadWindows);
        Assert.Empty(mgr.GetWorkspace(3).Windows);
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
}
