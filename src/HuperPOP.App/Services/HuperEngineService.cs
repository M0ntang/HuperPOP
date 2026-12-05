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
    private uint _lastAppliedBorderColorRef;
    private nint _dragHwnd;
    private RectPx _dragStartRect;
    private int _dragAccumX;
    private int _dragAccumY;
    private nint _nativeResizeHwnd;
    private RectPx _nativeResizeStartRect;
    private int _nativeResizeLastWidth;
    private bool _nativeMoveWasResize;
    private long _lastLiveSwapTickMs;
    private readonly Dictionary<nint, long> _lastMaxToggleTickMs = [];
    private readonly Dictionary<nint, long> _lastSelfCorrectTickMs = [];
    private readonly HashSet<nint> _minClampedHwnds = [];
    private nint _lastProgrammaticFocusHwnd;
    private long _lastProgrammaticFocusTickMs;
    private long _lastWheelScrollTickMs;
    private long _lastScrollEndTickMs;
    private long _suppressHoverUntilTickMs;
    private volatile bool _pendingSoftMagnetSnap;
    private volatile bool _magnetPullActive;
    private volatile bool _pendingScrollSettleVerify;
    private volatile bool _applyingNativeNeighborResize;
    private Func<bool>? _isOverlayVisible;
    private FluentThemeColors _theme;
    private string? _conflictingWm;

    public event Action? StateChanged;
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

        _ipcServer = new NamedPipeIpcServer(_options.PipeName, HandleIpcAsync);
        _ipcServer.Start();

        _winEvents = new WinEventTracker(OnWindowLifecycleEvent);
        _winEvents.Start();

        if (!_options.NoGlobalHooks)
        {
            _inputService = new LowLevelInputService(OnInputCommand, () => Config.WheelScrollStepPx);
            _inputService.Start();
        }

        _frameThread = new Thread(FrameLoop)
        {
            IsBackground = true,
            Name = "HuperPOP.FrameLoop",
            Priority = ThreadPriority.AboveNormal
        };
        _frameThread.Start();

        ScanAndAdoptInitialWindows();

        if (string.IsNullOrWhiteSpace(_options.SandboxPrefix))
        {
            _ = Task.Run(DisableWindowsEdgeSnap);
        }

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
            _lastProgrammaticFocusHwnd = hwnd;
            _lastProgrammaticFocusTickMs = Environment.TickCount64;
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

            // Purge windows that became invalid, minimized (preserving slot snapshot), or externally hidden/cloaked
            var toMinimize = new List<nint>();
            var toRemove = new List<nint>();
            foreach (var ws in _workspace.AllWorkspaces)
            {
                foreach (var hwnd in ws.Windows.Keys)
                {
                    bool hiddenByWm = _positioner.WasRecentlyVisibilityChangedByWm(hwnd);
                    if (!User32.IsWindow(hwnd))
                    {
                        toRemove.Add(hwnd);
                    }
                    else if (User32.IsIconic(hwnd))
                    {
                        toMinimize.Add(hwnd);
                    }
                    else if (!hiddenByWm && !User32.IsWindowVisible(hwnd))
                    {
                        toRemove.Add(hwnd);
                    }
                    else if (!hiddenByWm &&
                             DwmApi.DwmGetWindowAttribute(hwnd, Win32Constants.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
                             cloaked != 0)
                    {
                        toRemove.Add(hwnd);
                    }
                }
            }
            foreach (nint h in toMinimize)
            {
                if (_workspace.MinimizeWindow(h))
                {
                    _animator.RemoveWindow(h);
                    _positioner.InvalidateRectCache(h);
                    _lastSelfCorrectTickMs.Remove(h);
                    changed = true;
                }
            }
            foreach (nint h in toRemove)
            {
                if (_workspace.RemoveWindow(h))
                {
                    _animator.RemoveWindow(h);
                    _positioner.InvalidateCache(h);
                    _iconCache.Remove(h);
                    _lastSelfCorrectTickMs.Remove(h);
                    _minClampedHwnds.Remove(h);
                    changed = true;
                }
            }
            _workspace.PruneMinimizedSnapshots(User32.IsWindow);

            // Re-sync DWM extended frame insets on settled active windows so delayed Electron/Win32 shadows stay flush
            if (!_animator.IsAnimating && !_layoutDirty && _nativeResizeHwnd == 0)
            {
                foreach (var win in _workspace.ActiveWorkspace.Windows.Values)
                {
                    if (win.Mode != WindowMode.Fullscreen &&
                        User32.IsWindowVisible(win.Hwnd) &&
                        !User32.IsIconic(win.Hwnd) &&
                        !User32.IsZoomed(win.Hwnd))
                    {
                        var fresh = WindowPositioner.QueryExtendedFrameDelta(win.Hwnd);
                        if (fresh != win.FrameInsets)
                        {
                            win.FrameInsets = fresh;
                            _positioner.InvalidateRectCache(win.Hwnd);
                            changed = true;
                        }
                    }
                }
            }

            // Adopt any newly eligible windows that appeared without a hook trigger
            if (ScanAndAdoptInitialWindowsLocked(setInitialFocus: false) > 0)
            {
                changed = true;
            }

            EnsureFloatingWindowsTopMostLocked();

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
            ScanAndAdoptInitialWindowsLocked(setInitialFocus: true);
            ApplyAnimatedStepLocked(0.0, forceImmediate: true);
        }
    }

    private int ScanAndAdoptInitialWindowsLocked(bool setInitialFocus = false)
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

        if (setInitialFocus)
        {
            nint fg = User32.GetForegroundWindow();
            if (fg != 0 && _workspace.ContainsWindow(fg))
            {
                _workspace.SetFocus(fg);
            }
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
                    if (_positioner.IsHiddenByWm(ev.Hwnd) &&
                        _workspace.ContainsWindow(ev.Hwnd) &&
                        User32.IsWindowVisible(ev.Hwnd))
                    {
                        _positioner.MarkUnhidden(ev.Hwnd);
                        _workspace.SetFocus(ev.Hwnd, ensureScroll: true);
                        ScheduleLayoutSyncLocked(immediate: true);
                        changed = true;
                    }
                    else if (TryAdoptWindowLocked(ev.Hwnd))
                    {
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.Hidden:
                    if (_positioner.WasRecentlyVisibilityChangedByWm(ev.Hwnd) || User32.IsWindowVisible(ev.Hwnd))
                    {
                        break;
                    }
                    goto case WindowLifecycleEventKind.Destroyed;

                case WindowLifecycleEventKind.Minimized:
                    if (_workspace.MinimizeWindow(ev.Hwnd))
                    {
                        _animator.RemoveWindow(ev.Hwnd);
                        _positioner.InvalidateRectCache(ev.Hwnd);
                        _lastSelfCorrectTickMs.Remove(ev.Hwnd);
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.Destroyed:
                    if (_workspace.RemoveWindow(ev.Hwnd))
                    {
                        _animator.RemoveWindow(ev.Hwnd);
                        _positioner.InvalidateCache(ev.Hwnd);
                        _iconCache.Remove(ev.Hwnd);
                        _lastSelfCorrectTickMs.Remove(ev.Hwnd);
                        _minClampedHwnds.Remove(ev.Hwnd);
                        ScheduleLayoutSyncLocked(immediate: false);
                        changed = true;
                    }
                    break;

                case WindowLifecycleEventKind.ForegroundChanged:
                    if (ev.Hwnd != _lastProgrammaticFocusHwnd &&
                        Environment.TickCount64 - _lastProgrammaticFocusTickMs < 200)
                    {
                        break;
                    }
                    if (_workspace.ContainsWindow(ev.Hwnd))
                    {
                        bool hiddenOrInactiveWs = _positioner.IsHiddenByWm(ev.Hwnd) ||
                                                  !_workspace.ActiveWorkspace.Windows.ContainsKey(ev.Hwnd);
                        bool wasHoverOrSelfFocus = ev.Hwnd == _lastProgrammaticFocusHwnd &&
                                                   Environment.TickCount64 - _lastProgrammaticFocusTickMs < 250;
                        double prevScrollX = _workspace.ActiveWorkspace.TargetScrollX;
                        _workspace.SetFocus(ev.Hwnd, ensureScroll: hiddenOrInactiveWs || !wasHoverOrSelfFocus);
                        ApplyFocusStylingLocked(_workspace.GetFocusedHwnd());
                        EnsureFloatingWindowsTopMostLocked();
                        if (hiddenOrInactiveWs || Math.Abs(_workspace.ActiveWorkspace.TargetScrollX - prevScrollX) > 0.5)
                        {
                            ScheduleLayoutSyncLocked(immediate: hiddenOrInactiveWs);
                        }
                        changed = true;
                    }
                    else if (TryAdoptWindowLocked(ev.Hwnd))
                    {
                        _workspace.SetFocus(ev.Hwnd);
                        EnsureFloatingWindowsTopMostLocked();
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
                        _nativeMoveWasResize = false;
                        _lastLiveSwapTickMs = 0;
                    }
                    break;

                case WindowLifecycleEventKind.LocationChanged:
                    if (_nativeResizeHwnd != ev.Hwnd &&
                        _dragHwnd != ev.Hwnd &&
                        !_applyingNativeNeighborResize &&
                        _workspace.FindWindow(ev.Hwnd) is { Mode: WindowMode.Tiled or WindowMode.Floating } &&
                        User32.IsZoomed(ev.Hwnd))
                    {
                        if (TryHandleZoomedMaximizeLocked(ev.Hwnd))
                        {
                            changed = true;
                        }
                    }
                    else if (_nativeResizeHwnd != ev.Hwnd &&
                             _dragHwnd != ev.Hwnd &&
                             !_applyingNativeNeighborResize &&
                             !_animator.IsAnimating &&
                             !_layoutDirty &&
                             !_positioner.WasRecentlyVisibilityChangedByWm(ev.Hwnd) &&
                             _workspace.FindWindow(ev.Hwnd) is { Mode: WindowMode.Tiled or WindowMode.Fullscreen, LastVisibleRect: { } expectedRect } &&
                             WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } actualBounds &&
                             (Math.Abs(actualBounds.X - expectedRect.X) >= 3 ||
                              Math.Abs(actualBounds.Y - expectedRect.Y) >= 3 ||
                              Math.Abs(actualBounds.Width - expectedRect.Width) >= 3 ||
                              Math.Abs(actualBounds.Height - expectedRect.Height) >= 3))
                    {
                        long nowTick = Environment.TickCount64;
                        if (!_lastSelfCorrectTickMs.TryGetValue(ev.Hwnd, out long lastFix) || nowTick - lastFix >= 180)
                        {
                            _lastSelfCorrectTickMs[ev.Hwnd] = nowTick;
                            _positioner.InvalidateRectCache(ev.Hwnd);
                            ScheduleLayoutSyncLocked(immediate: true);
                        }
                    }
                    else if (!_applyingNativeNeighborResize &&
                             _nativeResizeHwnd == ev.Hwnd &&
                             _workspace.FindWindow(ev.Hwnd) is { Mode: WindowMode.Tiled } &&
                             WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } curBounds)
                    {
                        if (Math.Abs(curBounds.Width - _nativeResizeLastWidth) >= 2)
                        {
                            _nativeMoveWasResize = true;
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
                                _positioner.ApplyPlacements(targets, skipHwnd: ev.Hwnd, isScrolling: true);
                            }
                            finally
                            {
                                _applyingNativeNeighborResize = false;
                            }
                        }
                        else if (!_nativeMoveWasResize &&
                                 (Math.Abs(curBounds.X - _nativeResizeStartRect.X) >= 16 ||
                                  Math.Abs(curBounds.Y - _nativeResizeStartRect.Y) >= 16) &&
                                 Environment.TickCount64 - _lastLiveSwapTickMs >= 220 &&
                                 User32.GetCursorPos(out POINT cursorPt))
                        {
                            var candidates = ComputeLiveFramePlacementsLocked(
                                _workspace.ActiveWorkspace,
                                _workspace.GetUsableViewport(),
                                useTargetScroll: true);
                            foreach (var other in candidates)
                            {
                                if (other.Hwnd == ev.Hwnd || other.Mode != WindowMode.Tiled || other.Kind != PlacementKind.Visible)
                                {
                                    continue;
                                }

                                int insetX = Math.Min(40, other.VisibleRect.Width / 8);
                                if (cursorPt.X >= other.VisibleRect.X + insetX &&
                                    cursorPt.X <= other.VisibleRect.Right - insetX &&
                                    cursorPt.Y >= other.VisibleRect.Y &&
                                    cursorPt.Y <= other.VisibleRect.Bottom)
                                {
                                    if (_workspace.SwapWindows(ev.Hwnd, other.Hwnd))
                                    {
                                        _lastLiveSwapTickMs = Environment.TickCount64;
                                        _nativeResizeStartRect = other.VisibleRect;
                                        var swappedTargets = _workspace.ComputeTargetPlacements()
                                            .Where(c => c.Kind == PlacementKind.Visible && c.Hwnd != ev.Hwnd)
                                            .ToList();
                                        _applyingNativeNeighborResize = true;
                                        try
                                        {
                                            _positioner.ApplyPlacements(swappedTargets, skipHwnd: ev.Hwnd);
                                        }
                                        finally
                                        {
                                            _applyingNativeNeighborResize = false;
                                        }
                                        _layoutDirty = true;
                                        _wakeFrameLoop.Set();
                                        changed = true;
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    break;

                case WindowLifecycleEventKind.MoveSizeEnded:
                    if (_nativeResizeHwnd == ev.Hwnd)
                    {
                        bool wasResize = _nativeMoveWasResize;
                        _nativeResizeHwnd = 0;
                        _nativeMoveWasResize = false;
                        ScheduleLayoutSyncLocked(immediate: wasResize);
                        changed = true;
                    }
                    else if (_workspace.FindWindow(ev.Hwnd) is { } moved && moved.Mode == WindowMode.Floating)
                    {
                        if (WindowPositioner.QueryVisibleBounds(ev.Hwnd) is { } r)
                        {
                            var vp = _workspace.GetUsableViewport();
                            if (moved.IsFloatingMaximized &&
                                (Math.Abs(r.X - vp.X) > 12 || Math.Abs(r.Y - vp.Y) > 12 ||
                                 Math.Abs(r.Width - vp.Width) > 20 || Math.Abs(r.Height - vp.Height) > 20))
                            {
                                _workspace.RestoreFloatingFromMaximize(ev.Hwnd, r);
                                ScheduleLayoutSyncLocked(immediate: false);
                            }
                            else
                            {
                                _workspace.UpdateFloatingRect(ev.Hwnd, r);
                            }
                            EnsureFloatingWindowsTopMostLocked();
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

        nint? focusToBringFront = null;
        bool focusIsFloating = false;
        bool hoverOnly = false;
        bool immediate = false;
        bool activateShellIfEmpty = false;

        lock (_sync)
        {
            switch (cmd.Kind)
            {
                case InputCommandKind.SwitchWorkspace:
                    _workspace.SwitchWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    activateShellIfEmpty = focusToBringFront is null or 0;
                    immediate = true;
                    break;
                case InputCommandKind.MoveToWorkspace:
                    _workspace.MoveFocusedToWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    activateShellIfEmpty = focusToBringFront is null or 0;
                    immediate = true;
                    break;
                case InputCommandKind.WorkspaceHistoryBack:
                    if (_workspace.SwitchWorkspaceHistoryBack())
                    {
                        focusToBringFront = _workspace.GetFocusedHwnd();
                        activateShellIfEmpty = focusToBringFront is null or 0;
                        immediate = true;
                    }
                    break;
                case InputCommandKind.WorkspaceHistoryForward:
                    if (_workspace.SwitchWorkspaceHistoryForward())
                    {
                        focusToBringFront = _workspace.GetFocusedHwnd();
                        activateShellIfEmpty = focusToBringFront is null or 0;
                        immediate = true;
                    }
                    break;
                case InputCommandKind.SetColumnPreset:
                    _workspace.ApplyColumnPreset(cmd.IntArg);
                    immediate = true;
                    break;
                case InputCommandKind.HoverPoint:
                    if (!Config.EnableFocusFollowsMouse ||
                        Environment.TickCount64 < _suppressHoverUntilTickMs ||
                        _nativeResizeHwnd != 0 ||
                        _dragHwnd != 0 ||
                        _animator.IsAnimating ||
                        _layoutDirty ||
                        _isOverlayVisible?.Invoke() == true)
                    {
                        return;
                    }
                    nint fg = User32.GetForegroundWindow();
                    if (fg != 0)
                    {
                        nint fgRoot = User32.GetAncestor(fg, Win32Constants.GA_ROOT);
                        if (fgRoot == 0) fgRoot = fg;
                        if (!_workspace.ContainsWindow(fgRoot))
                        {
                            string fgClass = WindowScanner.GetWindowClassName(fgRoot);
                            if (fgClass is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"))
                            {
                                return;
                            }
                        }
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
                    _lastWheelScrollTickMs = Environment.TickCount64;
                    _magnetPullActive = false;
                    _pendingSoftMagnetSnap = true;
                    break;
                case InputCommandKind.ScrollStripSnap:
                    _pendingSoftMagnetSnap = false;
                    _magnetPullActive = false;
                    _workspace.ScrollStripStepSnap(cmd.IntArg);
                    break;
                case InputCommandKind.PanCanvas:
                    _workspace.PanCanvas(cmd.DoubleX, cmd.DoubleY);
                    break;
                case InputCommandKind.FocusDirection:
                    if (ResolveActiveManagedHwndLocked() is nint focusActive &&
                        _workspace.ActiveWorkspace.Windows.ContainsKey(focusActive) &&
                        _workspace.GetFocusedHwnd() != focusActive)
                    {
                        _workspace.SetFocus(focusActive, ensureScroll: false);
                    }
                    focusToBringFront = _workspace.FocusDirection(cmd.Direction);
                    if (focusToBringFront is nint nf && nf != 0)
                    {
                        ApplyFocusStylingLocked(nf);
                        _suppressHoverUntilTickMs = Environment.TickCount64 + 260;
                    }
                    break;
                case InputCommandKind.MoveWindowDirection:
                    if (ResolveActiveManagedHwndLocked() is nint moveActive &&
                        _workspace.ActiveWorkspace.Windows.TryGetValue(moveActive, out var moveWin) &&
                        moveWin.Mode == WindowMode.Tiled &&
                        _workspace.GetFocusedHwnd() != moveActive)
                    {
                        _workspace.SetFocus(moveActive, ensureScroll: false);
                    }
                    if (_workspace.MoveWindowDirection(cmd.Direction) &&
                        _workspace.GetFocusedHwnd() is nint mf &&
                        mf != 0)
                    {
                        focusToBringFront = mf;
                        ApplyFocusStylingLocked(mf);
                        _suppressHoverUntilTickMs = Environment.TickCount64 + 280;
                    }
                    break;
                case InputCommandKind.ConsumeOrExpelRight:
                    _workspace.ConsumeOrExpelRight();
                    break;
                case InputCommandKind.CycleColumnWidth:
                    _workspace.CycleColumnWidth();
                    break;
                case InputCommandKind.ToggleMaximizeColumn:
                    nint? maxTarget = ResolveActiveManagedHwndLocked();
                    if (maxTarget is nint mt)
                    {
                        _workspace.ToggleMaximizeWindow(mt);
                        if (User32.IsZoomed(mt))
                        {
                            var cmdTarget = _workspace.ComputeTargetPlacements().FirstOrDefault(c => c.Hwnd == mt);
                            if (cmdTarget is not null)
                            {
                                _positioner.RestoreFromZoomedAtRect(mt, cmdTarget.SetWindowPosRect);
                            }
                        }
                    }
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    break;
                case InputCommandKind.CenterColumn:
                    _workspace.CenterFocusedColumn();
                    break;
                case InputCommandKind.ToggleFloating:
                    nint? floatTarget = ResolveActiveManagedHwndLocked();
                    _workspace.ToggleFloating(floatTarget);
                    focusToBringFront = floatTarget ?? _workspace.GetFocusedHwnd();
                    immediate = true;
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
                _lastProgrammaticFocusHwnd = fCheck;
                _lastProgrammaticFocusTickMs = Environment.TickCount64;
            }
            if (!hoverOnly)
            {
                ScheduleLayoutSyncLocked(immediate);
            }
        }

        if (focusToBringFront is nint fh && fh != 0)
        {
            WindowPositioner.BringWindowToFront(fh, focusIsFloating);
            EnsureFloatingWindowsTopMostPublic();
        }
        else if (activateShellIfEmpty)
        {
            nint shell = User32.GetShellWindow();
            if (shell != 0)
            {
                User32.SetForegroundWindow(shell);
            }
        }

        if (cmd.Kind != InputCommandKind.ScrollStripPixels || _isOverlayVisible?.Invoke() == true)
        {
            StateChanged?.Invoke();
        }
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
                if (_pendingSoftMagnetSnap &&
                    !_layoutDirty &&
                    Environment.TickCount64 - _lastWheelScrollTickMs >= Config.ScrollMagnetDelayMs)
                {
                    var active = _workspace.ActiveWorkspace;
                    double remaining = Math.Abs(active.ScrollX - active.TargetScrollX);
                    if (!_animator.IsAnimating || remaining <= 14.0)
                    {
                        _pendingSoftMagnetSnap = false;
                        int magnetPx = Config.ScrollMagnetThresholdPx;
                        if (magnetPx > 0 && _workspace.TrySoftMagneticSnap(magnetPx))
                        {
                            _magnetPullActive = true;
                            _animator.SetScrollTarget(active.Id, active.TargetScrollX, active.TargetScrollY, Config.AnimationMode == AnimationMode.Instant);
                            _layoutDirty = true;
                        }
                    }
                }
                if (_pendingScrollSettleVerify &&
                    !_animator.IsAnimating &&
                    !_layoutDirty &&
                    Environment.TickCount64 - _lastScrollEndTickMs >= 40)
                {
                    _pendingScrollSettleVerify = false;
                    ApplyAnimatedStepLocked(0.0, forceImmediate: true);
                }
                shouldTick = _layoutDirty || _animator.IsAnimating;
            }

            if (!shouldTick)
            {
                _wakeFrameLoop.WaitOne((_pendingSoftMagnetSnap || _pendingScrollSettleVerify) ? 25 : 250);
                lastSec = sw.Elapsed.TotalSeconds;
                continue;
            }

            if (DwmApi.DwmFlush() != 0)
            {
                Thread.Sleep(8);
            }
            double now = sw.Elapsed.TotalSeconds;
            double dt = Math.Clamp(now - lastSec, 0.001, 0.20);
            lastSec = now;

            lock (_sync)
            {
                ApplyAnimatedStepLocked(dt, forceImmediate: false);
            }
        }
    }

    private int ComputeClampedScrollOffset(WorkspaceState active, RectPx viewport, double scrollX)
    {
        if (active.LayoutKind == WorkspaceLayoutKind.ScrollStrip)
        {
            int max = (int)Math.Max(0, ScrollStripLayoutEngine.ComputeMaxScrollX(active, viewport, Config));
            return Math.Clamp((int)Math.Round(scrollX), 0, max);
        }
        if (active.LayoutKind == WorkspaceLayoutKind.Grid2x2)
        {
            int max = (int)Math.Max(0, Grid2x2LayoutEngine.ComputeMaxScrollX(active, viewport, Config));
            return Math.Clamp((int)Math.Round(scrollX), 0, max);
        }
        if (active.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            return (int)Math.Round(scrollX);
        }
        return 0;
    }

    private void ApplyAnimatedStepLocked(double dt, bool forceImmediate)
    {
        _layoutDirty = false;
        var active = _workspace.ActiveWorkspace;
        bool instant = forceImmediate || Config.AnimationMode == AnimationMode.Instant;
        double preScrollX = active.ScrollX;
        double preScrollY = active.ScrollY;

        var viewport = _workspace.GetUsableViewport();
        int preOffsetX = ComputeClampedScrollOffset(active, viewport, preScrollX);
        int preOffsetY = active.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D ? (int)Math.Round(preScrollY) : 0;

        var targets = ComputeLiveFramePlacementsLocked(active, viewport, useTargetScroll: false);
        foreach (var cmd in targets)
        {
            if (cmd.Kind == PlacementKind.ParkedOffScreen)
            {
                // Keep offscreen-parked windows outside _animator so re-entering the strip starts cleanly at the screen edge.
                _animator.RemoveWindow(cmd.Hwnd);
            }
            else
            {
                _animator.SetWindowTarget(
                    cmd.Hwnd,
                    cmd.VisibleRect,
                    immediate: instant,
                    snapSizeOnly: !instant && _positioner.IsKnownSlowResizer(cmd.Hwnd));
            }
        }

        double scrK = _magnetPullActive
            ? Math.Clamp(Config.ScrollMagnetStiffness, 120.0, 1200.0)
            : Config.ScrollSpringStiffness;
        double scrC = _magnetPullActive
            ? 2.0 * Math.Sqrt(scrK)
            : Config.ScrollSpringDamping;
        _animator.Step(dt, instant ? AnimationMode.Instant : Config.AnimationMode, Config.SpringStiffness, Config.SpringDamping, scrK, scrC);

        var (animX, animY) = _animator.GetScroll(active.Id);
        active.ScrollX = animX;
        active.ScrollY = animY;

        int postOffsetX = ComputeClampedScrollOffset(active, viewport, animX);
        int postOffsetY = active.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D ? (int)Math.Round(animY) : 0;
        int camDx = -(postOffsetX - preOffsetX);
        int camDy = -(postOffsetY - preOffsetY);

        var frameCommands = ComputeLiveFramePlacementsLocked(active, viewport, useTargetScroll: false);
        if (!instant && (camDx != 0 || camDy != 0))
        {
            foreach (var cmd in frameCommands)
            {
                if (cmd.Kind != PlacementKind.ParkedOffScreen &&
                    cmd.Mode == WindowMode.Tiled &&
                    active.LayoutKind is WorkspaceLayoutKind.ScrollStrip or WorkspaceLayoutKind.Grid2x2 or WorkspaceLayoutKind.InfiniteCanvas2D)
                {
                    _animator.ShiftWindowPosition(cmd.Hwnd, camDx, camDy);
                }
            }
        }

        bool scrollWasMoving = Math.Abs(preScrollX - active.TargetScrollX) > 0.25 ||
                               Math.Abs(preScrollY - active.TargetScrollY) > 0.25;
        bool scrollMoving = Math.Abs(active.ScrollX - active.TargetScrollX) > 0.25 ||
                            Math.Abs(active.ScrollY - active.TargetScrollY) > 0.25;
        bool anyAnimating = !instant && (_animator.IsAnimating || scrollMoving);
        if (scrollWasMoving && !scrollMoving && !instant)
        {
            _magnetPullActive = false;
            _lastScrollEndTickMs = Environment.TickCount64;
            _pendingScrollSettleVerify = true;
        }
        else if (!scrollMoving)
        {
            _magnetPullActive = false;
        }

        var finalCommands = new List<WindowPlacementCommand>(frameCommands.Count);
        foreach (var cmd in frameCommands)
        {
            if (cmd.Kind == PlacementKind.ParkedOffScreen)
            {
                _animator.RemoveWindow(cmd.Hwnd);
                finalCommands.Add(cmd);
            }
            else if (!instant && _animator.GetWindowCurrentRect(cmd.Hwnd) is { } animRect)
            {
                finalCommands.Add(cmd with { VisibleRect = animRect });
            }
            else
            {
                finalCommands.Add(cmd);
            }
        }

        var applyResult = _positioner.ApplyPlacements(finalCommands, skipHwnd: _nativeResizeHwnd, isScrolling: !instant && scrollMoving);
        _rescueGuard.RecordTrackedHwnds(finalCommands.Select(c => c.Hwnd));

        bool reLayoutNeeded = false;
        foreach (var (hwnd, insets) in applyResult.UpdatedInsets)
        {
            if (_workspace.FindWindow(hwnd) is { } w)
            {
                w.FrameInsets = insets;
                _positioner.InvalidateRectCache(hwnd);
                reLayoutNeeded = true;
            }
        }

        foreach (var (hwnd, minW) in applyResult.ClampedMinWidths)
        {
            _minClampedHwnds.Add(hwnd);
            if (_workspace.ApplyTiledMinWidth(hwnd, minW, _minClampedHwnds))
            {
                reLayoutNeeded = true;
            }
        }

        foreach (nint deniedHwnd in applyResult.AccessDeniedHwnds)
        {
            _uipiIgnoredHwnds.Add(deniedHwnd);
            if (_workspace.RemoveWindow(deniedHwnd))
            {
                _animator.RemoveWindow(deniedHwnd);
                _minClampedHwnds.Remove(deniedHwnd);
                reLayoutNeeded = true;
            }
        }

        foreach (nint slowHwnd in applyResult.SlowResizeHwnds)
        {
            _animator.SnapWindowSizeToTarget(slowHwnd);
            reLayoutNeeded = true;
        }

        foreach (nint fixedHwnd in applyResult.UnresizableHwnds)
        {
            if (_workspace.ConvertToFloating(fixedHwnd))
            {
                reLayoutNeeded = true;
            }
        }

        foreach (nint zoomedHwnd in applyResult.ZoomedHwnds)
        {
            if (TryHandleZoomedMaximizeLocked(zoomedHwnd))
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
        if (!anyAnimating)
        {
            EnsureFloatingWindowsTopMostLocked();
        }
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
                        var r = win.FloatingRect ?? win.LastVisibleRect ?? new RectPx(viewport.X + 80, viewport.Y + 80, 640, 480);
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, active.FocusedHwnd == win.Hwnd, WindowMode.Floating, win.IsFloatingMaximized));
                    }
                    else
                    {
                        var park = ViewportCalculator.ComputeParkRect(_workspace.WorkArea, _workspace.MonitorBounds, win.LastVisibleRect ?? win.FloatingRect);
                        list.Add(new WindowPlacementCommand(win.Hwnd, park, win.FrameInsets, PlacementKind.ParkedOffScreen, false, win.Mode, HideWhenParked: true));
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
                list.Add(new WindowPlacementCommand(sp.Hwnd, park, sp.FrameInsets, PlacementKind.ParkedOffScreen, false, WindowMode.Scratchpad, HideWhenParked: true));
            }
        }

        active.ScrollX = savedX;
        active.ScrollY = savedY;
        return list;
    }

    private void ApplyFocusStylingLocked(nint? focusedHwnd)
    {
        uint colorRef = Config.EnableActiveWindowBorder
            ? _theme.FocusBorderColorRef
            : Win32Constants.DWMWA_COLOR_DEFAULT;

        if (_lastStyledFocusHwnd == focusedHwnd && _lastAppliedBorderColorRef == colorRef)
        {
            return;
        }

        if (_lastStyledFocusHwnd is nint prev && prev != 0 && prev != focusedHwnd)
        {
            DwmFluentStyler.ResetWindowBorderColor(prev);
        }

        if (focusedHwnd is nint curr && curr != 0)
        {
            DwmFluentStyler.SetWindowBorderColor(curr, colorRef);
        }

        _lastStyledFocusHwnd = focusedHwnd;
        _lastAppliedBorderColorRef = colorRef;
    }

    private static void DisableWindowsEdgeSnap()
    {
        try
        {
            uint flags = Win32Constants.SPIF_UPDATEINIFILE;
            User32.SystemParametersInfoW(Win32Constants.SPI_SETWINARRANGING, 0, 0, flags);
            User32.SystemParametersInfoW(Win32Constants.SPI_SETSNAPSIZING, 0, 0, flags);
        }
        catch
        {
        }
    }

    private nint? ResolveActiveManagedHwndLocked()
    {
        nint fg = User32.GetForegroundWindow();
        if (fg != 0)
        {
            nint root = User32.GetAncestor(fg, Win32Constants.GA_ROOT);
            if (root == 0)
            {
                root = fg;
            }
            if (_workspace.ContainsWindow(root))
            {
                return root;
            }
        }
        return _workspace.GetFocusedHwnd();
    }

    private bool TryHandleZoomedMaximizeLocked(nint hwnd)
    {
        long now = Environment.TickCount64;
        if (_lastMaxToggleTickMs.TryGetValue(hwnd, out long lastTick) && now - lastTick < 300)
        {
            if (User32.IsZoomed(hwnd))
            {
                var curCmd = _workspace.ComputeTargetPlacements().FirstOrDefault(c => c.Hwnd == hwnd);
                if (curCmd is not null)
                {
                    _positioner.RestoreFromZoomedAtRect(hwnd, curCmd.SetWindowPosRect);
                }
                else
                {
                    User32.ShowWindowAsync(hwnd, Win32Constants.SW_SHOWNORMAL);
                }
            }
            return false;
        }

        _lastMaxToggleTickMs[hwnd] = now;
        RectPx? startVis = WindowPositioner.QueryVisibleBounds(hwnd);
        if (startVis is { } sv &&
            sv.Width >= _workspace.WorkArea.Width &&
            sv.Height >= _workspace.WorkArea.Height)
        {
            startVis = _workspace.WorkArea;
        }

        if (_workspace.FindWindow(hwnd) is { Mode: WindowMode.Floating })
        {
            // Pressing Windows Maximize on a floating window converts it into a tiled strip window.
            _workspace.ToggleFloating(hwnd);
        }
        else
        {
            _workspace.ToggleMaximizeWindow(hwnd);
        }

        var targetCmd = _workspace.ComputeTargetPlacements().FirstOrDefault(c => c.Hwnd == hwnd);
        if (targetCmd is not null)
        {
            RectPx anchorVis = startVis ?? targetCmd.VisibleRect;
            RectPx anchorSwp = targetCmd.Insets.CompensateForSetWindowPos(anchorVis);
            _positioner.RestoreFromZoomedAtRect(hwnd, anchorSwp);
            _positioner.SyncWindowAppearance(targetCmd);
            _animator.SetWindowTarget(hwnd, anchorVis, immediate: true);
        }
        else if (User32.IsZoomed(hwnd))
        {
            User32.ShowWindowAsync(hwnd, Win32Constants.SW_SHOWNORMAL);
        }

        ScheduleLayoutSyncLocked(immediate: false);
        return true;
    }

    private List<nint> CollectVisibleFloatingHwndsLocked()
    {
        var list = new List<nint>();
        var active = _workspace.ActiveWorkspace;
        foreach (var win in active.Windows.Values)
        {
            if (win.Mode == WindowMode.Floating)
            {
                list.Add(win.Hwnd);
            }
        }

        foreach (var ws in _workspace.AllWorkspaces)
        {
            if (ws.Id == active.Id)
            {
                continue;
            }
            foreach (var win in ws.Windows.Values)
            {
                if (win.IsPinned)
                {
                    list.Add(win.Hwnd);
                }
            }
        }

        if (_workspace.IsScratchpadOpen)
        {
            foreach (var sp in _workspace.ScratchpadWindows.Values)
            {
                list.Add(sp.Hwnd);
            }
        }
        return list;
    }

    private void EnsureFloatingWindowsTopMostLocked()
    {
        foreach (nint hwnd in CollectVisibleFloatingHwndsLocked())
        {
            WindowPositioner.EnsureWindowTopMost(hwnd);
        }
    }

    private void EnsureFloatingWindowsTopMostPublic()
    {
        List<nint> hwnds;
        lock (_sync)
        {
            hwnds = CollectVisibleFloatingHwndsLocked();
        }
        foreach (nint hwnd in hwnds)
        {
            WindowPositioner.EnsureWindowTopMost(hwnd);
        }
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
