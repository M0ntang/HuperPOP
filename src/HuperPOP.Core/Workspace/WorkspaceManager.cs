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
    private sealed record MinimizedSnapshot(
        int WorkspaceId,
        int ColumnIndex,
        int RowIndex,
        double WidthFraction,
        bool IsMaximized,
        bool WasStacked,
        nint? StackSiblingHwnd,
        WindowMode Mode,
        RectPx? FloatingRect,
        bool IsFloatingMaximized,
        bool IsManuallyFloated,
        bool IsManuallyTiled,
        bool IsPinned);

    private readonly Dictionary<int, WorkspaceState> _workspaces = [];
    private readonly Dictionary<nint, int> _hwndToWorkspace = [];
    private readonly Dictionary<nint, ManagedWindow> _scratchpad = [];
    private readonly Dictionary<nint, MinimizedSnapshot> _minimizedSnapshots = [];
    private readonly List<int> _history = [1];
    private int _historyCursor;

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

        MinimizedSnapshot? snap = _minimizedSnapshots.Remove(hwnd, out var savedSnap) ? savedSnap : null;
        int wsId = snap is not null && _workspaces.ContainsKey(snap.WorkspaceId)
            ? snap.WorkspaceId
            : (targetWorkspaceId is int id && _workspaces.ContainsKey(id) ? id : ActiveWorkspaceId);
        var ws = _workspaces[wsId];
        var effectiveMode = snap?.Mode ?? mode;
        var win = new ManagedWindow(hwnd, title, processName, effectiveMode, frameInsets);
        var viewport = GetUsableViewport();

        if (snap is not null)
        {
            win.FloatingRect = snap.FloatingRect;
            win.IsFloatingMaximized = snap.IsFloatingMaximized;
            win.IsManuallyFloated = snap.IsManuallyFloated;
            win.IsManuallyTiled = snap.IsManuallyTiled;
            win.IsPinned = snap.IsPinned;
        }

        if (effectiveMode == WindowMode.Floating)
        {
            win.FloatingRect ??= currentRect ?? ComputeCenteredFloatingRect(viewport);
        }
        else if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            win.CanvasWorldRect = InfiniteCanvasLayoutEngine.AllocateInitialWorldRect(ws, viewport, Config);
        }

        ws.Windows[hwnd] = win;
        _hwndToWorkspace[hwnd] = wsId;

        if (effectiveMode == WindowMode.Tiled)
        {
            if (snap is not null)
            {
                bool restoredIntoStack = false;
                if (snap.WasStacked &&
                    snap.StackSiblingHwnd is nint sibling &&
                    TryFindColumnIndex(ws, sibling, out int siblingColIdx, out _))
                {
                    var siblingHandles = ws.Columns[siblingColIdx].WindowHandles;
                    int rowIdx = Math.Clamp(snap.RowIndex, 0, siblingHandles.Count);
                    siblingHandles.Insert(rowIdx, hwnd);
                    restoredIntoStack = true;
                }

                if (!restoredIntoStack)
                {
                    if (ws.Columns.Count == 1 && !ws.Columns[0].IsMaximized && ws.VisibleColumnCount == 2)
                    {
                        ws.Columns[0].WidthFraction = Math.Clamp(1.0 - snap.WidthFraction, 0.28, 0.72);
                    }
                    int insertIdx = Math.Clamp(snap.ColumnIndex, 0, ws.Columns.Count);
                    ws.Columns.Insert(insertIdx, new StripColumn(Math.Clamp(snap.WidthFraction, 0.28, 1.0), [hwnd])
                    {
                        IsMaximized = snap.IsMaximized
                    });
                }
            }
            else
            {
                double colFrac = ComputeComplementaryColumnFraction(ws);
                ws.Columns.Add(new StripColumn(colFrac, [hwnd]));
            }
        }

        ws.FocusedHwnd = hwnd;
        EnsureFocusedVisibleInStrip(ws);
    }

    public bool MinimizeWindow(nint hwnd)
    {
        if (_hwndToWorkspace.TryGetValue(hwnd, out int wsId) &&
            _workspaces[wsId].Windows.TryGetValue(hwnd, out var win))
        {
            var ws = _workspaces[wsId];
            TryFindColumnIndex(ws, hwnd, out int colIdx, out int rowIdx);
            double widthFrac = colIdx >= 0 ? ws.Columns[colIdx].WidthFraction : Config.DefaultColumnWidthFraction;
            bool isMax = colIdx >= 0 && ws.Columns[colIdx].IsMaximized;
            bool wasStacked = colIdx >= 0 && ws.Columns[colIdx].WindowHandles.Count > 1;
            nint? sibling = wasStacked
                ? ws.Columns[colIdx].WindowHandles.FirstOrDefault(h => h != hwnd)
                : null;

            _minimizedSnapshots[hwnd] = new MinimizedSnapshot(
                wsId,
                Math.Max(0, colIdx),
                Math.Max(0, rowIdx),
                widthFrac,
                isMax,
                wasStacked,
                sibling,
                win.Mode,
                win.FloatingRect,
                win.IsFloatingMaximized,
                win.IsManuallyFloated,
                win.IsManuallyTiled,
                win.IsPinned);

            return RemoveWindowInternal(hwnd, preserveMinimizedSnapshot: true);
        }

        return RemoveWindow(hwnd);
    }

    public void PruneMinimizedSnapshots(Func<nint, bool> isAlive)
    {
        if (_minimizedSnapshots.Count == 0)
        {
            return;
        }

        List<nint>? stale = null;
        foreach (nint hwnd in _minimizedSnapshots.Keys)
        {
            if (!isAlive(hwnd))
            {
                stale ??= [];
                stale.Add(hwnd);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (nint hwnd in stale)
        {
            _minimizedSnapshots.Remove(hwnd);
        }
    }

    public bool RemoveWindow(nint hwnd) => RemoveWindowInternal(hwnd, preserveMinimizedSnapshot: false);

    private bool RemoveWindowInternal(nint hwnd, bool preserveMinimizedSnapshot)
    {
        if (!preserveMinimizedSnapshot)
        {
            _minimizedSnapshots.Remove(hwnd);
        }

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

        NormalizeSingleRemainingColumn(ws);
        ClampWorkspaceScroll(ws);
        return true;
    }

    public void SetFocus(nint hwnd, bool ensureScroll = true)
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
            SwitchWorkspace(wsId);
        }

        var ws = _workspaces[wsId];
        ws.FocusedHwnd = hwnd;
        if (ensureScroll)
        {
            EnsureFocusedVisibleInStrip(ws);
        }
    }

    public void SwitchWorkspace(int workspaceId)
    {
        int clamped = Math.Clamp(workspaceId, 1, Config.WorkspaceCount);
        if (clamped == ActiveWorkspaceId)
        {
            return;
        }

        if (_historyCursor < _history.Count - 1)
        {
            _history.RemoveRange(_historyCursor + 1, _history.Count - _historyCursor - 1);
        }
        _history.Add(clamped);
        if (_history.Count > 64)
        {
            _history.RemoveAt(0);
        }
        _historyCursor = _history.Count - 1;

        ActiveWorkspaceId = clamped;
        IsScratchpadOpen = false;
    }

    public bool SwitchWorkspaceHistoryBack()
    {
        if (_historyCursor <= 0)
        {
            return false;
        }
        _historyCursor--;
        ActiveWorkspaceId = _history[_historyCursor];
        IsScratchpadOpen = false;
        return true;
    }

    public bool SwitchWorkspaceHistoryForward()
    {
        if (_historyCursor >= _history.Count - 1)
        {
            return false;
        }
        _historyCursor++;
        ActiveWorkspaceId = _history[_historyCursor];
        IsScratchpadOpen = false;
        return true;
    }

    public void MoveFocusedToWorkspace(int workspaceId, bool follow = true)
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
            target.Columns.Add(new StripColumn(ComputeComplementaryColumnFraction(target), [hwnd]));
        }
        target.FocusedHwnd = hwnd;
        EnsureFocusedVisibleInStrip(target);

        if (follow)
        {
            SwitchWorkspace(targetId);
        }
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

        if (ws.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            double max = Grid2x2LayoutEngine.ComputeMaxScrollX(ws, GetUsableViewport(), Config);
            ws.TargetScrollX = Math.Clamp(ws.TargetScrollX + deltaX, 0.0, max);
            return;
        }

        ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(
            ws.TargetScrollX + deltaX,
            ws,
            GetUsableViewport(),
            Config);
    }

    public void ScrollStripStepSnap(int steps)
    {
        if (steps == 0)
        {
            return;
        }

        var ws = ActiveWorkspace;
        var viewport = GetUsableViewport();
        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            ws.TargetScrollX += steps * Config.WheelScrollStepPx;
            return;
        }

        var stops = ws.LayoutKind == WorkspaceLayoutKind.Grid2x2
            ? Grid2x2LayoutEngine.ComputeSnapStops(ws, viewport, Config)
            : ScrollStripLayoutEngine.ComputeSnapStops(ws, viewport, Config);

        if (stops.Count == 0)
        {
            return;
        }

        int targetIdx = FindNextSnapIndex(stops, ws.TargetScrollX, steps);
        double snappedX = stops[targetIdx];

        if (ws.LayoutKind == WorkspaceLayoutKind.ScrollStrip && FitVisiblePairAtSnap(ws, snappedX, out int alignedLeftPx))
        {
            double max = ScrollStripLayoutEngine.ComputeMaxScrollX(ws, viewport, Config);
            snappedX = Math.Clamp(alignedLeftPx, 0.0, max);
        }

        ws.TargetScrollX = snappedX;
    }

    public bool TrySoftMagneticSnap(double magnetThresholdPx = 76.0)
    {
        var ws = ActiveWorkspace;
        if (ws.LayoutKind is not (WorkspaceLayoutKind.ScrollStrip or WorkspaceLayoutKind.Grid2x2))
        {
            return false;
        }

        var viewport = GetUsableViewport();
        var stops = ws.LayoutKind == WorkspaceLayoutKind.Grid2x2
            ? Grid2x2LayoutEngine.ComputeSnapStops(ws, viewport, Config)
            : ScrollStripLayoutEngine.ComputeSnapStops(ws, viewport, Config);

        if (stops.Count == 0)
        {
            return false;
        }

        int nearest = stops[0];
        double bestDist = Math.Abs(ws.TargetScrollX - nearest);
        for (int i = 1; i < stops.Count; i++)
        {
            double d = Math.Abs(ws.TargetScrollX - stops[i]);
            if (d < bestDist)
            {
                bestDist = d;
                nearest = stops[i];
            }
        }

        if (bestDist > magnetThresholdPx)
        {
            return false;
        }

        double targetX = nearest;
        bool pairAdjusted = false;
        if (ws.LayoutKind == WorkspaceLayoutKind.ScrollStrip && FitVisiblePairAtSnap(ws, targetX, out int alignedLeftPx))
        {
            double max = ScrollStripLayoutEngine.ComputeMaxScrollX(ws, viewport, Config);
            targetX = Math.Clamp(alignedLeftPx, 0.0, max);
            pairAdjusted = true;
        }

        if (Math.Abs(ws.TargetScrollX - targetX) <= 0.5 && !pairAdjusted)
        {
            return false;
        }

        ws.TargetScrollX = targetX;
        return true;
    }

    public void SetStripScrollAbsolute(double targetX)
    {
        var ws = ActiveWorkspace;
        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            ws.TargetScrollX = targetX;
            return;
        }

        if (ws.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            double max = Grid2x2LayoutEngine.ComputeMaxScrollX(ws, GetUsableViewport(), Config);
            ws.TargetScrollX = Math.Clamp(targetX, 0.0, max);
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
        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (activeCols.Count == 0)
        {
            ws.FocusedHwnd = ws.Windows.Keys.FirstOrDefault();
            return ws.FocusedHwnd;
        }

        if (ws.FocusedHwnd is not nint focused ||
            !TryFindActiveColumnRowIndex(activeCols, focused, out int activeIdx, out int rowIdx))
        {
            ws.FocusedHwnd = direction == Direction.Left
                ? activeCols[^1].TiledHandles[0]
                : activeCols[0].TiledHandles[0];
            EnsureFocusedVisibleInStrip(ws);
            return ws.FocusedHwnd;
        }

        if (direction == Direction.Left && activeIdx > 0)
        {
            var prev = activeCols[activeIdx - 1].TiledHandles;
            ws.FocusedHwnd = prev[Math.Min(rowIdx, prev.Count - 1)];
        }
        else if (direction == Direction.Right && activeIdx + 1 < activeCols.Count)
        {
            var next = activeCols[activeIdx + 1].TiledHandles;
            ws.FocusedHwnd = next[Math.Min(rowIdx, next.Count - 1)];
        }
        else if (direction == Direction.Up && rowIdx > 0)
        {
            ws.FocusedHwnd = activeCols[activeIdx].TiledHandles[rowIdx - 1];
        }
        else if (direction == Direction.Down && rowIdx + 1 < activeCols[activeIdx].TiledHandles.Count)
        {
            ws.FocusedHwnd = activeCols[activeIdx].TiledHandles[rowIdx + 1];
        }

        EnsureFocusedVisibleInStrip(ws);
        return ws.FocusedHwnd;
    }

    public bool MoveWindowDirection(Direction direction)
    {
        var ws = ActiveWorkspace;
        if (ws.FocusedHwnd is not nint focused)
        {
            return false;
        }

        if (ws.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D &&
            ws.Windows.TryGetValue(focused, out var canvasWin) &&
            canvasWin.Mode == WindowMode.Tiled &&
            canvasWin.CanvasWorldRect is { } cr)
        {
            int step = Math.Max(80, Config.WheelScrollStepPx);
            var (dx, dy) = direction switch
            {
                Direction.Left => (-step, 0),
                Direction.Right => (step, 0),
                Direction.Up => (0, -step),
                _ => (0, step)
            };
            canvasWin.CanvasWorldRect = new RectPx(cr.X + dx, cr.Y + dy, cr.Width, cr.Height);
            return true;
        }

        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (!TryFindActiveColumnRowIndex(activeCols, focused, out int activeIdx, out int rowIdx))
        {
            return false;
        }

        bool moved = false;
        if (direction == Direction.Left && activeIdx > 0)
        {
            int srcA = activeCols[activeIdx - 1].SourceIndex;
            int srcB = activeCols[activeIdx].SourceIndex;
            (ws.Columns[srcA], ws.Columns[srcB]) = (ws.Columns[srcB], ws.Columns[srcA]);
            moved = true;
        }
        else if (direction == Direction.Right && activeIdx + 1 < activeCols.Count)
        {
            int srcA = activeCols[activeIdx].SourceIndex;
            int srcB = activeCols[activeIdx + 1].SourceIndex;
            (ws.Columns[srcA], ws.Columns[srcB]) = (ws.Columns[srcB], ws.Columns[srcA]);
            moved = true;
        }
        else if (direction == Direction.Up && rowIdx > 0)
        {
            var handles = ws.Columns[activeCols[activeIdx].SourceIndex].WindowHandles;
            nint targetHwnd = activeCols[activeIdx].TiledHandles[rowIdx - 1];
            int idxCur = handles.IndexOf(focused);
            int idxTarget = handles.IndexOf(targetHwnd);
            if (idxCur >= 0 && idxTarget >= 0)
            {
                (handles[idxTarget], handles[idxCur]) = (handles[idxCur], handles[idxTarget]);
                moved = true;
            }
        }
        else if (direction == Direction.Down && rowIdx + 1 < activeCols[activeIdx].TiledHandles.Count)
        {
            var handles = ws.Columns[activeCols[activeIdx].SourceIndex].WindowHandles;
            nint targetHwnd = activeCols[activeIdx].TiledHandles[rowIdx + 1];
            int idxCur = handles.IndexOf(focused);
            int idxTarget = handles.IndexOf(targetHwnd);
            if (idxCur >= 0 && idxTarget >= 0)
            {
                (handles[idxCur], handles[idxTarget]) = (handles[idxTarget], handles[idxCur]);
                moved = true;
            }
        }

        EnsureFocusedVisibleInStrip(ws);
        return moved;
    }

    public bool SwapWindows(nint hwndA, nint hwndB)
    {
        if (hwndA == hwndB)
        {
            return false;
        }

        var ws = ActiveWorkspace;
        if (!TryFindColumnIndex(ws, hwndA, out int colA, out int rowA) ||
            !TryFindColumnIndex(ws, hwndB, out int colB, out int rowB))
        {
            return false;
        }

        (ws.Columns[colA].WindowHandles[rowA], ws.Columns[colB].WindowHandles[rowB]) =
            (ws.Columns[colB].WindowHandles[rowB], ws.Columns[colA].WindowHandles[rowA]);

        EnsureFocusedVisibleInStrip(ws);
        return true;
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

    public void ResizePairedColumnWidth(nint hwnd, double newWidthFraction, bool draggedLeftEdge)
    {
        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId))
        {
            return;
        }
        var ws = _workspaces[wsId];
        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (activeCols.Count >= 2 && TryFindActiveColumnIndex(activeCols, hwnd, out int activeIdx))
        {
            int neighborIdx;
            if (draggedLeftEdge && activeIdx > 0)
            {
                neighborIdx = activeIdx - 1;
            }
            else if (!draggedLeftEdge && activeIdx + 1 < activeCols.Count)
            {
                neighborIdx = activeIdx + 1;
            }
            else
            {
                neighborIdx = activeIdx > 0 ? activeIdx - 1 : activeIdx + 1;
            }

            var col = activeCols[activeIdx].Column;
            var neighbor = activeCols[neighborIdx].Column;
            col.IsMaximized = false;
            neighbor.IsMaximized = false;
            const double minPairedFraction = 0.28;
            double prevCol = col.WidthFraction;
            double prevNeighbor = neighbor.WidthFraction;
            double pairSum = Math.Clamp(prevCol + prevNeighbor, minPairedFraction * 2, 1.85);
            double clamped = Math.Clamp(newWidthFraction, minPairedFraction, 1.0);

            if (activeCols.Count == 2 || pairSum >= 0.99)
            {
                double maxAllowed = Math.Max(minPairedFraction, pairSum - minPairedFraction);
                clamped = Math.Clamp(clamped, minPairedFraction, maxAllowed);
                col.WidthFraction = clamped;
                neighbor.WidthFraction = Math.Max(minPairedFraction, pairSum - clamped);
            }
            else
            {
                // On 3+ columns where the pair didn't fill a whole screen, never crush the neighbor below 0.28.
                double delta = clamped - prevCol;
                double desiredNeighbor = prevNeighbor - delta;
                col.WidthFraction = clamped;
                neighbor.WidthFraction = Math.Clamp(desiredNeighbor, minPairedFraction, 0.85);
            }
            ClampWorkspaceScroll(ws);
        }
        else if (TryFindColumnIndex(ws, hwnd, out int colIdx, out _))
        {
            ws.Columns[colIdx].IsMaximized = false;
            ws.Columns[colIdx].WidthFraction = Math.Clamp(newWidthFraction, 0.2, 1.0);
            ClampWorkspaceScroll(ws);
        }
    }

    public void ApplyColumnPreset(int preset)
    {
        var ws = ActiveWorkspace;
        if (preset == 4)
        {
            ws.LayoutKind = WorkspaceLayoutKind.Grid2x2;
            ws.VisibleColumnCount = 2;
            ws.TargetScrollX = 0;
            foreach (var col in ws.Columns)
            {
                col.IsMaximized = false;
            }
            return;
        }

        int count = Math.Clamp(preset, 1, 3);
        ws.LayoutKind = WorkspaceLayoutKind.ScrollStrip;
        ws.VisibleColumnCount = count;
        double frac = count switch
        {
            1 => 1.0,
            3 => 1.0 / 3.0,
            _ => 0.5
        };

        foreach (var col in ws.Columns)
        {
            col.IsMaximized = false;
            col.WidthFraction = frac;
        }
        EnsureFocusedVisibleInStrip(ws);
    }

    public void ToggleColumnMaximize(nint? hwndOverride = null) => ToggleMaximizeWindow(hwndOverride);

    public void ToggleMaximizeWindow(nint? hwndOverride = null)
    {
        nint? candidate = hwndOverride ?? GetFocusedHwnd();
        if (candidate is not nint target || !_hwndToWorkspace.TryGetValue(target, out int wsId))
        {
            return;
        }

        var ws = _workspaces[wsId];
        if (!ws.Windows.TryGetValue(target, out var win))
        {
            return;
        }

        var viewport = GetUsableViewport();
        if (win.Mode == WindowMode.Floating)
        {
            if (!win.IsFloatingMaximized)
            {
                win.PreMaximizeFloatingRect = win.FloatingRect ?? win.LastVisibleRect ?? ComputeCenteredFloatingRect(viewport, 0.72, 0.76);
                win.IsFloatingMaximized = true;
                win.FloatingRect = viewport;
            }
            else
            {
                win.IsFloatingMaximized = false;
                win.FloatingRect = win.PreMaximizeFloatingRect ?? ComputeCenteredFloatingRect(viewport, 0.72, 0.76);
            }
            ws.FocusedHwnd = target;
            return;
        }

        if (win.Mode == WindowMode.Fullscreen)
        {
            win.Mode = WindowMode.Tiled;
            if (!ws.Columns.Any(c => c.WindowHandles.Contains(target)))
            {
                ws.Columns.Add(new StripColumn(ComputeComplementaryColumnFraction(ws), [target]));
            }
        }

        if (ws.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            ws.LayoutKind = WorkspaceLayoutKind.ScrollStrip;
        }

        if (!TryFindColumnIndex(ws, target, out int colIdx, out _))
        {
            ws.Columns.Add(new StripColumn(ComputeComplementaryColumnFraction(ws), [target]));
            colIdx = ws.Columns.Count - 1;
        }

        var col = ws.Columns[colIdx];
        if (!col.IsMaximized)
        {
            col.PreMaximizeWidthFraction = col.WidthFraction;
            col.IsMaximized = true;
            col.WidthFraction = 1.0;
        }
        else
        {
            col.IsMaximized = false;
            col.WidthFraction = Math.Clamp(col.PreMaximizeWidthFraction, 0.25, 0.75);
        }

        ws.FocusedHwnd = target;
        EnsureFocusedVisibleInStrip(ws);

        if (!col.IsMaximized && ws.LayoutKind == WorkspaceLayoutKind.ScrollStrip && FitVisiblePairAtSnap(ws, ws.TargetScrollX, out int alignedLeft))
        {
            double max = ScrollStripLayoutEngine.ComputeMaxScrollX(ws, viewport, Config);
            ws.TargetScrollX = Math.Clamp(alignedLeft, 0.0, max);
        }
    }

    public bool RestoreFloatingFromMaximize(nint hwnd, RectPx? movedRect = null)
    {
        if (FindWindow(hwnd) is not { Mode: WindowMode.Floating, IsFloatingMaximized: true } win)
        {
            return false;
        }

        var viewport = GetUsableViewport();
        var baseRect = win.PreMaximizeFloatingRect ?? ComputeCenteredFloatingRect(viewport, 0.72, 0.76);
        win.IsFloatingMaximized = false;
        win.FloatingRect = movedRect is { } mr
            ? new RectPx(mr.X, mr.Y, baseRect.Width, baseRect.Height)
            : baseRect;
        return true;
    }

    public bool ApplyTiledMinWidth(nint hwnd, int minVisibleWidthPx, IReadOnlySet<nint>? minClampedHwnds = null)
    {
        if (!_hwndToWorkspace.TryGetValue(hwnd, out int wsId))
        {
            return false;
        }

        var ws = _workspaces[wsId];
        if (!ws.Windows.TryGetValue(hwnd, out var win) || win.Mode != WindowMode.Tiled)
        {
            return false;
        }

        if (!TryFindColumnIndex(ws, hwnd, out int colIdx, out _))
        {
            return false;
        }

        var viewport = GetUsableViewport();
        double vpW = Math.Max(400, viewport.Width);
        double neededFraction = Math.Clamp((minVisibleWidthPx + Config.GapsIn) / (double)(vpW + Config.GapsIn), 0.2, 1.0);
        var col = ws.Columns[colIdx];
        if (col.IsMaximized || col.WidthFraction >= neededFraction - 0.005)
        {
            return false;
        }

        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        bool neighborAlsoClamped = activeCols.Count == 2 && minClampedHwnds is not null &&
            activeCols.Any(c => !c.TiledHandles.Contains(hwnd) && c.TiledHandles.Any(h => minClampedHwnds.Contains(h)));

        if (activeCols.Count == 2 && !neighborAlsoClamped && 1.0 - neededFraction >= 0.28)
        {
            ResizePairedColumnWidth(hwnd, neededFraction, draggedLeftEdge: false);
        }
        else
        {
            col.WidthFraction = neededFraction;
            if (ws.FocusedHwnd == hwnd)
            {
                EnsureFocusedVisibleInStrip(ws);
            }
            else
            {
                ClampWorkspaceScroll(ws);
            }
        }
        return true;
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

    public void ToggleFloating(nint? hwndOverride = null)
    {
        nint? candidate = hwndOverride ?? GetFocusedHwnd();
        if (candidate is not nint target || !_hwndToWorkspace.TryGetValue(target, out int wsId))
        {
            return;
        }

        var ws = _workspaces[wsId];
        if (!ws.Windows.TryGetValue(target, out var win))
        {
            return;
        }

        var viewport = GetUsableViewport();
        if (win.Mode is WindowMode.Tiled or WindowMode.Fullscreen)
        {
            win.Mode = WindowMode.Floating;
            win.IsManuallyFloated = true;
            win.IsManuallyTiled = false;
            win.IsFloatingMaximized = false;
            if (win.FloatingRect is not { } fr || fr.Width >= viewport.Width - 40 || fr.Height >= viewport.Height - 40)
            {
                win.FloatingRect = ComputeCenteredFloatingRect(viewport, 0.72, 0.76);
            }
            RemoveHwndFromColumns(ws, target);
            NormalizeSingleRemainingColumn(ws);
            ClampWorkspaceScroll(ws);
            ws.FocusedHwnd = target;
        }
        else if (win.Mode == WindowMode.Floating)
        {
            win.Mode = WindowMode.Tiled;
            win.IsManuallyFloated = false;
            win.IsManuallyTiled = true;
            win.IsFloatingMaximized = false;
            double colFrac = ComputeComplementaryColumnFraction(ws);
            ws.Columns.Add(new StripColumn(colFrac, [target]));
            ws.FocusedHwnd = target;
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

                if (matchesUserFloat && win.Mode == WindowMode.Tiled && !win.IsManuallyTiled)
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
                        ws.Columns.Add(new StripColumn(ComputeComplementaryColumnFraction(ws), [win.Hwnd]));
                    }
                }
            }
            NormalizeSingleRemainingColumn(ws);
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
        NormalizeSingleRemainingColumn(ws);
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
                    WorkspaceLayoutKind.Grid2x2 => Grid2x2LayoutEngine.ComputePlacements(ws, viewport, MonitorBounds, Config),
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
                        list.Add(new WindowPlacementCommand(win.Hwnd, MonitorBounds, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd, WindowMode.Fullscreen));
                    }
                    else if (win.Mode == WindowMode.Floating)
                    {
                        var r = win.FloatingRect ?? ComputeCenteredFloatingRect(viewport);
                        win.LastVisibleRect = r;
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd, WindowMode.Floating, win.IsFloatingMaximized));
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
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, active.FocusedHwnd == win.Hwnd, WindowMode.Floating, win.IsFloatingMaximized));
                    }
                    else
                    {
                        var park = ViewportCalculator.ComputeParkRect(WorkArea, MonitorBounds, win.LastVisibleRect ?? win.FloatingRect);
                        list.Add(new WindowPlacementCommand(win.Hwnd, park, win.FrameInsets, PlacementKind.ParkedOffScreen, false, win.Mode, HideWhenParked: true));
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
                list.Add(new WindowPlacementCommand(sp.Hwnd, r, sp.FrameInsets, PlacementKind.Visible, FocusedScratchpadHwnd == sp.Hwnd, WindowMode.Scratchpad));
            }
            else
            {
                var park = ViewportCalculator.ComputeParkRect(WorkArea, MonitorBounds, sp.LastVisibleRect ?? sp.FloatingRect);
                list.Add(new WindowPlacementCommand(sp.Hwnd, park, sp.FrameInsets, PlacementKind.ParkedOffScreen, false, WindowMode.Scratchpad, HideWhenParked: true));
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
        if (ws.FocusedHwnd is not nint focused)
        {
            return;
        }

        if (ws.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            ws.TargetScrollX = Grid2x2LayoutEngine.ComputeScrollXToRevealWindow(
                ws, focused, GetUsableViewport(), Config);
            return;
        }

        if (ws.LayoutKind != WorkspaceLayoutKind.ScrollStrip)
        {
            return;
        }

        if (TryFindColumnIndex(ws, focused, out int colIdx, out _))
        {
            ws.TargetScrollX = ScrollStripLayoutEngine.ComputeScrollXToRevealColumn(
                ws, colIdx, GetUsableViewport(), Config, center: false);
        }
    }

    private double GetDefaultFractionForWorkspace(WorkspaceState ws) => ws.VisibleColumnCount switch
    {
        1 => 1.0,
        3 => 1.0 / 3.0,
        _ => Config.DefaultColumnWidthFraction
    };

    private double ComputeComplementaryColumnFraction(WorkspaceState ws)
    {
        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (ws.VisibleColumnCount == 2 && activeCols.Count > 0 && !activeCols[^1].Column.IsMaximized)
        {
            return Math.Clamp(1.0 - activeCols[^1].Column.WidthFraction, 0.25, 0.75);
        }
        return GetDefaultFractionForWorkspace(ws);
    }

    private void NormalizeSingleRemainingColumn(WorkspaceState ws)
    {
        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (activeCols.Count == 1 && !activeCols[0].Column.IsMaximized)
        {
            activeCols[0].Column.WidthFraction = GetDefaultFractionForWorkspace(ws);
        }
    }

    private static int FindNextSnapIndex(IReadOnlyList<int> stops, double currentTargetX, int steps)
    {
        if (steps > 0)
        {
            int nextIdx = -1;
            for (int i = 0; i < stops.Count; i++)
            {
                if (stops[i] > currentTargetX + 2.0)
                {
                    nextIdx = i;
                    break;
                }
            }
            if (nextIdx < 0)
            {
                return stops.Count - 1;
            }
            return Math.Clamp(nextIdx + (steps - 1), 0, stops.Count - 1);
        }

        int prevIdx = -1;
        for (int i = stops.Count - 1; i >= 0; i--)
        {
            if (stops[i] < currentTargetX - 2.0)
            {
                prevIdx = i;
                break;
            }
        }
        if (prevIdx < 0)
        {
            return 0;
        }
        return Math.Clamp(prevIdx - (Math.Abs(steps) - 1), 0, stops.Count - 1);
    }

    private bool FitVisiblePairAtSnap(WorkspaceState ws, double targetScrollX, out int alignedLeftPx)
    {
        alignedLeftPx = (int)Math.Round(targetScrollX);
        if (ws.VisibleColumnCount != 2)
        {
            return false;
        }

        var viewport = GetUsableViewport();
        var activeCols = ScrollStripLayoutEngine.GetActiveColumns(ws);
        if (activeCols.Count < 2)
        {
            return false;
        }

        var widths = ScrollStripLayoutEngine.ComputeAllColumnWidthsPx(activeCols, viewport, Config);
        int maxScroll = Math.Max(0, ScrollStripLayoutEngine.ComputeTotalStripWidth(widths, Config.GapsIn) - viewport.Width);

        int[] colLefts = new int[activeCols.Count];
        int stripX = 0;
        for (int i = 0; i < activeCols.Count; i++)
        {
            colLefts[i] = stripX;
            stripX += widths[i] + Config.GapsIn;
        }

        int bestIdx = -1;
        int bestDist = int.MaxValue;
        for (int i = 0; i < activeCols.Count - 1; i++)
        {
            int d = Math.Abs(colLefts[i] - alignedLeftPx);
            if (d < bestDist)
            {
                bestDist = d;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0 && bestDist <= 4)
        {
            var leftCol = activeCols[bestIdx].Column;
            var rightCol = activeCols[bestIdx + 1].Column;
            if (!leftCol.IsMaximized && !rightCol.IsMaximized &&
                leftCol.WidthFraction >= 0.49 &&
                Math.Abs(leftCol.WidthFraction + rightCol.WidthFraction - 1.0) > 0.01)
            {
                rightCol.WidthFraction = Math.Clamp(1.0 - leftCol.WidthFraction, 0.28, 0.72);
                alignedLeftPx = colLefts[bestIdx];
                return true;
            }
            return false;
        }

        if (alignedLeftPx >= maxScroll - 4)
        {
            var leftCol = activeCols[^2].Column;
            var rightCol = activeCols[^1].Column;
            if (!leftCol.IsMaximized && !rightCol.IsMaximized &&
                leftCol.WidthFraction >= 0.49 &&
                Math.Abs(leftCol.WidthFraction + rightCol.WidthFraction - 1.0) > 0.01)
            {
                rightCol.WidthFraction = Math.Clamp(1.0 - leftCol.WidthFraction, 0.28, 0.72);
                var updatedWidths = ScrollStripLayoutEngine.ComputeAllColumnWidthsPx(activeCols, viewport, Config);
                int updatedLeft = 0;
                for (int i = 0; i < activeCols.Count - 2; i++)
                {
                    updatedLeft += updatedWidths[i] + Config.GapsIn;
                }
                alignedLeftPx = updatedLeft;
                return true;
            }
        }

        return false;
    }

    private static bool TryFindActiveColumnRowIndex(
        IReadOnlyList<ScrollStripLayoutEngine.ActiveStripColumn> activeCols,
        nint hwnd,
        out int activeIdx,
        out int rowIdx)
    {
        for (int i = 0; i < activeCols.Count; i++)
        {
            var handles = activeCols[i].TiledHandles;
            for (int r = 0; r < handles.Count; r++)
            {
                if (handles[r] == hwnd)
                {
                    activeIdx = i;
                    rowIdx = r;
                    return true;
                }
            }
        }
        activeIdx = -1;
        rowIdx = -1;
        return false;
    }

    private static bool TryFindActiveColumnIndex(
        IReadOnlyList<ScrollStripLayoutEngine.ActiveStripColumn> activeCols,
        nint hwnd,
        out int activeIdx)
    {
        for (int i = 0; i < activeCols.Count; i++)
        {
            if (activeCols[i].TiledHandles.Contains(hwnd))
            {
                activeIdx = i;
                return true;
            }
        }
        activeIdx = -1;
        return false;
    }

    private void ClampWorkspaceScroll(WorkspaceState ws)
    {
        if (ws.LayoutKind == WorkspaceLayoutKind.ScrollStrip)
        {
            ws.TargetScrollX = ScrollStripLayoutEngine.ClampScrollX(ws.TargetScrollX, ws, GetUsableViewport(), Config);
        }
        else if (ws.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            double max = Grid2x2LayoutEngine.ComputeMaxScrollX(ws, GetUsableViewport(), Config);
            ws.TargetScrollX = Math.Clamp(ws.TargetScrollX, 0.0, max);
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
