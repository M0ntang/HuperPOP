using HuperPOP.Core.Models;

namespace HuperPOP.App.Services;

public sealed partial class HuperEngineService
{
    public IReadOnlyList<WindowChipSnapshot> GetActiveWorkspaceWindows()
    {
        lock (_sync)
        {
            var active = _workspace.ActiveWorkspace;
            return active.Windows.Values
                .Select(w => new WindowChipSnapshot(
                    (long)w.Hwnd,
                    string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title,
                    w.ProcessName,
                    active.Id,
                    _workspace.GetFocusedHwnd() == w.Hwnd,
                    w.Mode == WindowMode.Floating,
                    w.IsPinned,
                    _iconCache.GetValueOrDefault(w.Hwnd)))
                .ToList();
        }
    }

    public IReadOnlyList<WindowChipSnapshot> GetAllManagedWindows()
    {
        lock (_sync)
        {
            var list = new List<WindowChipSnapshot>();
            foreach (var ws in _workspace.AllWorkspaces.OrderBy(w => w.Id))
            {
                foreach (var w in ws.Windows.Values)
                {
                    list.Add(new WindowChipSnapshot(
                        (long)w.Hwnd,
                        string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title,
                        w.ProcessName,
                        ws.Id,
                        _workspace.GetFocusedHwnd() == w.Hwnd,
                        w.Mode == WindowMode.Floating,
                        w.IsPinned,
                        _iconCache.GetValueOrDefault(w.Hwnd)));
                }
            }
            return list;
        }
    }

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
                        ws.Id,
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
}
