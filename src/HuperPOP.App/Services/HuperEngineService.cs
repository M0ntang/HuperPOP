using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media;
using HuperPOP.Core.Animation;
using HuperPOP.Core.Config;
using HuperPOP.Core.Layouts;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Rules;
using HuperPOP.Core.Workspace;
using HuperPOP.Win32.Appearance;
using HuperPOP.Win32.Compatibility;
using HuperPOP.Win32.Discovery;
using HuperPOP.Win32.Hooks;
using HuperPOP.Win32.Ipc;
using HuperPOP.Win32.Launcher;
using HuperPOP.Win32.Native;
using HuperPOP.Win32.Positioning;
using HuperPOP.Win32.Safety;

namespace HuperPOP.App.Services;

/// <summary>
/// Central runtime orchestrator connecting Core layouts, SpringAnimator, WinEventTracker,
/// LowLevelInputService, WindowPositioner, NamedPipeIpcServer, and VSync DwmFlush frame loop.
/// </summary>
public sealed partial class HuperEngineService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly StartupOptions _options;
    private readonly ConfigService _configService;
    private readonly WorkspaceManager _workspace;
    private readonly SpringAnimator _animator = new();
    private readonly WindowPositioner _positioner = new();
    private readonly WindowRescueGuard _rescueGuard = new();
    private readonly Dictionary<nint, ImageSource?> _iconCache = [];
    private readonly HashSet<nint> _uipiIgnoredHwnds = [];
    private readonly AutoResetEvent _wakeFrameLoop = new(false);
    private readonly object _sync = new();

    private WinEventTracker? _winEvents;
    private LowLevelInputService? _inputService;
    private NamedPipeIpcServer? _ipcServer;
    private Thread? _frameThread;
    private Timer? _reconcileTimer;
    private volatile bool _running;
    private volatile bool _layoutDirty;
    private nint? _lastStyledFocusHwnd;
    private nint _dragHwnd;
    private RectPx _dragStartRect;
    private int _dragAccumX;
    private int _dragAccumY;
    private nint _nativeResizeHwnd;
    private RectPx _nativeResizeStartRect;
    private int _nativeResizeLastWidth;
    private volatile bool _applyingNativeNeighborResize;
    private Func<bool>? _isOverlayVisible;
    private FluentThemeColors _theme;
    private string? _conflictingWm;

    public event Action? StateChanged;
    public event Action? ToggleLauncherRequested;
    public event Action? ToggleOverviewRequested;
    public event Action? ToggleMenuRequested;
    public event Action? ExitRequested;

    public HuperConfig Config => _configService.Current;
    public FluentThemeColors Theme => _theme;
    public string? ConflictingWmName => _conflictingWm;

    public HuperEngineService(StartupOptions options, ConfigService configService)
    {
        _options = options;
        _configService = configService;

        var mon = DisplayMonitorService.GetPrimaryMonitor();
        _workspace = new WorkspaceManager(configService.Current, mon.WorkArea, mon.Bounds);
        _theme = DwmFluentStyler.ReadSystemTheme(
            configService.Current.UseSystemAccentColor,
            configService.Current.CustomAccentHex);

        _configService.ConfigChanged += OnConfigChanged;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        var mon = DisplayMonitorService.GetPrimaryMonitor();
        _rescueGuard.RescueOrphanedWindowsFromPreviousSession(mon.WorkArea, mon.Bounds);
        _conflictingWm = string.IsNullOrWhiteSpace(_options.SandboxPrefix)
            ? ConflictingWmDetector.DetectRunningConflict()?.ProcessName
            : null;

        ScanAndAdoptInitialWindows();

        _winEvents = new WinEventTracker(OnWindowLifecycleEvent);
        _winEvents.Start();

        if (!_options.NoGlobalHooks)
        {
            _inputService = new LowLevelInputService(OnInputCommand, () => Config.WheelScrollStepPx);
            _inputService.Start();
        }

        _ipcServer = new NamedPipeIpcServer(_options.PipeName, HandleIpcAsync);
        _ipcServer.Start();

        _frameThread = new Thread(FrameLoop)
        {
            IsBackground = true,
            Name = "HuperPOP.FrameLoop",
            Priority = ThreadPriority.AboveNormal
        };
        _frameThread.Start();

        _reconcileTimer = new Timer(_ => ReconcileDesktopState(), null, 1000, 1000);
        StateChanged?.Invoke();
    }

    public void RefreshTheme()
    {
        lock (_sync)
        {
            _theme = DwmFluentStyler.ReadSystemTheme(
                Config.UseSystemAccentColor,
                Config.CustomAccentHex);
            ApplyFocusStylingLocked(_workspace.GetFocusedHwnd());
        }
        StateChanged?.Invoke();
    }

    public void DispatchCommand(InputCommand cmd) => OnInputCommand(cmd);

    public void SetOverlayVisibilityProbe(Func<bool> probe) => _isOverlayVisible = probe;

    public void FocusAndRevealWindow(nint hwnd)
    {
        bool isFloating = false;
        lock (_sync)
        {
            _workspace.SetFocus(hwnd);
            isFloating = _workspace.FindWindow(hwnd)?.Mode is WindowMode.Floating or WindowMode.Scratchpad;
            ScheduleLayoutSyncLocked(immediate: false);
        }
        WindowPositioner.BringWindowToFront(hwnd, isFloating);
        StateChanged?.Invoke();
    }

    public void ClearConflictBanner()
    {
        lock (_sync)
        {
            _conflictingWm = null;
        }
        StateChanged?.Invoke();
    }

    public void SetScrollAbsolute(double targetX)
    {
        lock (_sync)
        {
            _workspace.SetStripScrollAbsolute(targetX);
            ScheduleLayoutSyncLocked(immediate: true);
        }
        StateChanged?.Invoke();
    }

    public void RescanWindows()
    {
        lock (_sync)
        {
            ScanAndAdoptInitialWindowsLocked();
            ScheduleLayoutSyncLocked(immediate: false);
        }
        StateChanged?.Invoke();
    }

    private void ReconcileDesktopState()
    {
        if (!_running) return;
        bool changed = false;
        lock (_sync)
        {
            // Refresh display work area in case taskbar auto-hide or monitor changed
            var mon = DisplayMonitorService.GetPrimaryMonitor();
            if (mon.WorkArea != _workspace.WorkArea || mon.Bounds != _workspace.MonitorBounds)
            {
                _workspace.UpdateDisplayBounds(mon.WorkArea, mon.Bounds);
                changed = true;
            }

            // Purge windows that became invalid, minimized, cloaked, or hidden externally
            var toRemove = new List<nint>();
            foreach (var ws in _workspace.AllWorkspaces)
            {
                foreach (var hwnd in ws.Windows.Keys)
                {
                    if (!User32.IsWindow(hwnd) || User32.IsIconic(hwnd) || !User32.IsWindowVisible(hwnd))
                    {
                        toRemove.Add(hwnd);
                    }
                    else if (DwmApi.DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    {
                        toRemove.Add(hwnd);
                    }
                }
            }
            foreach (nint h in toRemove)
            {
                if (_workspace.RemoveWindow(h))
                {
                    _animator.RemoveWindow(h);
                    _positioner.InvalidateCache(h);
                    _iconCache.Remove(h);
                    changed = true;
                }
            }

            // Adopt any newly eligible windows that appeared without a hook trigger
            if (ScanAndAdoptInitialWindowsLocked() > 0)
            {
                changed = true;
            }

            if (changed)
            {
                ScheduleLayoutSyncLocked(immediate: false);
            }
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private void ScanAndAdoptInitialWindows()
    {
        lock (_sync)
        {
            ScanAndAdoptInitialWindowsLocked();
            ApplyAnimatedStepLocked(0.0, forceImmediate: true);
        }
    }

    private int ScanAndAdoptInitialWindowsLocked()
    {
        int adopted = 0;
        var candidates = WindowScanner.EnumerateCandidateWindows().Reverse();
        foreach (var candidate in candidates)
        {
            if (TryAdoptCandidateLocked(candidate))
            {
                adopted++;
            }
        }

        nint fg = User32.GetForegroundWindow();
        if (fg != 0 && _workspace.ContainsWindow(fg))
        {
            _workspace.SetFocus(fg);
        }

        return adopted;
    }

    private bool TryAdoptWindowLocked(nint hwnd)
    {
        if (_workspace.ContainsWindow(hwnd) || _uipiIgnoredHwnds.Contains(hwnd))
        {
            return false;
        }

        if (!WindowScanner.TryGetCandidateInfo(hwnd, out var info))
        {
            return false;
        }

        return TryAdoptCandidateLocked(info);
    }

    private bool TryAdoptCandidateLocked(WindowCandidateInfo info)
    {
        if (_workspace.ContainsWindow(info.Hwnd) || _uipiIgnoredHwnds.Contains(info.Hwnd))
        {
            return false;
        }

        var decision = WindowEligibilityEvaluator.Evaluate(info, Config);
        if (decision == EligibilityDecision.Ignore)
        {
            return false;
        }

        var mode = decision switch
        {
            EligibilityDecision.Float => WindowMode.Floating,
            EligibilityDecision.Fullscreen => WindowMode.Fullscreen,
            _ => WindowMode.Tiled
        };

        int? ruleWs = WindowEligibilityEvaluator.FindRuleWorkspaceId(info, Config);
        if (mode == WindowMode.Tiled && User32.IsZoomed(info.Hwnd))
        {
            User32.ShowWindow(info.Hwnd, Win32Constants.SW_RESTORE);
        }

        var insets = WindowPositioner.QueryExtendedFrameDelta(info.Hwnd);
        var curRect = WindowPositioner.QueryVisibleBounds(info.Hwnd);
        _workspace.AdoptWindow(info.Hwnd, info.Title, info.ProcessName, mode, insets, ruleWs, curRect);
        EnsureIconCached(info.Hwnd);
        return true;
    }

    private void OnWindowLifecycleEvent(WindowLifecycleEvent ev)
    {
        bool changed = false;
        lock (_sync)
        {
            switch (ev.Kind)
            {
                case WindowLifecycleEventKind.ShownOrCreated:
                case WindowLifecycleEventKind.Restored:
                    if (TryAdoptWindowLocked(ev.Hwnd))
                    {
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.DestroyedOrHidden:
                case WindowLifecycleEventKind.Minimized:
                    if (_workspace.RemoveWindow(ev.Hwnd))
                    {
                        _animator.RemoveWindow(ev.Hwnd);
                        _positioner.InvalidateCache(ev.Hwnd);
                        _iconCache.Remove(ev.Hwnd);
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.ForegroundChanged:
                    if (_workspace.ContainsWindow(ev.Hwnd))
                    {
                        _workspace.SetFocus(ev.Hwnd);
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    else if (TryAdoptWindowLocked(ev.Hwnd))
                    {
                        _workspace.SetFocus(ev.Hwnd);
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.TitleChanged:
                    if (_workspace.FindWindow(ev.Hwnd) is { } mw)
                    {
                        string title = WindowScanner.GetWindowTitle(ev.Hwnd);
                        if (!string.IsNullOrEmpty(title) && mw.Title != title)
                        {
                            mw.Title = title;
                            changed = true;
                        }
                    }
                    else if (TryAdoptWindowLocked(ev.Hwnd))
                    {
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.MoveSizeStarted:
                    if (_workspace.FindWindow(ev.Hwnd) is { Mode: WindowMode.Tiled } &&
                        WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } startBounds)
                    {
                        _nativeResizeHwnd = ev.Hwnd;
                        _nativeResizeStartRect = startBounds;
                        _nativeResizeLastWidth = startBounds.Width;
                    }
                    break;

                case WindowLifecycleEventKind.LocationChanged:
                    if (!_applyingNativeNeighborResize &&
                        _nativeResizeHwnd == ev.Hwnd &&
                        _workspace.FindWindow(ev.Hwnd) is { Mode: WindowMode.Tiled } &&
                        WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } curBounds &&
                        Math.Abs(curBounds.Width - _nativeResizeLastWidth) >= 2)
                    {
                        _nativeResizeLastWidth = curBounds.Width;
                        bool draggedLeftEdge = Math.Abs(curBounds.X - _nativeResizeStartRect.X) >
                                               Math.Abs(curBounds.Right - _nativeResizeStartRect.Right) + 2;
                        double vpW = Math.Max(400, _workspace.GetUsableViewport().Width);
                        double newFrac = (curBounds.Width + Config.GapsIn) / (vpW + Config.GapsIn);
                        _workspace.ResizePairedColumnWidth(ev.Hwnd, newFrac, draggedLeftEdge);

                        var targets = _workspace.ComputeTargetPlacements()
                            .Where(c => c.Kind == PlacementKind.Visible && c.Hwnd != ev.Hwnd)
                            .ToList();
                        _applyingNativeNeighborResize = true;
                        try
                        {
                            _positioner.ApplyPlacements(targets, skipHwnd: ev.Hwnd);
                        }
                        finally
                        {
                            _applyingNativeNeighborResize = false;
                        }
                        ScheduleLayoutSyncLocked(immediate: true);
                    }
                    break;

                case WindowLifecycleEventKind.MoveSizeEnded:
                    if (_nativeResizeHwnd == ev.Hwnd)
                    {
                        _nativeResizeHwnd = 0;
                        ScheduleLayoutSyncLocked(immediate: true);
                        changed = true;
                    }
                    else if (_workspace.FindWindow(ev.Hwnd) is { } moved && moved.Mode == WindowMode.Floating)
                    {
                        if (WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } r)
                        {
                            _workspace.UpdateFloatingRect(ev.Hwnd, r);
                            changed = true;
                        }
                    }
                    break;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    private void OnInputCommand(InputCommand cmd)
    {
        if (cmd.Kind == InputCommandKind.ToggleLauncher)
        {
            ToggleLauncherRequested?.Invoke();
            return;
        }
        if (cmd.Kind == InputCommandKind.ToggleOverview)
        {
            ToggleOverviewRequested?.Invoke();
            return;
        }
        if (cmd.Kind == InputCommandKind.ToggleMenu)
        {
            ToggleMenuRequested?.Invoke();
            return;
        }
        if (cmd.Kind == InputCommandKind.LaunchTerminal)
        {
            StartMenuAppScanner.Launch(Config.TerminalCommand);
            return;
        }
        if (cmd.Kind == InputCommandKind.ExitWm)
        {
            ExitRequested?.Invoke();
            return;
        }

        nint? focusToBringFront = null;
        bool focusIsFloating = false;
        bool hoverOnly = false;
        bool immediate = false;

        lock (_sync)
        {
            switch (cmd.Kind)
            {
                case InputCommandKind.SwitchWorkspace:
                    _workspace.SwitchWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    immediate = true;
                    break;
                case InputCommandKind.MoveToWorkspace:
                    _workspace.MoveFocusedToWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    immediate = true;
                    break;
                case InputCommandKind.WorkspaceHistoryBack:
                    if (_workspace.SwitchWorkspaceHistoryBack())
                    {
                        focusToBringFront = _workspace.GetFocusedHwnd();
                        immediate = true;
                    }
                    break;
                case InputCommandKind.WorkspaceHistoryForward:
                    if (_workspace.SwitchWorkspaceHistoryForward())
                    {
                        focusToBringFront = _workspace.GetFocusedHwnd();
                        immediate = true;
                    }
                    break;
                case InputCommandKind.SetColumnPreset:
                    _workspace.ApplyColumnPreset(cmd.IntArg);
                    immediate = true;
                    break;
                case InputCommandKind.HoverPoint:
                    if (!Config.EnableFocusFollowsMouse || _nativeResizeHwnd != 0 || _dragHwnd != 0 || _isOverlayVisible?.Invoke() == true)
                    {
                        return;
                    }
                    nint underCursor = User32.WindowFromPoint(new POINT { X = (int)cmd.DoubleX, Y = (int)cmd.DoubleY });
                    if (underCursor == 0)
                    {
                        return;
                    }
                    nint rootHwnd = User32.GetAncestor(underCursor, Win32Constants.GA_ROOT);
                    if (rootHwnd == 0)
                    {
                        rootHwnd = underCursor;
                    }
                    if (_workspace.GetFocusedHwnd() == rootHwnd || _workspace.FindWindow(rootHwnd) is null)
                    {
                        return;
                    }
                    _workspace.SetFocus(rootHwnd, ensureScroll: false);
                    ApplyFocusStylingLocked(rootHwnd);
                    focusToBringFront = rootHwnd;
                    hoverOnly = true;
                    break;
                case InputCommandKind.ScrollStripPixels:
                    _workspace.ScrollStripByPixels(cmd.DoubleX);
                    break;
                case InputCommandKind.PanCanvas:
                    _workspace.PanCanvas(cmd.DoubleX, cmd.DoubleY);
                    break;
                case InputCommandKind.FocusDirection:
                    focusToBringFront = _workspace.FocusDirection(cmd.Direction);
                    break;
                case InputCommandKind.MoveWindowDirection:
                    _workspace.MoveWindowDirection(cmd.Direction);
                    break;
                case InputCommandKind.ConsumeOrExpelRight:
                    _workspace.ConsumeOrExpelRight();
                    break;
                case InputCommandKind.CycleColumnWidth:
                    _workspace.CycleColumnWidth();
                    break;
                case InputCommandKind.CenterColumn:
                    _workspace.CenterFocusedColumn();
                    break;
                case InputCommandKind.ToggleFloating:
                    _workspace.ToggleFloating();
                    break;
                case InputCommandKind.ToggleFullscreen:
                    _workspace.ToggleFullscreen();
                    break;
                case InputCommandKind.TogglePin:
                    _workspace.TogglePin();
                    break;
                case InputCommandKind.CycleLayout:
                    _workspace.CycleLayoutMode();
                    break;
                case InputCommandKind.SetInfiniteCanvasLayout:
                    _workspace.SetLayoutMode(WorkspaceLayoutKind.InfiniteCanvas2D);
                    break;
                case InputCommandKind.ToggleScratchpad:
                    _workspace.ToggleScratchpad();
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    immediate = true;
                    break;
                case InputCommandKind.MoveToScratchpad:
                    _workspace.MoveFocusedToScratchpad();
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    break;
                case InputCommandKind.DragBegin:
                    BeginDragLocked((int)cmd.DoubleX, (int)cmd.DoubleY);
                    break;
                case InputCommandKind.DragDelta:
                    ApplyDragDeltaLocked((int)cmd.DoubleX, (int)cmd.DoubleY, cmd.DragMode);
                    immediate = true;
                    break;
                case InputCommandKind.DragEnd:
                    _dragHwnd = 0;
                    break;
            }

            if (focusToBringFront is nint fCheck && fCheck != 0)
            {
                focusIsFloating = _workspace.FindWindow(fCheck)?.Mode is WindowMode.Floating or WindowMode.Scratchpad;
            }
            if (!hoverOnly)
            {
                ScheduleLayoutSyncLocked(immediate);
            }
        }

        if (focusToBringFront is nint fh && fh != 0)
        {
            WindowPositioner.BringWindowToFront(fh, focusIsFloating);
        }

        StateChanged?.Invoke();
    }

    private void BeginDragLocked(int cursorX, int cursorY)
    {
        _dragAccumX = 0;
        _dragAccumY = 0;
        _dragHwnd = _workspace.GetFocusedHwnd() ?? 0;

        foreach (var p in _workspace.ComputeTargetPlacements())
        {
            if (p.Kind == PlacementKind.Visible &&
                cursorX >= p.VisibleRect.X && cursorX <= p.VisibleRect.Right &&
                cursorY >= p.VisibleRect.Y && cursorY <= p.VisibleRect.Bottom)
            {
                _dragHwnd = p.Hwnd;
                _dragStartRect = p.VisibleRect;
                _workspace.SetFocus(p.Hwnd);
                break;
            }
        }
    }

    private void ApplyDragDeltaLocked(int dx, int dy, DragMode mode)
    {
        if (mode == DragMode.Pan2D)
        {
            _workspace.PanCanvas(-dx, -dy);
            return;
        }

        if (_dragHwnd == 0 || _workspace.FindWindow(_dragHwnd) is not { } win)
        {
            return;
        }

        if (win.Mode == WindowMode.Floating)
        {
            var r = win.FloatingRect ?? _dragStartRect;
            win.FloatingRect = mode == DragMode.MoveOrSwap
                ? new RectPx(r.X + dx, r.Y + dy, r.Width, r.Height)
                : new RectPx(r.X, r.Y, Math.Max(260, r.Width + dx), Math.Max(180, r.Height + dy));
            return;
        }

        if (_workspace.ActiveWorkspace.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            var wr = win.CanvasWorldRect ?? _dragStartRect;
            win.CanvasWorldRect = mode == DragMode.MoveOrSwap
                ? new RectPx(wr.X + dx, wr.Y + dy, wr.Width, wr.Height)
                : new RectPx(wr.X, wr.Y, Math.Max(300, wr.Width + dx), Math.Max(200, wr.Height + dy));
            return;
        }

        if (mode == DragMode.Resize)
        {
            double deltaFraction = dx / (double)Math.Max(400, _workspace.GetUsableViewport().Width);
            if (_workspace.FindWindow(_dragHwnd) is { } dw &&
                dw.Mode == WindowMode.Tiled &&
                _workspace.ActiveWorkspace.Columns.FirstOrDefault(c => c.WindowHandles.Contains(_dragHwnd)) is { } col)
            {
                _workspace.ResizePairedColumnWidth(_dragHwnd, col.WidthFraction + deltaFraction, draggedLeftEdge: false);
            }
            else
            {
                _workspace.AdjustColumnWidthFraction(_dragHwnd, deltaFraction);
            }
        }
        else if (mode == DragMode.MoveOrSwap)
        {
            _dragAccumX += dx;
            _dragAccumY += dy;
            if (_dragAccumX > 220)
            {
                _dragAccumX = 0;
                _workspace.MoveWindowDirection(Direction.Right);
            }
            else if (_dragAccumX < -220)
            {
                _dragAccumX = 0;
                _workspace.MoveWindowDirection(Direction.Left);
            }
            if (_dragAccumY > 140)
            {
                _dragAccumY = 0;
                _workspace.MoveWindowDirection(Direction.Down);
            }
            else if (_dragAccumY < -140)
            {
                _dragAccumY = 0;
                _workspace.MoveWindowDirection(Direction.Up);
            }
        }
    }

    private void ScheduleLayoutSyncLocked(bool immediate)
    {
        var active = _workspace.ActiveWorkspace;
        bool instant = immediate || Config.AnimationMode == AnimationMode.Instant;
        _animator.SetScrollTarget(active.Id, active.TargetScrollX, active.TargetScrollY, instant);
        _layoutDirty = true;

        if (instant)
        {
            ApplyAnimatedStepLocked(0.0, forceImmediate: true);
        }
        else
        {
            _wakeFrameLoop.Set();
        }
    }

    private void FrameLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastSec = sw.Elapsed.TotalSeconds;

        while (_running)
        {
            bool shouldTick;
            lock (_sync)
            {
                shouldTick = _layoutDirty || _animator.IsAnimating;
            }

            if (!shouldTick)
            {
                _wakeFrameLoop.WaitOne(250);
                lastSec = sw.Elapsed.TotalSeconds;
                continue;
            }

            DwmApi.DwmFlush();
            double now = sw.Elapsed.TotalSeconds;
            double dt = Math.Clamp(now - lastSec, 0.001, 0.05);
            lastSec = now;

            lock (_sync)
            {
                ApplyAnimatedStepLocked(dt, forceImmediate: false);
            }
        }
    }

    private void ApplyAnimatedStepLocked(double dt, bool forceImmediate)
    {
        _layoutDirty = false;
        var active = _workspace.ActiveWorkspace;
        bool instant = forceImmediate || Config.AnimationMode == AnimationMode.Instant;
        bool isScrolling = Math.Abs(active.ScrollX - active.TargetScrollX) > 0.5 ||
                           Math.Abs(active.ScrollY - active.TargetScrollY) > 0.5;

        var viewport = _workspace.GetUsableViewport();
        var targets = ComputeLiveFramePlacementsLocked(active, viewport, useTargetScroll: false);
        foreach (var cmd in targets)
        {
            bool snapWindow = instant || isScrolling || cmd.Kind == PlacementKind.ParkedOffScreen;
            _animator.SetWindowTarget(cmd.Hwnd, cmd.VisibleRect, snapWindow);
        }

        _animator.Step(dt, instant ? AnimationMode.Instant : Config.AnimationMode, Config.SpringStiffness, Config.SpringDamping, Config.ScrollSpringStiffness, Config.ScrollSpringDamping);

        var (animX, animY) = _animator.GetScroll(active.Id);
        active.ScrollX = animX;
        active.ScrollY = animY;

        var frameCommands = ComputeLiveFramePlacementsLocked(active, viewport, useTargetScroll: false);
        var finalCommands = new List<WindowPlacementCommand>(frameCommands.Count);
        foreach (var cmd in frameCommands)
        {
            var animRect = (!instant && !isScrolling && cmd.Kind != PlacementKind.ParkedOffScreen && _animator.GetWindowCurrentRect(cmd.Hwnd) is { } r)
                ? r
                : cmd.VisibleRect;
            finalCommands.Add(cmd with { VisibleRect = animRect });
        }

        var applyResult = _positioner.ApplyPlacements(finalCommands, skipHwnd: _nativeResizeHwnd);
        _rescueGuard.RecordTrackedHwnds(finalCommands.Select(c => c.Hwnd));

        foreach (var (hwnd, insets) in applyResult.UpdatedInsets)
        {
            if (_workspace.FindWindow(hwnd) is { } w)
            {
                w.FrameInsets = insets;
            }
        }

        bool reLayoutNeeded = false;
        foreach (nint deniedHwnd in applyResult.AccessDeniedHwnds)
        {
            _uipiIgnoredHwnds.Add(deniedHwnd);
            if (_workspace.RemoveWindow(deniedHwnd))
            {
                _animator.RemoveWindow(deniedHwnd);
                reLayoutNeeded = true;
            }
        }

        foreach (nint fixedHwnd in applyResult.UnresizableHwnds)
        {
            if (_workspace.ConvertToFloating(fixedHwnd))
            {
                reLayoutNeeded = true;
            }
        }

        if (reLayoutNeeded)
        {
            _layoutDirty = true;
            _wakeFrameLoop.Set();
        }

        ApplyFocusStylingLocked(_workspace.GetFocusedHwnd());
    }

    private IReadOnlyList<WindowPlacementCommand> ComputeLiveFramePlacementsLocked(
        WorkspaceState active,
        RectPx viewport,
        bool useTargetScroll)
    {
        double savedX = active.ScrollX;
        double savedY = active.ScrollY;
        if (useTargetScroll)
        {
            active.ScrollX = active.TargetScrollX;
            active.ScrollY = active.TargetScrollY;
        }

        var list = new List<WindowPlacementCommand>();
        foreach (var ws in _workspace.AllWorkspaces)
        {
            if (ws.Id == active.Id)
            {
                var tiled = ws.LayoutKind switch
                {
                    WorkspaceLayoutKind.InfiniteCanvas2D => InfiniteCanvasLayoutEngine.ComputePlacements(ws, viewport, _workspace.MonitorBounds, Config),
                    WorkspaceLayoutKind.Grid2x2 => Grid2x2LayoutEngine.ComputePlacements(ws, viewport, _workspace.MonitorBounds, Config),
                    WorkspaceLayoutKind.Dwindle => DwindleLayoutEngine.ComputeDwindlePlacements(ws, viewport, Config),
                    WorkspaceLayoutKind.Monocle => DwindleLayoutEngine.ComputeMonoclePlacements(ws, viewport),
                    _ => ScrollStripLayoutEngine.ComputePlacements(ws, viewport, _workspace.MonitorBounds, Config)
                };
                foreach (var p in tiled)
                {
                    if (p.Kind != PlacementKind.ParkedOffScreen && ws.Windows.TryGetValue(p.Hwnd, out var tw))
                    {
                        tw.LastVisibleRect = p.VisibleRect;
                    }
                }
                list.AddRange(tiled);

                foreach (var win in ws.Windows.Values)
                {
                    if (win.Mode == WindowMode.Fullscreen)
                    {
                        list.Add(new WindowPlacementCommand(win.Hwnd, _workspace.MonitorBounds, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd, WindowMode.Fullscreen));
                    }
                    else if (win.Mode == WindowMode.Floating)
                    {
                        var r = win.FloatingRect ?? new RectPx(viewport.X + 120, viewport.Y + 80, viewport.Width / 2, viewport.Height - 160);
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd, WindowMode.Floating));
                    }
                }
            }
            else
            {
                foreach (var win in ws.Windows.Values)
                {
                    if (win.IsPinned)
                    {
                        var r = win.FloatingRect ?? win.LastVisibleRect ?? new RectPx(viewport.X + 80, viewport.Y + 80, 640, 480);
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, active.FocusedHwnd == win.Hwnd, WindowMode.Floating));
                    }
                    else
                    {
                        var park = ViewportCalculator.ComputeParkRect(_workspace.WorkArea, _workspace.MonitorBounds, win.LastVisibleRect ?? win.FloatingRect);
                        list.Add(new WindowPlacementCommand(win.Hwnd, park, win.FrameInsets, PlacementKind.ParkedOffScreen, false, win.Mode));
                    }
                }
            }
        }

        foreach (var sp in _workspace.ScratchpadWindows.Values)
        {
            if (_workspace.IsScratchpadOpen)
            {
                var r = sp.FloatingRect ?? new RectPx(viewport.X + viewport.Width / 6, viewport.Y + viewport.Height / 6, viewport.Width * 2 / 3, viewport.Height * 2 / 3);
                list.Add(new WindowPlacementCommand(sp.Hwnd, r, sp.FrameInsets, PlacementKind.Visible, _workspace.FocusedScratchpadHwnd == sp.Hwnd, WindowMode.Scratchpad));
            }
            else
            {
                var park = ViewportCalculator.ComputeParkRect(_workspace.WorkArea, _workspace.MonitorBounds, sp.LastVisibleRect ?? sp.FloatingRect);
                list.Add(new WindowPlacementCommand(sp.Hwnd, park, sp.FrameInsets, PlacementKind.ParkedOffScreen, false, WindowMode.Scratchpad));
            }
        }

        active.ScrollX = savedX;
        active.ScrollY = savedY;
        return list;
    }

    private void ApplyFocusStylingLocked(nint? focusedHwnd)
    {
        if (_lastStyledFocusHwnd is nint prev && prev != 0 && prev != focusedHwnd)
        {
            DwmFluentStyler.ResetWindowBorderColor(prev);
        }

        if (focusedHwnd is nint curr && curr != 0)
        {
            uint colorRef = Config.EnableActiveWindowBorder
                ? _theme.FocusBorderColorRef
                : Win32Constants.DWMWA_COLOR_DEFAULT;
            DwmFluentStyler.SetWindowBorderColor(curr, colorRef);
        }
        _lastStyledFocusHwnd = focusedHwnd;
    }

    private void EnsureIconCached(nint hwnd)
    {
        if (!_iconCache.ContainsKey(hwnd))
        {
            _iconCache[hwnd] = WindowScanner.TryExtractWindowIcon(hwnd);
        }
    }

    private void OnConfigChanged(HuperConfig cfg)
    {
        lock (_sync)
        {
            _workspace.UpdateConfig(cfg);
            _workspace.ApplyFloatingAppsPolicy(cfg.FloatingApps, cfg.WindowRules);
            _theme = DwmFluentStyler.ReadSystemTheme(cfg.UseSystemAccentColor, cfg.CustomAccentHex);
            ScheduleLayoutSyncLocked(immediate: false);
        }
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        _running = false;
        _reconcileTimer?.Dispose();
        _wakeFrameLoop.Set();
        _frameThread?.Join(1000);
        _configService.ConfigChanged -= OnConfigChanged;
        _inputService?.Dispose();
        _winEvents?.Dispose();
        _ipcServer?.Dispose();

        var mon = DisplayMonitorService.GetPrimaryMonitor();
        _rescueGuard.RestoreAllTrackedWindows(mon.WorkArea, mon.Bounds);
        _wakeFrameLoop.Dispose();
    }
}
