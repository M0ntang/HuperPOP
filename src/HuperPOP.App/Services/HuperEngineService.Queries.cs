using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Win32.Positioning;

namespace HuperPOP.App.Services;

public sealed partial class HuperEngineService
{
    public IReadOnlyList<WorkspaceOverviewGroup> GetWorkspacesOverview()
    {
        lock (_sync)
        {
            var groups = new List<WorkspaceOverviewGroup>();
            foreach (var ws in _workspace.AllWorkspaces.OrderBy(w => w.Id))
            {
                var wins = ws.Windows.Values
                    .Select(w => new WindowChipSnapshot(
                        (long)w.Hwnd,
                        string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title,
                        w.ProcessName,
                        _workspace.GetFocusedHwnd() == w.Hwnd,
                        w.Mode == WindowMode.Floating,
                        w.IsPinned,
                        _iconCache.GetValueOrDefault(w.Hwnd)))
                    .ToList();

                groups.Add(new WorkspaceOverviewGroup(
                    ws.Id,
                    ws.Name,
                    ws.Id == _workspace.ActiveWorkspaceId,
                    ws.LayoutKind,
                    wins));
            }
            return groups;
        }
    }

    public void MoveWindowByHandleToWorkspace(nint hwnd, int workspaceId)
    {
        lock (_sync)
        {
            _workspace.SetFocus(hwnd);
            _workspace.MoveFocusedToWorkspace(workspaceId);
            ScheduleLayoutSyncLocked(immediate: true);
        }
        NotifyUiSnapshot();
    }

    private DockUiSnapshot BuildSnapshotLocked()
    {
        var active = _workspace.ActiveWorkspace;
        var viewport = _workspace.GetUsableViewport();
        double maxScrollX = ScrollStripLayoutEngine.ComputeMaxScrollX(active, viewport, Config);

        var badges = _workspace.AllWorkspaces
            .Select(w => new WorkspaceBadgeSnapshot(w.Id, w.Name, w.Id == active.Id, w.Windows.Count, w.LayoutKind))
            .ToList();

        var chips = new List<WindowChipSnapshot>();
        var minimap = new List<MinimapItemSnapshot>();

        foreach (var col in active.Columns)
        {
            foreach (nint h in col.WindowHandles)
            {
                if (active.Windows.TryGetValue(h, out var mw))
                {
                    chips.Add(new WindowChipSnapshot((long)h, mw.Title, mw.ProcessName, active.FocusedHwnd == h, mw.Mode == WindowMode.Floating, mw.IsPinned, _iconCache.GetValueOrDefault(h)));
                }
            }
        }

        foreach (var mw in active.Windows.Values)
        {
            if (chips.All(c => c.Hwnd != (long)mw.Hwnd))
            {
                chips.Add(new WindowChipSnapshot((long)mw.Hwnd, mw.Title, mw.ProcessName, active.FocusedHwnd == mw.Hwnd, mw.Mode == WindowMode.Floating, mw.IsPinned, _iconCache.GetValueOrDefault(mw.Hwnd)));
            }
        }

        if (active.LayoutKind == WorkspaceLayoutKind.ScrollStrip)
        {
            foreach (var (hwnd, rect) in ScrollStripLayoutEngine.ComputeUnclampedStripRects(active, viewport, Config))
            {
                if (active.Windows.TryGetValue(hwnd, out var mw))
                {
                    minimap.Add(new MinimapItemSnapshot((long)hwnd, mw.Title, rect, active.FocusedHwnd == hwnd));
                }
            }
        }
        else
        {
            foreach (var mw in active.Windows.Values)
            {
                if (mw.Mode == WindowMode.Tiled)
                {
                    var rect = mw.CanvasWorldRect ?? mw.LastVisibleRect ?? viewport;
                    minimap.Add(new MinimapItemSnapshot((long)mw.Hwnd, mw.Title, rect, active.FocusedHwnd == mw.Hwnd));
                }
            }
        }

        var focusedRect = _workspace.GetFocusedHwnd() is nint fh ? WindowPositioner.QueryVisibleBounds(fh) : null;

        return new DockUiSnapshot(
            active.Id,
            active.LayoutKind,
            _workspace.IsScratchpadOpen,
            _workspace.ScratchpadWindows.Count,
            active.TargetScrollX,
            active.TargetScrollY,
            maxScrollX,
            viewport,
            focusedRect,
            _theme,
            badges,
            chips,
            minimap,
            _conflictingWm);
    }
}
