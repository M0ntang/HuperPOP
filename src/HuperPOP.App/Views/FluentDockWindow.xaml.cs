using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HuperPOP.App.Services;
using HuperPOP.Core.Models;
using HuperPOP.Win32.Compatibility;
using HuperPOP.Win32.Hooks;
using HuperPOP.Win32.Launcher;
using HuperPOP.Win32.Native;
using HuperPOP.Win32.Positioning;

namespace HuperPOP.App.Views;

public partial class FluentDockWindow : Window
{
    public sealed record WindowChipVm(
        long Hwnd,
        string ShortTitle,
        string FullTitle,
        ImageSource? Icon,
        Visibility IconVisibility,
        Visibility FocusVisibility,
        FontWeight FontWeight);

    private readonly HuperEngineService _engine;
    private readonly Action _toggleLauncher;
    private readonly Action _toggleOverview;
    private readonly Action _toggleSettings;
    private readonly Action _requestExit;
    private readonly DispatcherTimer _autoHideTimer;

    private nint _hwnd;
    private DockUiSnapshot? _latestSnapshot;
    private bool _isMinimapDragging;
    private bool _dockAutoHidden;
    private double _minimapMinX;
    private double _minimapSpanW = 1.0;

    public FluentDockWindow(
        HuperEngineService engine,
        Action toggleLauncher,
        Action toggleOverview,
        Action toggleSettings,
        Action requestExit)
    {
        _engine = engine;
        _toggleLauncher = toggleLauncher;
        _toggleOverview = toggleOverview;
        _toggleSettings = toggleSettings;
        _requestExit = requestExit;

        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _hwnd = FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme, noActivateToolWindow: true);
            RepositionDock();
        };
        SizeChanged += (_, _) => RepositionDock();
        _engine.SnapshotUpdated += snap => Dispatcher.BeginInvoke(() => ApplySnapshot(snap));

        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _autoHideTimer.Tick += (_, _) => UpdateAutoHideState();
        _autoHideTimer.Start();
    }

    public void ApplySnapshot(DockUiSnapshot snap)
    {
        _latestSnapshot = snap;

        var primaryBrush = TryFindResource("HuperTextPrimaryBrush") as Brush ?? Brushes.White;
        var secondaryBrush = TryFindResource("HuperTextSecondaryBrush") as Brush ?? Brushes.LightGray;
        var accentBrush = TryFindResource("HuperAccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var pillStyle = TryFindResource("FluentPillButtonStyle") as Style;

        EnsureWorkspaceButtons(snap.Workspaces.Count, pillStyle);
        for (int i = 0; i < snap.Workspaces.Count; i++)
        {
            var w = snap.Workspaces[i];
            if (WorkspaceButtonsPanel.Children[i] is Button btn && btn.Content is Grid grid)
            {
                btn.Tag = w.Id;
                btn.ToolTip = $"Рабочий стол {w.Id} (Alt + {w.Id}) — окон: {w.WindowCount}";
                var sp = (StackPanel)grid.Children[0];
                var lbl = (TextBlock)sp.Children[0];
                lbl.Text = w.Name;
                lbl.FontWeight = w.IsActive ? FontWeights.SemiBold : FontWeights.Normal;
                lbl.Foreground = w.IsActive ? primaryBrush : secondaryBrush;

                var countBadge = (Border)sp.Children[1];
                countBadge.Visibility = w.WindowCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                ((TextBlock)countBadge.Child).Text = w.WindowCount.ToString();

                var indicator = (Border)grid.Children[1];
                indicator.Background = accentBrush;
                indicator.Visibility = w.IsActive ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        TxtScratchpadCount.Text = snap.ScratchpadCount.ToString();

        RunningWindowsItemsControl.ItemsSource = snap.ActiveWindows.Select(w => new WindowChipVm(
            w.Hwnd,
            string.IsNullOrWhiteSpace(w.Title) ? w.ProcessName : w.Title,
            $"{w.Title} ({w.ProcessName})",
            w.Icon,
            w.Icon is not null ? Visibility.Visible : Visibility.Collapsed,
            w.IsFocused ? Visibility.Visible : Visibility.Collapsed,
            w.IsFocused ? FontWeights.SemiBold : FontWeights.Normal)).ToList();

        TxtCurrentLayout.Text = snap.ActiveLayout switch
        {
            WorkspaceLayoutKind.InfiniteCanvas2D => "Бесконечный 2D",
            WorkspaceLayoutKind.Dwindle => "Dwindle",
            WorkspaceLayoutKind.Monocle => "Monocle",
            _ => "2 окна · Лента"
        };

        if (!string.IsNullOrWhiteSpace(snap.ConflictingWmName))
        {
            BannerGlazeConflict.Visibility = Visibility.Visible;
            TxtConflictLabel.Text = $"Пауза {snap.ConflictingWmName}";
        }
        else
        {
            BannerGlazeConflict.Visibility = Visibility.Collapsed;
        }

        RenderMinimap(snap);
        RepositionDock();
    }

    private void EnsureWorkspaceButtons(int count, Style? pillStyle)
    {
        if (WorkspaceButtonsPanel.Children.Count == count) return;
        WorkspaceButtonsPanel.Children.Clear();
        var cardHover = TryFindResource("HuperCardHoverBrush") as Brush ?? Brushes.Gray;
        var textSecondary = TryFindResource("HuperTextSecondaryBrush") as Brush ?? Brushes.LightGray;

        for (int i = 1; i <= count; i++)
        {
            var lbl = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            var countTxt = new TextBlock { FontSize = 10.5, Foreground = textSecondary };
            var countBadge = new Border
            {
                Background = cardHover,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(4, 0, 0, 0),
                Child = countTxt
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(lbl);
            sp.Children.Add(countBadge);

            var indicator = new Border
            {
                Height = 3,
                Width = 14,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, -4)
            };

            var grid = new Grid();
            grid.Children.Add(sp);
            grid.Children.Add(indicator);

            var btn = new Button
            {
                Style = pillStyle,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(1, 0, 1, 0),
                Content = grid
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(btn, $"BtnWorkspace{i}");
            System.Windows.Automation.AutomationProperties.SetName(btn, $"Стол {i}");
            btn.Click += WorkspaceButton_Click;
            WorkspaceButtonsPanel.Children.Add(btn);
        }
    }

    private void RenderMinimap(DockUiSnapshot snap)
    {
        StripMinimapCanvas.Children.Clear();
        double canvasW = StripMinimapBorder.Width - 6;
        double canvasH = StripMinimapBorder.Height - 6;
        if (canvasW <= 10 || canvasH <= 6) return;

        var accent = TryFindResource("HuperAccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var card = TryFindResource("HuperCardHoverBrush") as Brush ?? Brushes.Gray;
        var stroke = TryFindResource("HuperBorderStrokeBrush") as Brush ?? Brushes.White;

        var items = snap.MinimapItems;
        double minX = snap.Viewport.X;
        double maxX = snap.Viewport.Right;
        double minY = snap.Viewport.Y;
        double maxY = snap.Viewport.Bottom;

        foreach (var item in items)
        {
            minX = Math.Min(minX, item.WorldOrStripRect.X);
            maxX = Math.Max(maxX, item.WorldOrStripRect.Right);
            minY = Math.Min(minY, item.WorldOrStripRect.Y);
            maxY = Math.Max(maxY, item.WorldOrStripRect.Bottom);
        }

        // Also include current viewport window box
        double viewLeft = snap.Viewport.X + snap.ScrollX;
        double viewTop = snap.Viewport.Y + snap.ScrollY;
        minX = Math.Min(minX, viewLeft);
        maxX = Math.Max(maxX, viewLeft + snap.Viewport.Width);
        minY = Math.Min(minY, viewTop);
        maxY = Math.Max(maxY, viewTop + snap.Viewport.Height);

        _minimapMinX = minX;
        _minimapSpanW = Math.Max(snap.Viewport.Width, maxX - minX);
        double spanY = Math.Max(snap.Viewport.Height, maxY - minY);

        double pad = 3.0;
        double scaleX = (canvasW - pad * 2) / _minimapSpanW;
        double scaleY = (canvasH - pad * 2) / spanY;

        foreach (var item in items)
        {
            double x = pad + (item.WorldOrStripRect.X - minX) * scaleX;
            double y = pad + (item.WorldOrStripRect.Y - minY) * scaleY;
            double w = Math.Max(4, item.WorldOrStripRect.Width * scaleX);
            double h = Math.Max(4, item.WorldOrStripRect.Height * scaleY);

            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                RadiusX = 2.5,
                RadiusY = 2.5,
                Fill = item.IsFocused ? accent : card,
                Opacity = item.IsFocused ? 0.55 : 0.75,
                Stroke = stroke,
                StrokeThickness = 0.75
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            StripMinimapCanvas.Children.Add(rect);
        }

        // Active viewport indicator rectangle (shows the 2 side-by-side windows currently in view!)
        var vpRect = new Rectangle
        {
            Width = Math.Max(8, snap.Viewport.Width * scaleX),
            Height = Math.Max(8, snap.Viewport.Height * scaleY),
            RadiusX = 3,
            RadiusY = 3,
            Stroke = accent,
            StrokeThickness = 1.6,
            Fill = Brushes.Transparent
        };
        Canvas.SetLeft(vpRect, pad + (viewLeft - minX) * scaleX);
        Canvas.SetTop(vpRect, pad + (viewTop - minY) * scaleY);
        StripMinimapCanvas.Children.Add(vpRect);
    }

    private void RepositionDock()
    {
        if (_hwnd == 0) return;
        var mon = DisplayMonitorService.GetPrimaryMonitor();
        var cfg = _engine.Config;

        var source = PresentationSource.FromVisual(this);
        double dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        int physW = Math.Clamp((int)Math.Round(ActualWidth * dpiScaleX), 420, mon.WorkArea.Width - 24);
        int physH = cfg.DockHeightPx;
        int x = mon.WorkArea.X + ((mon.WorkArea.Width - physW) / 2);
        int y = (cfg.AutoHideDock && _dockAutoHidden)
            ? mon.WorkArea.Bottom - 4
            : mon.WorkArea.Bottom - physH - cfg.DockBottomMarginPx;

        FluentWindowHelper.MovePhysicalPosition(_hwnd, x, y, topmost: true);
    }

    private void UpdateAutoHideState()
    {
        if (_hwnd == 0) return;
        if (!_engine.Config.AutoHideDock)
        {
            if (_dockAutoHidden)
            {
                _dockAutoHidden = false;
                RepositionDock();
            }
            return;
        }

        if (!User32.GetCursorPos(out POINT pt)) return;
        var mon = DisplayMonitorService.GetPrimaryMonitor();
        bool nearBottom = pt.Y >= mon.WorkArea.Bottom - 8;
        bool overDock = IsMouseOver || (!_dockAutoHidden && pt.Y >= mon.WorkArea.Bottom - _engine.Config.DockHeightPx - _engine.Config.DockBottomMarginPx - 8);
        bool shouldHide = !(nearBottom || overDock);

        if (shouldHide != _dockAutoHidden)
        {
            _dockAutoHidden = shouldHide;
            RepositionDock();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _autoHideTimer.Stop();
        base.OnClosed(e);
    }

    private void DockRoot_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double notches = -e.Delta / 120.0;
        _engine.DispatchCommand(new InputCommand(InputCommandKind.ScrollStripPixels, DoubleX: notches * _engine.Config.WheelScrollStepPx));
        e.Handled = true;
    }

    private void Minimap_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isMinimapDragging = true;
        StripMinimapBorder.CaptureMouse();
        ScrubToMousePoint(e.GetPosition(StripMinimapCanvas));
    }

    private void Minimap_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isMinimapDragging)
        {
            ScrubToMousePoint(e.GetPosition(StripMinimapCanvas));
        }
    }

    private void Minimap_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isMinimapDragging)
        {
            _isMinimapDragging = false;
            StripMinimapBorder.ReleaseMouseCapture();
        }
    }

    private void ScrubToMousePoint(Point p)
    {
        if (_latestSnapshot is null) return;
        double canvasW = Math.Max(20, StripMinimapBorder.Width - 12);
        double norm = Math.Clamp((p.X - 3.0) / canvasW, 0.0, 1.0);
        double targetLeftWorld = _minimapMinX + (norm * _minimapSpanW) - (_latestSnapshot.Viewport.Width * 0.5);
        double scrollX = targetLeftWorld - _latestSnapshot.Viewport.X;
        _engine.SetScrollAbsolute(scrollX);
    }

    private void BtnOpenLauncher_Click(object sender, RoutedEventArgs e) => _toggleLauncher();

    private void WorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int id })
        {
            _engine.DispatchCommand(new InputCommand(InputCommandKind.SwitchWorkspace, IntArg: id));
        }
    }

    private void BtnScratchpad_Click(object sender, RoutedEventArgs e) =>
        _engine.DispatchCommand(new InputCommand(InputCommandKind.ToggleScratchpad));

    private void WindowChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long hwnd })
        {
            _engine.FocusAndRevealWindow((nint)hwnd);
        }
    }

    private void WindowChip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && sender is Button { Tag: long hwnd })
        {
            _engine.CloseWindow((nint)hwnd);
            e.Handled = true;
        }
    }

    private void BtnNewWindow_Click(object sender, RoutedEventArgs e) =>
        StartMenuAppScanner.Launch(_engine.Config.TerminalCommand);

    private void BtnCycleLayout_Click(object sender, RoutedEventArgs e) =>
        _engine.DispatchCommand(new InputCommand(InputCommandKind.CycleLayout));

    private void BtnOverview_Click(object sender, RoutedEventArgs e) => _toggleOverview();

    private async void BtnPauseGlazeWm_Click(object sender, RoutedEventArgs e)
    {
        if (await ConflictingWmDetector.TryPauseGlazeWmAsync())
        {
            _engine.ClearConflictBanner();
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e) => _toggleSettings();

    private void BtnExitWm_Click(object sender, RoutedEventArgs e) => _requestExit();
}
