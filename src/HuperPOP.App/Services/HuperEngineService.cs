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
    private readonly AutoResetEvent _wakeFrameLoop = new(false);
    private readonly object _sync = new();

    private WinEventTracker? _winEvents;
    private LowLevelInputService? _inputService;
    private NamedPipeIpcServer? _ipcServer;
    private Thread? _frameThread;
    private volatile bool _running;
    private nint? _lastStyledFocusHwnd;
    private nint _dragHwnd;
    private RectPx _dragStartRect;
    private int _dragAccumX;
    private int _dragAccumY;
    private FluentThemeColors _theme;
    private string? _conflictingWm;

    public event Action<DockUiSnapshot>? SnapshotUpdated;
    public event Action<RectPx?>? FocusedBorderChanged;
    public event Action? ToggleLauncherRequested;
    public event Action? ToggleOverviewRequested;
    public event Action? ExitRequested;

    public HuperConfig Config => _configService.Current;
    public FluentThemeColors Theme => _theme;

    public HuperEngineService(StartupOptions options, ConfigService configService)
    {
        _options = options;
        _configService = configService;

        var mon = DisplayMonitorService.GetPrimaryMonitor();
        _workspace = new WorkspaceManager(configService.Current, mon.WorkArea, mon.Bounds);
        _theme = DwmFluentStyler.ReadSystemTheme(
            configService.Current.UseSystemAccentColor,
            configService.Current.CustomAccentHex,
            configService.Current.SecondaryAccentHex);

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

        NotifyUiSnapshot();
    }

    public DockUiSnapshot GetCurrentSnapshot()
    {
        lock (_sync)
        {
            return BuildSnapshotLocked();
        }
    }

    public void RefreshTheme()
    {
        lock (_sync)
        {
            _theme = DwmFluentStyler.ReadSystemTheme(
                Config.UseSystemAccentColor,
                Config.CustomAccentHex,
                Config.SecondaryAccentHex);
            ApplyFocusStylingLocked(_workspace.GetFocusedHwnd());
        }
        NotifyUiSnapshot();
    }

    public void DispatchCommand(InputCommand cmd) => OnInputCommand(cmd);

    public void FocusAndRevealWindow(nint hwnd)
    {
        lock (_sync)
        {
            _workspace.SetFocus(hwnd);
            ScheduleLayoutSyncLocked(immediate: false);
        }
        WindowPositioner.BringWindowToFront(hwnd);
        NotifyUiSnapshot();
    }

    public void CloseWindow(nint hwnd) => WindowPositioner.CloseWindowGracefully(hwnd);

    public void ClearConflictBanner()
    {
        lock (_sync)
        {
            _conflictingWm = null;
        }
        NotifyUiSnapshot();
    }

    public void SetScrollAbsolute(double targetX)
    {
        lock (_sync)
        {
            _workspace.SetStripScrollAbsolute(targetX);
            ScheduleLayoutSyncLocked(immediate: true);
        }
        NotifyUiSnapshot();
    }

    public void RescanWindows()
    {
        lock (_sync)
        {
            ScanAndAdoptInitialWindowsLocked();
            ScheduleLayoutSyncLocked(immediate: false);
        }
        NotifyUiSnapshot();
    }

    private void ScanAndAdoptInitialWindows()
    {
        lock (_sync)
        {
            ScanAndAdoptInitialWindowsLocked();
            ApplyAnimatedStepLocked(0.0, forceImmediate: true);
        }
    }

    private void ScanAndAdoptInitialWindowsLocked()
    {
        var candidates = WindowScanner.EnumerateCandidateWindows().Reverse();
        foreach (var candidate in candidates)
        {
            if (_workspace.ContainsWindow(candidate.Hwnd)) continue;

            var decision = WindowEligibilityEvaluator.Evaluate(candidate, Config);
            if (decision == EligibilityDecision.Ignore) continue;

            var mode = decision switch
            {
                EligibilityDecision.Float => WindowMode.Floating,
                EligibilityDecision.Fullscreen => WindowMode.Fullscreen,
                _ => WindowMode.Tiled
            };

            int? ruleWs = WindowEligibilityEvaluator.FindRuleWorkspaceId(candidate, Config);
            var insets = WindowPositioner.QueryExtendedFrameDelta(candidate.Hwnd);
            var curRect = WindowPositioner.QueryVisibleBounds(candidate.Hwnd);
            _workspace.AdoptWindow(candidate.Hwnd, candidate.Title, candidate.ProcessName, mode, insets, ruleWs, curRect);
            EnsureIconCached(candidate.Hwnd);
        }

        nint fg = User32.GetForegroundWindow();
        if (fg != 0 && _workspace.ContainsWindow(fg))
        {
            _workspace.SetFocus(fg);
        }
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
                    if (!_workspace.ContainsWindow(ev.Hwnd) && WindowScanner.TryGetCandidateInfo(ev.Hwnd, out var info))
                    {
                        var decision = WindowEligibilityEvaluator.Evaluate(info, Config);
                        if (decision != EligibilityDecision.Ignore)
                        {
                            var mode = decision switch
                            {
                                EligibilityDecision.Float => WindowMode.Floating,
                                EligibilityDecision.Fullscreen => WindowMode.Fullscreen,
                                _ => WindowMode.Tiled
                            };
                            int? ruleWs = WindowEligibilityEvaluator.FindRuleWorkspaceId(info, Config);
                            var insets = WindowPositioner.QueryExtendedFrameDelta(ev.Hwnd);
                            var curRect = WindowPositioner.QueryVisibleBounds(ev.Hwnd);
                            _workspace.AdoptWindow(ev.Hwnd, info.Title, info.ProcessName, mode, insets, ruleWs, curRect);
                            EnsureIconCached(ev.Hwnd);
                            ScheduleLayoutSyncLocked(immediate: false);
                            changed = true;
                        }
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
                    break;

                case WindowLifecycleEventKind.MoveSizeEnded:
                    if (_workspace.FindWindow(ev.Hwnd) is { } moved && moved.Mode == WindowMode.Floating)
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
            NotifyUiSnapshot();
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
        nint? closeTarget = null;
        bool immediate = false;

        lock (_sync)
        {
            var ws = _workspace.ActiveWorkspace;
            switch (cmd.Kind)
            {
                case InputCommandKind.SwitchWorkspace:
                    _workspace.SwitchWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
                    immediate = true; // Instant crisp workspace switch avoids intermediate flicker
                    break;
                case InputCommandKind.MoveToWorkspace:
                    _workspace.MoveFocusedToWorkspace(cmd.IntArg);
                    focusToBringFront = _workspace.GetFocusedHwnd();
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
                case InputCommandKind.CloseFocused:
                    closeTarget = _workspace.GetFocusedHwnd();
                    break;
                case InputCommandKind.DragBegin:
                    BeginDragLocked((int)cmd.DoubleX, (int)cmd.DoubleY, cmd.DragMode);
                    break;
                case InputCommandKind.DragDelta:
                    ApplyDragDeltaLocked((int)cmd.DoubleX, (int)cmd.DoubleY, cmd.DragMode);
                    immediate = true;
                    break;
                case InputCommandKind.DragEnd:
                    _dragHwnd = 0;
                    break;
            }

            ScheduleLayoutSyncLocked(immediate);
        }

        if (closeTarget is nint ch)
        {
            WindowPositioner.CloseWindowGracefully(ch);
        }
        if (focusToBringFront is nint fh && fh != 0)
        {
            WindowPositioner.BringWindowToFront(fh);
        }

        NotifyUiSnapshot();
    }

    private void BeginDragLocked(int cursorX, int cursorY, DragMode mode)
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
            if (mode == DragMode.MoveOrSwap)
            {
                win.FloatingRect = new RectPx(r.X + dx, r.Y + dy, r.Width, r.Height);
            }
            else
            {
                win.FloatingRect = new RectPx(r.X, r.Y, Math.Max(260, r.Width + dx), Math.Max(180, r.Height + dy));
            }
            return;
        }

        if (_workspace.ActiveWorkspace.LayoutKind == WorkspaceLayoutKind.InfiniteCanvas2D)
        {
            var wr = win.CanvasWorldRect ?? _dragStartRect;
            if (mode == DragMode.MoveOrSwap)
            {
                win.CanvasWorldRect = new RectPx(wr.X + dx, wr.Y + dy, wr.Width, wr.Height);
            }
            else
            {
                win.CanvasWorldRect = new RectPx(wr.X, wr.Y, Math.Max(300, wr.Width + dx), Math.Max(200, wr.Height + dy));
            }
            return;
        }

        if (mode == DragMode.Resize)
        {
            double deltaFraction = dx / (double)Math.Max(400, _workspace.GetUsableViewport().Width);
            _workspace.AdjustColumnWidthFraction(_dragHwnd, deltaFraction);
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
        _animator.SetScrollTarget(active.Id, active.TargetScrollX, active.TargetScrollY, immediate || Config.AnimationMode == AnimationMode.Instant);

        if (immediate || Config.AnimationMode == AnimationMode.Instant)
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
            bool animating;
            lock (_sync)
            {
                animating = _animator.IsAnimating;
            }

            if (!animating)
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
        _animator.Step(dt, forceImmediate ? AnimationMode.Instant : Config.AnimationMode, Config.SpringStiffness, Config.SpringDamping);

        var active = _workspace.ActiveWorkspace;
        var (animX, animY) = _animator.GetScroll(active.Id);
        active.ScrollX = animX;
        active.ScrollY = animY;

        var viewport = _workspace.GetUsableViewport();
        var commands = ComputeLiveFramePlacementsLocked(active, viewport);

        _positioner.ApplyPlacements(commands);
        _rescueGuard.RecordTrackedHwnds(commands.Select(c => c.Hwnd));

        nint? focused = _workspace.GetFocusedHwnd();
        ApplyFocusStylingLocked(focused);

        var focusedCmd = focused is nint fh ? commands.FirstOrDefault(c => c.Hwnd == fh && c.Kind != PlacementKind.ParkedOffScreen) : null;
        FocusedBorderChanged?.Invoke(focusedCmd?.VisibleRect);
    }

    private IReadOnlyList<WindowPlacementCommand> ComputeLiveFramePlacementsLocked(WorkspaceState active, RectPx viewport)
    {
        var list = new List<WindowPlacementCommand>();
        foreach (var ws in _workspace.AllWorkspaces)
        {
            if (ws.Id == active.Id)
            {
                var tiled = ws.LayoutKind switch
                {
                    WorkspaceLayoutKind.InfiniteCanvas2D => InfiniteCanvasLayoutEngine.ComputePlacements(ws, viewport, _workspace.MonitorBounds, Config),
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
                        list.Add(new WindowPlacementCommand(win.Hwnd, _workspace.MonitorBounds, win.FrameInsets, PlacementKind.Visible, ws.FocusedHwnd == win.Hwnd));
                    }
                    else if (win.Mode == WindowMode.Floating)
                    {
                        var r = win.FloatingRect ?? new RectPx(viewport.X + 120, viewport.Y + 80, viewport.Width / 2, viewport.Height - 160);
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
                        var r = win.FloatingRect ?? win.LastVisibleRect ?? new RectPx(viewport.X + 80, viewport.Y + 80, 640, 480);
                        list.Add(new WindowPlacementCommand(win.Hwnd, r, win.FrameInsets, PlacementKind.Visible, active.FocusedHwnd == win.Hwnd));
                    }
                    else
                    {
                        var park = ViewportCalculator.ComputeParkRect(_workspace.WorkArea, _workspace.MonitorBounds, win.LastVisibleRect ?? win.FloatingRect);
                        list.Add(new WindowPlacementCommand(win.Hwnd, park, win.FrameInsets, PlacementKind.ParkedOffScreen, false));
                    }
                }
            }
        }

        foreach (var sp in _workspace.ScratchpadWindows.Values)
        {
            if (_workspace.IsScratchpadOpen)
            {
                var r = sp.FloatingRect ?? new RectPx(viewport.X + viewport.Width / 6, viewport.Y + viewport.Height / 6, viewport.Width * 2 / 3, viewport.Height * 2 / 3);
                list.Add(new WindowPlacementCommand(sp.Hwnd, r, sp.FrameInsets, PlacementKind.Visible, _workspace.FocusedScratchpadHwnd == sp.Hwnd));
            }
            else
            {
                var park = ViewportCalculator.ComputeParkRect(_workspace.WorkArea, _workspace.MonitorBounds, sp.LastVisibleRect ?? sp.FloatingRect);
                list.Add(new WindowPlacementCommand(sp.Hwnd, park, sp.FrameInsets, PlacementKind.ParkedOffScreen, false));
            }
        }

        return list;
    }

    private void ApplyFocusStylingLocked(nint? focusedHwnd)
    {
        if (_lastStyledFocusHwnd is nint prev && prev != 0 && prev != focusedHwnd)
        {
            DwmFluentStyler.SetWindowBorderColor(prev, _theme.UnfocusedBorderColorRef);
        }

        if (focusedHwnd is nint curr && curr != 0)
        {
            DwmFluentStyler.SetWindowBorderColor(curr, _theme.FocusBorderColorRef);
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
            _theme = DwmFluentStyler.ReadSystemTheme(cfg.UseSystemAccentColor, cfg.CustomAccentHex, cfg.SecondaryAccentHex);
            ScheduleLayoutSyncLocked(immediate: false);
        }
        NotifyUiSnapshot();
    }

    private void NotifyUiSnapshot()
    {
        DockUiSnapshot snap;
        lock (_sync)
        {
            snap = BuildSnapshotLocked();
        }
        SnapshotUpdated?.Invoke(snap);
    }

    public void Dispose()
    {
        _running = false;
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
