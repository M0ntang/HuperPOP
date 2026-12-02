using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Rules;

namespace HuperPOP.Core.Workspace;

/// <summary>
/// Thread-safe state machine managing custom workspaces (1..9), scratchpad, 2-up scroll strip,
/// infinite 2D canvas, Dwindle/Monocle modes, floating/fullscreen/pinned windows, and column operations.
/// </summary>
public sealed class WorkspaceManager
{
    private readonly Dictionary<int, WorkspaceState> _workspaces = [];
    private readonly Dictionary<nint, int> _hwndToWorkspace = [];
    private readonly Dictionary<nint, ManagedWindow> _scratchpad = [];

    public HuperConfig Config { get; private set; }
    public RectPx WorkArea { get; private set; }
    public RectPx MonitorBounds { get; private set; }
    public int ActiveWorkspaceId { get; private set; } = 1;
    public bool IsScratchpadOpen { get; private set; }
    public nint? FocusedScratchpadHwnd { get; private set; }

    public IReadOnlyDictionary<nint, ManagedWindow> ScratchpadWindows => _scratchpad;

    public WorkspaceManager(HuperConfig config, RectPx workArea, RectPx monitorBounds)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        WorkArea = workArea;
        MonitorBounds = monitorBounds;

        for (int i = 1; i <= Math.Max(1, config.WorkspaceCount); i++)
        {
            _workspaces[i] = new WorkspaceState(i);
        }
    }

    public RectPx GetUsableViewport() =>
        ViewportCalculator.ComputeUsableViewport(WorkArea, Config);

    public void UpdateConfig(HuperConfig config) => Config = config ?? throw new ArgumentNullException(nameof(config));

    public void UpdateDisplayBounds(RectPx workArea, RectPx monitorBounds)
    {
        WorkArea = workArea;
        MonitorBounds = monitorBounds;
    }

    public WorkspaceState GetWorkspace(int id) => _workspaces[Math.Clamp(id, 1, Config.WorkspaceCount)];

    public WorkspaceState ActiveWorkspace => _workspaces[ActiveWorkspaceId];

    public IReadOnlyCollection<WorkspaceState> AllWorkspaces => _workspaces.Values;

    public nint? GetFocusedHwnd() =>
        IsScratchpadOpen && FocusedScratchpadHwnd is nint sp && _scratchpad.ContainsKey(sp)
            ? sp
            : ActiveWorkspace.FocusedHwnd;

    public bool ContainsWindow(nint hwnd) =>
        _hwndToWorkspace.ContainsKey(hwnd) || _scratchpad.ContainsKey(hwnd);

    public ManagedWindow? FindWindow(nint hwnd)
    {
        if (_hwndToWorkspace.TryGetValue(hwnd, out int wsId) &&
            _workspaces[wsId].Windows.TryGetValue(hwnd, out var win))
        {
            return win;
        }
        return _scratchpad.GetValueOrDefault(hwnd);
    }

    public void AdoptWindow(
        nint hwnd,
        string title,
        string processName,
        WindowMode mode,
        FrameInsets frameInsets,
        int? targetWorkspaceId = null,
        RectPx? currentRect = null)
    {
        if (ContainsWindow(hwnd))
        {
            return;
        }

        int wsId = targetWorkspaceId is int id && _workspaces.ContainsKey(id) ? id : ActiveWorkspaceId;
        var ws = _workspaces[wsId];
        var win = new ManagedWindow(hwnd, title, processName, mode, frameInsets);
        var viewport = GetUsableViewport();

        if (mode == WindowMode.Floating)
        {
            win.FloatingRect = currentRect ?? ComputeCenteredFloatingRect(viewport);
        }
        else if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            win.CanvasWorldRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ws, viewport, Config);
        }

        ws.Windows[hwnd] = win;
        _hwndToWorkspace[hwnd] = wsId;

        if (mode == WindowMode.Tiled)
        {
            InsertColumnRightOfFocused(ws, hwnd, Config.DefaultColumnWidthFraction);
        }

        ws.FocusedHwnd = hwnd;
        EnsureFocusedVisibleInStrip(ws);
    }

    public bool RemoveWindow(nint hwnd)
    {
        if (_scratchpad.Remove(hwnd))
        {
            if (FocusedScratchpadHwnd == hwnd)
            {
                FocusedScratchpadHwnd = _scratchpad.Keys.FirstOrDefault();
            }
            return true;
        }

        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId))
        {
            return false;
        }

        _hwndToWorkspace.Remove(hwnd);
        var ws = _workspaces[wsId];
        ws.Windows.Remove(hwnd);

        int removedColIdx = -1;
        for (int i = 0; i < ws.Columns.Count; i++)
        {
            if (ws.Columns[i].WindowHandles.Remove(hwnd))
            {
                if (ws.Columns[i].WindowHandles.Count == 0)
                {
                    removedColIdx = i;
                    ws.Columns.RemoveAt(i);
                }
                break;
            }
        }

        if (ws.FocusedHwnd == hwnd)
        {
            ws.FocusedHwnd = PickNeighborHwnd(ws, Math.Max(0, removedColIdx - 1));
        }

        ClampWorkspaceScroll(ws);
        return true;
    }

    public void SetFocus(nint hwnd)
    {
        if (_scratchpad.ContainsKey(hwnd))
        {
            FocusedScratchpadHwnd = hwnd;
            return;
        }

        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId))
        {
            return;
        }

        if (wsId != ActiveWorkspaceId && (!_workspaces[wsId].Windows.TryGetValue(hwnd, out var pinned) || !pinned.IsPinned))
        {
            ActiveWorkspaceId = wsId;
        }

        var ws = _workspaces[wsId];
        ws.FocusedHwnd = hwnd;
        EnsureFocusedVisibleInStrip(ws);
    }

    public void SwitchWorkspace(int workspaceId)
    {
        int clamped = Math.Clamp(workspaceId, 1, Config.WorkspaceCount);
        if (clamped == ActiveWorkspaceId)
        {
            return;
        }

        ActiveWorkspaceId = clamped;
        IsScratchpadOpen = false;
    }

    public void MoveFocusedToWorkspace(int workspaceId)
    {
        int targetId = Math.Clamp(workspaceId, 1, Config.WorkspaceCount);
        if (GetFocusedHwnd() is not nint hwnd || !_hwndToWorkspace.TryGetValue(hwnd, out int sourceId) || sourceId == targetId)
        {
            return;
        }

        var source = _workspaces[sourceId];
        if (!source.Windows.TryGetValue(hwnd, out var win))
        {
            return;
        }

        RemoveWindow(hwnd);
        var target = _workspaces[targetId];
        if (target.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D && win.CanvasWorldRect is null)
        {
            win.CanvasWorldRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(target, GetUsableViewport(), Config);
        }

        target.Windows[hwnd] = win;
        _hwndToWorkspace[hwnd] = targetId;
        if (win.Mode == WindowMode.Tiled)
        {
            InsertColumnRightOfFocused(target, hwnd, Config.DefaultColumnWidthFraction);
        }
        target.FocusedHwnd = hwnd;
        EnsureFocusedVisibleInStrip(target);
    }

    public void ToggleScratchpad() => IsScratchpadOpen = !IsScratchpadOpen;

    public void MoveFocusedToScratchpad()
    {
        if (IsScratchpadOpen && FocusedScratchpadHwnd is nint spHwnd && _scratchpad.TryGetValue(spHwnd, out var spWin))
        {
            _scratchpad.Remove(spHwnd);
            FocusedScratchpadHwnd = _scratchpad.Keys.FirstOrDefault();
            spWin.Mode = WindowMode.Tiled;
            var active = ActiveWorkspace;
            active.Windows[spHwnd] = spWin;
            _hwndToWorkspace[spHwnd] = ActiveWorkspaceId;
            InsertColumnRightOfFocused(active, spHwnd, Config.DefaultColumnWidthFraction);
            active.FocusedHwnd = spHwnd;
            IsScratchpadOpen = false;
            return;
        }

        if (ActiveWorkspace.FocusedHwnd is not nint hwnd || !ActiveWorkspace.Windows.TryGetValue(hwnd, out var win))
        {
            return;
        }

        RemoveWindow(hwnd);
        win.Mode = WindowMode.Scratchpad;
        win.FloatingRect ??= ComputeCenteredFloatingRect(GetUsableViewport(), 0.72, 0.72);
        _scratchpad[hwnd] = win;
        FocusedScratchpadHwnd = hwnd;
        IsScratchpadOpen = true;
    }

    public void ScrollStripByPixels(double deltaX)
    {
        var ws = ActiveWorkspace;
        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            ws.TargetScrollX += deltaX;
            return;
        }

        ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(
            ws.TargetScrollX + deltaX,
            ws,
            GetUsableViewport(),
            Config);
    }

    public void SetStripScrollAbsolute(double targetX)
    {
        var ws = ActiveWorkspace;
        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            ws.TargetScrollX = targetX;
            return;
        }

        ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(targetX, ws, GetUsableViewport(), Config);
    }

    public void PanCanvas(double deltaX, double deltaY)
    {
        var ws = ActiveWorkspace;
        ws.TargetScrollX += deltaX;
        ws.TargetScrollY += deltaY;
    }

    public nint? FocusDirection(Direction direction)
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !TryFindColumnIndex(ws, focused, out int colIdx, out int rowIdx))
        {
            ws.FocusedHwnd = ws.Windows.Keys.FirstOrDefault();
            return ws.FocusedHwnd;
        }

        if (direction == Direction.Left && colIdx > 0)
        {
            var prev = ws.Columns[colIdx - 1].WindowHandles;
            ws.FocusedHwnd = prev[Math.Min(rowIdx, prev.Count - 1)];
        }
        else if (direction == Direction.Right && colIdx + 1 < ws.Columns.Count)
        {
            var next = ws.Columns[colIdx + 1].WindowHandles;
            ws.FocusedHwnd = next[Math.Min(rowIdx, next.Count - 1)];
        }
        else if (direction == Direction.Up && rowIdx > 0)
        {
            ws.FocusedHwnd = ws.Columns[colIdx].WindowHandles[rowIdx - 1];
        }
        else if (direction == Direction.Down && rowIdx + 1 < ws.Columns[colIdx].WindowHandles.Count)
        {
            ws.FocusedHwnd = ws.Columns[colIdx].WindowHandles[rowIdx + 1];
        }

        EnsureFocusedVisibleInStrip(ws);
        return ws.FocusedHwnd;
    }

    public void MoveWindowDirection(Direction direction)
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !TryFindColumnIndex(ws, focused, out int colIdx, out int rowIdx))
        {
            return;
        }

        if (direction == Direction.Left && colIdx > 0)
        {
            (ws.Columns[colIdx - 1], ws.Columns[colIdx]) = (ws.Columns[colIdx], ws.Columns[colIdx - 1]);
        }
        else if (direction == Direction.Right && colIdx + 1 < ws.Columns.Count)
        {
            (ws.Columns[colIdx], ws.Columns[colIdx + 1]) = (ws.Columns[colIdx + 1], ws.Columns[colIdx]);
        }
        else if (direction == Direction.Up && rowIdx > 0)
        {
            var list = ws.Columns[colIdx].WindowHandles;
            (list[rowIdx - 1], list[rowIdx]) = (list[rowIdx], list[rowIdx - 1]);
        }
        else if (direction == Direction.Down && rowIdx + 1 < ws.Columns[colIdx].WindowHandles.Count)
        {
            var list = ws.Columns[colIdx].WindowHandles;
            (list[rowIdx], list[rowIdx + 1]) = (list[rowIdx + 1], list[rowIdx]);
        }

        EnsureFocusedVisibleInStrip(ws);
    }

    public void ConsumeOrExpelRight()
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !TryFindColumnIndex(ws, focused, out int colIdx, out int rowIdx))
        {
            return;
        }

        var col = ws.Columns[colIdx];
        if (col.WindowHandles.Count > 1)
        {
            // Expel into its own column right next to current column
            col.WindowHandles.RemoveAt(rowIdx);
            ws.Columns.Insert(colIdx + 1, new StripColumn(col.WidthFraction, [focused]));
        }
        else if (colIdx + 1 < ws.Columns.Count)
        {
            // Consume first window of right neighbor into this column
            var rightCol = ws.Columns[colIdx + 1];
            nint consumed = rightCol.WindowHandles[0];
            rightCol.WindowHandles.RemoveAt(0);
            col.WindowHandles.Add(consumed);
            if (rightCol.WindowHandles.Count == 0)
            {
                ws.Columns.RemoveAt(colIdx + 1);
            }
        }
        else if (colIdx > 0)
        {
            // Merge into left neighbor
            col.WindowHandles.RemoveAt(rowIdx);
            ws.Columns.RemoveAt(colIdx);
            ws.Columns[colIdx - 1].WindowHandles.Add(focused);
        }

        EnsureFocusedVisibleInStrip(ws);
    }

    public void CycleColumnWidth()
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !TryFindColumnIndex(ws, focused, out int colIdx, out _))
        {
            return;
        }

        var presets = Config.WidthPresets.Length > 0 ? Config.WidthPresets : [0.333333, 0.5, 0.666667, 1.0];
        double current = ws.Columns[colIdx].WidthFraction;

        int nextIdx = 0;
        for (int i = 0; i < presets.Length; i++)
        {
            if (presets[i] > current + 0.02)
            {
                nextIdx = i;
                break;
            }
        }

        ws.Columns[colIdx].WidthFraction = presets[nextIdx];
        EnsureFocusedVisibleInStrip(ws);
    }

    public void AdjustColumnWidthFraction(nint hwnd, double deltaFraction)
    {
        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId))
        {
            return;
        }
        var ws = _workspaces[wsId];
        if (TryFindColumnIndex(ws, hwnd, out int colIdx, out _))
        {
            ws.Columns[colIdx].WidthFraction = Math.Clamp(ws.Columns[colIdx].WidthFraction + deltaFraction, 0.2, 1.0);
            ClampWorkspaceScroll(ws);
        }
    }

    public void CenterFocusedColumn()
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is nint focused && TryFindColumnIndex(ws, focused, out int colIdx, out _))
        {
            ws.TargetScrollX = ScrollStripLayoutEngine.ComputeScrollXToRevealColumn(
                ws, colIdx, GetUsableViewport(), Config, center: true);
        }
    }

    public void ToggleFloating()
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !ws.Windows.TryGetValue(focused, out var win))
        {
            return;
        }

        var viewport = GetUsableViewport();
        if (win.Mode == WindowMode.Tiled)
        {
            win.Mode = WindowMode.Floating;
            win.IsManuallyFloated = true;
            win.FloatingRect ??= ComputeCenteredFloatingRect(viewport);
            RemoveHwndFromColumns(ws, focused);
            ClampWorkspaceScroll(ws);
        }
        else if (win.Mode == WindowMode.Floating)
        {
            win.Mode = WindowMode.Tiled;
            win.IsManuallyFloated = false;
            InsertColumnRightOfFocused(ws, focused, Config.DefaultColumnWidthFraction);
            EnsureFocusedVisibleInStrip(ws);
        }
    }

    public void ApplyFloatingAppsPolicy(IReadOnlyList<string> floatingApps, IReadOnlyList<WindowRule> rules)
    {
        var viewport = GetUsableViewport();
        foreach (var ws in _workspaces.Values)
        {
            foreach (var win in ws.Windows.Values)
            {
                if (win.Mode == WindowMode.Fullscreen || win.Mode == WindowMode.Scratchpad)
                {
                    continue;
                }

                bool matchesUserFloat = WindowEligibilityEvaluator.MatchesFloatingAppList(win.ProcessName, win.Title, floatingApps) ||
                    rules.Any(r => r.Action == WindowRuleAction.Float &&
                        !string.IsNullOrEmpty(r.ProcessRegex) &&
                        System.Text.RegularExpressions.Regex.IsMatch(win.ProcessName, r.ProcessRegex, System.Text.RegularExpressions.RegexOptions.IgnoreCase));

                if (matchesUserFloat && win.Mode == WindowMode.Tiled)
                {
                    win.Mode = WindowMode.Floating;
                    win.FloatingRect ??= ComputeCenteredFloatingRect(viewport);
                    RemoveHwndFromColumns(ws, win.Hwnd);
                }
                else if (!matchesUserFloat && win.Mode == WindowMode.Floating && !win.IsManuallyFloated)
                {
                    win.Mode = WindowMode.Tiled;
                    if (!ws.Columns.Any(c => c.WindowHandles.Contains(win.Hwnd)))
                    {
                        InsertColumnRightOfFocused(ws, win.Hwnd, Config.DefaultColumnWidthFraction);
                    }
                }
            }
            ClampWorkspaceScroll(ws);
        }
    }

    public bool ConvertToFloating(nint hwnd)
    {
        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId)) return false;
        var ws = _workspaces[wsId];
        if (!ws.Windows.TryGetValue(hwnd, out var win) || win.Mode == WindowMode.Floating) return false;

        win.Mode = WindowMode.Floating;
        win.FloatingRect ??= ComputeCenteredFloatingRect(GetUsableViewport());
        RemoveHwndFromColumns(ws, hwnd);
        ClampWorkspaceScroll(ws);
        return true;
    }

    public void ToggleFullscreen()
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused || !ws.Windows.TryGetValue(focused, out var win))
        {
            return;
        }

        if (win.Mode == WindowMode.Fullscreen)
        {
            win.Mode = win.PreFullscreenMode;
        }
        else
        {
            win.PreFullscreenMode = win.Mode;
            win.Mode = WindowMode.Fullscreen;
        }
    }

    public void TogglePin(nint? hwndOverride = null)
    {
        nint? target = hwndOverride ?? GetFocusedHwnd();
        if (target is not nint hwnd || FindWindow(hwnd) is not { } win)
        {
            return;
        }

        win.IsPinned = !win.IsPinned;
    }

    public void CycleLayoutMode()
    {
        var ws = ActiveWorkspace;
        ws.LayoutKind = ws.LayoutKind switch
        {
            WorkspaceLayoutKind.ScrollStrip => WorkspaceLayoutKind.InfiniteCanvas2D,
            WorkspaceLayoutKind.InfiniteCanvas2D => WorkspaceLayoutKind.Dwindle,
            WorkspaceLayoutKind.Dwindle => WorkspaceLayoutKind.Monocle,
            _ => WorkspaceLayoutKind.ScrollStrip
        };

        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            var viewport = GetUsableViewport();
            foreach (var win in ws.Windows.Values)
            {
                if (win.Mode == WindowMode.Tiled && win.CanvasWorldRect is null)
                {
                    win.CanvasWorldRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ws, viewport, Config);
                }
            }
        }
    }

    public void SetLayoutMode(WorkspaceLayoutKind kind)
    {
        ActiveWorkspace.LayoutKind = kind;
        if (kind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            var viewport = GetUsableViewport();
            foreach (var win in ActiveWorkspace.Windows.Values)
            {
                if (win.Mode == WindowMode.Tiled && win.CanvasWorldRect is null)
                {
                    win.CanvasWorldRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ActiveWorkspace, viewport, Config);
                }
            }
        }
    }

    public void UpdateFloatingRect(nint hwnd, RectPx newRect)
    {
        if (FindWindow(hwnd) is { } win)
        {
            win.FloatingRect = newRect;
        }
    }

    public void UpdateCanvasWorldRect(nint hwnd, RectPx newWorldRect)
    {
        if (FindWindow(hwnd) is { } win)
        {
            win.CanvasWorldRect = newWorldRect;
        }
    }

    public IReadOnlyList<WindowPlacementCommand> ComputeTargetPlacements()
    {
        var viewport = GetUsableViewport();
        var list = new List<WindowPlacementCommand>();
        var active = ActiveWorkspace;

        foreach (var ws in _workspaces.Values)
        {
            if (ws.Id == ActiveWorkspaceId)
            {
                // Temporarily compute using TargetScrollX/Y for target planning; runtime animator supplies animated ScrollX/Y.
                double savedX = ws.ScrollX;
                double savedY = ws.ScrollY;
                ws.ScrollX = ws.TargetScrollX;
                ws.ScrollY = ws.TargetScrollY;

                var tiled = ws.LayoutKind switch
                {
                    WorkspaceLayoutKind.InfiniteCanvas2D => InfiniteCanvasLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, Config),
                    WorkspaceLayoutKind.Dwindle => DwindleLayoutEngine.ComputeDwindlePlacements(ws, viewport, Config),
                    WorkspaceLayoutKind.Monocle => DwindleLayoutEngine.ComputeMonoclePlacements(ws, viewport),
                    _ => ScrollStripLayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, Config)
                };
                foreach (var p in tiled)
                {
                    if (p.Kind != PlacementKind.ParkedOffScreen && ws.Windows.TryGetValue(p.Hwnd, out var tw))
                    {
                        tw.LastVisibleRect = p.VisibleRect;
                    }
                }
                list.AddRange(tiled);

                ws.ScrollX = savedX;
                ws.ScrollY = savedY;

                foreach (var win in ws.Windows.Values)
                {
                    if (win.Mode == WindowMode.Fullscreen)
                    {
                        list.Add(new WindowPlacementCommand(win.Hwnd, MonitorBounds, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd));
                    }
                    else if (win.Mode == WindowMode.Floating)
                    {
                        var r = win.FloatingRect ?? ComputeCenteredFloatingRect(viewport);
                        win.LastVisibleRect = r;
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd));
                    }
                }
            }
            else
            {
                foreach (var win in ws.Windows.Values)
                {
                    if (win.IsPinned)
                    {
                        var r = win.FloatingRect ?? win.LastVisibleRect ?? ComputeCenteredFloatingRect(viewport);
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, active.FocusedHwnd == win.Hwnd));
                    }
                    else
                    {
                        var park = ViewportCalculator.ComputeParkRect(WorkArea, MonitorBounds, win.LastVisibleRect ?? win.FloatingRect);
                        list.Add(new WindowPlacementCommand(win.Hwnd, park, win.FrameInsets, PlacementKind.ParkedOffScreen, false));
                    }
                }
            }
        }

        foreach (var sp in _scratchpad.Values)
        {
            if (IsScratchpadOpen)
            {
                var r = sp.FloatingRect ?? ComputeCenteredFloatingRect(viewport, 0.72, 0.72);
                sp.LastVisibleRect = r;
                list.Add(new WindowPlacementCommand(sp.Hwnd, r, sp.FrameInsets, PlacementKind.Visible, FocusedScratchpadHwnd == sp.Hwnd));
            }
            else
            {
                var park = ViewportCalculator.ComputeParkRect(WorkArea, MonitorBounds, sp.LastVisibleRect ?? sp.FloatingRect);
                list.Add(new WindowPlacementCommand(sp.Hwnd, park, sp.FrameInsets, PlacementKind.ParkedOffScreen, false));
            }
        }

        return list;
    }

    private void InsertColumnRightOfFocused(WorkspaceState ws, nint hwnd, double widthFraction)
    {
        if (ws.FocusedHwnd is nint focused && TryFindColumnIndex(ws, focused, out int colIdx, out _))
        {
            ws.Columns.Insert(colIdx + 1, new StripColumn(widthFraction, [hwnd]));
        }
        else
        {
            ws.Columns.Add(new StripColumn(widthFraction, [hwnd]));
        }
    }

    private void EnsureFocusedVisibleInStrip(WorkspaceState ws)
    {
        if (ws.LayoutKind != WorkspaceLayoutKind.ScrollStrip || ws.FocusedHwnd is not nint focused)
        {
            return;
        }

        if (TryFindColumnIndex(ws, focused, out int colIdx, out _))
        {
            ws.TargetScrollX = ScrollStripLayoutEngine.ComputeScrollXToRevealColumn(
                ws, colIdx, GetUsableViewport(), Config, center: false);
        }
    }

    private void ClampWorkspaceScroll(WorkspaceState ws)
    {
        if (ws.LayoutKind == WorkspaceLayoutKind.ScrollStrip)
        {
            ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(ws.TargetScrollX, ws, GetUsableViewport(), Config);
        }
    }

    private static void RemoveHwndFromColumns(WorkspaceState ws, nint hwnd)
    {
        for (int i = 0; i < ws.Columns.Count; i++)
        {
            if (ws.Columns[i].WindowHandles.Remove(hwnd))
            {
                if (ws.Columns[i].WindowHandles.Count == 0)
                {
                    ws.Columns.RemoveAt(i);
                }
                break;
            }
        }
    }

    private static nint? PickNeighborHwnd(WorkspaceState ws, int preferredColIndex)
    {
        if (ws.Columns.Count > 0)
        {
            int idx = Math.Clamp(preferredColIndex, 0, ws.Columns.Count - 1);
            return ws.Columns[idx].WindowHandles.FirstOrDefault();
        }
        return ws.Windows.Keys.FirstOrDefault();
    }

    private static bool TryFindColumnIndex(WorkspaceState ws, nint hwnd, out int colIdx, out int rowIdx)
    {
        for (int c = 0; c < ws.Columns.Count; c++)
        {
            int r = ws.Columns[c].WindowHandles.IndexOf(hwnd);
            if (r >= 0)
            {
                colIdx = c;
                rowIdx = r;
                return true;
            }
        }
        colIdx = -1;
        rowIdx = -1;
        return false;
    }

    private static RectPx ComputeCenteredFloatingRect(RectPx viewport, double wRatio = 0.62, double hRatio = 0.72)
    {
        int w = Math.Max(420, (int)Math.Round(viewport.Width * wRatio));
        int h = Math.Max(320, (int)Math.Round(viewport.Height * hRatio));
        int x = viewport.X + ((viewport.Width - w) / 2);
        int y = viewport.Y + ((viewport.Height - h) / 2);
        return new RectPx(x, y, w, h);
    }
}
