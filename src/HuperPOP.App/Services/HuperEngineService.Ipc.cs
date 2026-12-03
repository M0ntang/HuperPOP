using System.Globalization;
using System.Text.Json;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Hooks;
using HuperPOP.Win32.Positioning;

namespace HuperPOP.App.Services;

public sealed partial class HuperEngineService
{
    private Task<string> HandleIpcAsync(string command)
    {
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return Task.FromResult(JsonSerializer.Serialize(new { ok = false, message = "Empty command" }, JsonOut));
        }

        string verb = parts[0].ToLowerInvariant();
        if (verb == "status")
        {
            lock (_sync)
            {
                var ws = _workspace.ActiveWorkspace;
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    ok = true,
                    activeWorkspaceId = ws.Id,
                    layout = ws.LayoutKind.ToString(),
                    scrollX = ws.TargetScrollX,
                    scrollY = ws.TargetScrollY,
                    focusedHwnd = (long?)_workspace.GetFocusedHwnd(),
                    viewport = _workspace.GetUsableViewport(),
                    windowCount = ws.Windows.Count
                }, JsonOut));
            }
        }

        if (verb == "workspaces")
        {
            lock (_sync)
            {
                var data = _workspace.AllWorkspaces.Select(w => new
                {
                    id = w.Id,
                    name = w.Name,
                    isActive = w.Id == _workspace.ActiveWorkspaceId,
                    layout = w.LayoutKind.ToString(),
                    windowCount = w.Windows.Count,
                    scrollX = w.TargetScrollX,
                    scrollY = w.TargetScrollY
                }).ToList();
                return Task.FromResult(JsonSerializer.Serialize(new { ok = true, workspaces = data }, JsonOut));
            }
        }

        if (verb == "clients")
        {
            lock (_sync)
            {
                var list = new List<object>();
                foreach (var ws in _workspace.AllWorkspaces)
                {
                    foreach (var w in ws.Windows.Values)
                    {
                        list.Add(new
                        {
                            hwnd = (long)w.Hwnd,
                            title = w.Title,
                            process = w.ProcessName,
                            workspaceId = ws.Id,
                            mode = w.Mode.ToString(),
                            pinned = w.IsPinned,
                            focused = _workspace.GetFocusedHwnd() == w.Hwnd,
                            visibleRect = WindowPositioner.QueryVisibleBounds(w.Hwnd)
                        });
                    }
                }
                return Task.FromResult(JsonSerializer.Serialize(new { ok = true, clients = list }, JsonOut));
            }
        }

        if (verb == "dispatch" && parts.Length >= 2)
        {
            return Task.FromResult(ExecuteIpcDispatch(parts));
        }

        return Task.FromResult(JsonSerializer.Serialize(new { ok = false, message = $"Unknown command: {command}" }, JsonOut));
    }

    private string ExecuteIpcDispatch(string[] parts)
    {
        string action = parts[1].ToLowerInvariant();
        string arg1 = parts.Length > 2 ? parts[2] : string.Empty;
        string arg2 = parts.Length > 3 ? parts[3] : string.Empty;

        switch (action)
        {
            case "workspace" when int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wsId):
                OnInputCommand(new InputCommand(InputCommandKind.SwitchWorkspace, IntArg: wsId));
                break;
            case "movetoworkspace" when int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetWs):
                OnInputCommand(new InputCommand(InputCommandKind.MoveToWorkspace, IntArg: targetWs));
                break;
            case "scroll" when double.TryParse(arg1, NumberStyles.Float, CultureInfo.InvariantCulture, out double dx):
                OnInputCommand(new InputCommand(InputCommandKind.ScrollStripPixels, DoubleX: dx));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "scrollto" when double.TryParse(arg1, NumberStyles.Float, CultureInfo.InvariantCulture, out double absX):
                SetScrollAbsolute(absX);
                break;
            case "pan" when double.TryParse(arg1, NumberStyles.Float, CultureInfo.InvariantCulture, out double px) &&
                            double.TryParse(arg2, NumberStyles.Float, CultureInfo.InvariantCulture, out double py):
                OnInputCommand(new InputCommand(InputCommandKind.PanCanvas, DoubleX: px, DoubleY: py));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "focus":
                OnInputCommand(new InputCommand(InputCommandKind.FocusDirection, Direction: ParseDir(arg1)));
                break;
            case "move":
                OnInputCommand(new InputCommand(InputCommandKind.MoveWindowDirection, Direction: ParseDir(arg1)));
                break;
            case "layout":
                lock (_sync)
                {
                    if (arg1.Equals("cycle", StringComparison.OrdinalIgnoreCase)) _workspace.CycleLayoutMode();
                    else if (arg1.Equals("canvas", StringComparison.OrdinalIgnoreCase)) _workspace.SetLayoutMode(WorkspaceLayoutKind.InfiniteCanvas2D);
                    else if (arg1.Equals("dwindle", StringComparison.OrdinalIgnoreCase)) _workspace.SetLayoutMode(WorkspaceLayoutKind.Dwindle);
                    else if (arg1.Equals("monocle", StringComparison.OrdinalIgnoreCase)) _workspace.SetLayoutMode(WorkspaceLayoutKind.Monocle);
                    else if (arg1.Equals("grid", StringComparison.OrdinalIgnoreCase) || arg1.Equals("2x2", StringComparison.OrdinalIgnoreCase)) _workspace.SetLayoutMode(WorkspaceLayoutKind.Grid2x2);
                    else _workspace.SetLayoutMode(WorkspaceLayoutKind.ScrollStrip);
                    ScheduleLayoutSyncLocked(immediate: true);
                }
                StateChanged?.Invoke();
                break;
            case "columns" when int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cols):
                OnInputCommand(new InputCommand(InputCommandKind.SetColumnPreset, IntArg: cols));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "historyback":
                OnInputCommand(new InputCommand(InputCommandKind.WorkspaceHistoryBack));
                break;
            case "historyforward":
                OnInputCommand(new InputCommand(InputCommandKind.WorkspaceHistoryForward));
                break;
            case "pairresize" when double.TryParse(arg1, NumberStyles.Float, CultureInfo.InvariantCulture, out double newFrac):
                lock (_sync)
                {
                    if (_workspace.GetFocusedHwnd() is nint fh)
                    {
                        _workspace.ResizePairedColumnWidth(fh, newFrac, draggedLeftEdge: false);
                        ScheduleLayoutSyncLocked(immediate: true);
                    }
                }
                StateChanged?.Invoke();
                break;
            case "menu":
                ToggleMenuRequested?.Invoke();
                break;
            case "colwidth":
                OnInputCommand(new InputCommand(InputCommandKind.CycleColumnWidth));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "consume":
                OnInputCommand(new InputCommand(InputCommandKind.ConsumeOrExpelRight));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "center":
                OnInputCommand(new InputCommand(InputCommandKind.CenterColumn));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "snap" when int.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out int steps):
                OnInputCommand(new InputCommand(InputCommandKind.ScrollStripSnap, IntArg: steps));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "maximize":
                OnInputCommand(new InputCommand(InputCommandKind.ToggleMaximizeColumn));
                lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                break;
            case "swap":
                if (long.TryParse(arg1, NumberStyles.Integer, CultureInfo.InvariantCulture, out long hA) &&
                    long.TryParse(arg2, NumberStyles.Integer, CultureInfo.InvariantCulture, out long hB))
                {
                    lock (_sync)
                    {
                        _workspace.SwapWindows((nint)hA, (nint)hB);
                        ScheduleLayoutSyncLocked(immediate: true);
                    }
                    StateChanged?.Invoke();
                }
                else
                {
                    OnInputCommand(new InputCommand(InputCommandKind.MoveWindowDirection, Direction: Direction.Right));
                    lock (_sync) { ScheduleLayoutSyncLocked(immediate: true); }
                }
                break;
            case "float":
                OnInputCommand(new InputCommand(InputCommandKind.ToggleFloating));
                break;
            case "fullscreen":
                OnInputCommand(new InputCommand(InputCommandKind.ToggleFullscreen));
                break;
            case "pin":
                OnInputCommand(new InputCommand(InputCommandKind.TogglePin));
                break;
            case "scratchpad":
                OnInputCommand(new InputCommand(InputCommandKind.ToggleScratchpad));
                break;
            case "movetoscratchpad":
                OnInputCommand(new InputCommand(InputCommandKind.MoveToScratchpad));
                break;
            case "rescan":
                RescanWindows();
                break;
            case "exit":
                Task.Run(async () =>
                {
                    await Task.Delay(50);
                    ExitRequested?.Invoke();
                });
                break;
            default:
                return JsonSerializer.Serialize(new { ok = false, message = $"Unknown dispatch: {action}" }, JsonOut);
        }

        return JsonSerializer.Serialize(new { ok = true, action }, JsonOut);
    }

    private static Direction ParseDir(string s) => s.ToLowerInvariant() switch
    {
        "right" => Direction.Right,
        "up" => Direction.Up,
        "down" => Direction.Down,
        _ => Direction.Left
    };
}
