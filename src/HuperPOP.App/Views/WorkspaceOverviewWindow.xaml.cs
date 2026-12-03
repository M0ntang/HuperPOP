using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using HuperPOP.App.Services;
using HuperPOP.Core.Models;
using HuperPOP.Win32.Hooks;
using HuperPOP.Win32.Native;

namespace HuperPOP.App.Views;

public partial class WorkspaceOverviewWindow : Window
{
    public sealed record OverviewCardVm(
        int Id,
        string Header,
        string LayoutLabel,
        Brush CardBorderBrush,
        IReadOnlyList<WindowChipSnapshot> Windows);

    private readonly HuperEngineService _engine;
    private nint _hwnd;
    private nint _thumbId;
    private nint _previewSourceHwnd;

    public WorkspaceOverviewWindow(HuperEngineService engine)
    {
        _engine = engine;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _hwnd = FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme);
        };
    }

    public void ShowAndRefresh()
    {
        RefreshCards();
        Show();
        Activate();
    }

    private void RefreshCards()
    {
        var accent = TryFindResource("HuperAccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var stroke = TryFindResource("HuperBorderStrokeBrush") as Brush ?? Brushes.Gray;

        var groups = _engine.GetWorkspacesOverview();
        OverviewWorkspacesGrid.ItemsSource = groups.Select(g => new OverviewCardVm(
            g.Id,
            $"Стол {g.Id} ({g.Windows.Count})",
            g.LayoutKind switch
            {
                WorkspaceLayoutKind.InfiniteCanvas2D => "2D Холст",
                WorkspaceLayoutKind.Grid2x2 => "Сетка 2×2",
                WorkspaceLayoutKind.Dwindle => "Dwindle",
                WorkspaceLayoutKind.Monocle => "Monocle",
                _ => "Лента"
            },
            g.IsActive ? accent : stroke,
            g.Windows)).ToList();

        var firstWin = groups.FirstOrDefault(g => g.IsActive)?.Windows.FirstOrDefault()
            ?? groups.SelectMany(g => g.Windows).FirstOrDefault();
        if (firstWin is not null)
        {
            ShowDwmPreview((nint)firstWin.Hwnd, firstWin.Title);
        }
        else
        {
            ClearThumbnail();
        }
    }

    private void ShowDwmPreview(nint sourceHwnd, string title)
    {
        ClearThumbnail();
        if (_hwnd == 0 || sourceHwnd == 0 || !User32.IsWindow(sourceHwnd)) return;

        if (DwmApi.DwmRegisterThumbnail(_hwnd, sourceHwnd, out nint thumb) == 0 && thumb != 0)
        {
            _thumbId = thumb;
            _previewSourceHwnd = sourceHwnd;
            TxtPreviewPlaceholder.Visibility = Visibility.Collapsed;
            TxtPreviewTitle.Text = title;
            UpdateThumbnailRect();
        }
    }

    private void UpdateThumbnailRect()
    {
        if (_thumbId == 0 || _hwnd == 0 || ThumbnailHostBox.ActualWidth < 20) return;

        var pt = ThumbnailHostBox.TransformToAncestor(this).Transform(new Point(0, 0));
        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        var props = new DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Win32Constants.DWM_TNP_RECTDESTINATION | Win32Constants.DWM_TNP_VISIBLE | Win32Constants.DWM_TNP_OPACITY | Win32Constants.DWM_TNP_SOURCECLIENTAREAONLY,
            fVisible = true,
            opacity = 255,
            fSourceClientAreaOnly = false,
            rcDestination = new RECT
            {
                Left = (int)Math.Round((pt.X + 6) * scaleX),
                Top = (int)Math.Round((pt.Y + 6) * scaleY),
                Right = (int)Math.Round((pt.X + ThumbnailHostBox.ActualWidth - 6) * scaleX),
                Bottom = (int)Math.Round((pt.Y + ThumbnailHostBox.ActualHeight - 6) * scaleY)
            }
        };

        DwmApi.DwmUpdateThumbnailProperties(_thumbId, ref props);
    }

    private void ClearThumbnail()
    {
        if (_thumbId != 0)
        {
            DwmApi.DwmUnregisterThumbnail(_thumbId);
            _thumbId = 0;
            _previewSourceHwnd = 0;
        }
        TxtPreviewPlaceholder.Visibility = Visibility.Visible;
        TxtPreviewTitle.Text = string.Empty;
    }

    private void ThumbnailHostBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_previewSourceHwnd != 0) UpdateThumbnailRect();
    }

    private void WorkspaceCard_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int id })
        {
            HideAndCleanup();
            _engine.DispatchCommand(new InputCommand(InputCommandKind.SwitchWorkspace, IntArg: id));
        }
    }

    private void OverviewWindow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button { Tag: long hwnd } btn && btn.DataContext is WindowChipSnapshot chip)
        {
            ShowDwmPreview((nint)hwnd, chip.Title);
        }
    }

    private void OverviewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long hwnd })
        {
            HideAndCleanup();
            _engine.FocusAndRevealWindow((nint)hwnd);
            e.Handled = true;
        }
    }

    private void BtnCloseOverview_Click(object sender, RoutedEventArgs e) => HideAndCleanup();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideAndCleanup();
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible) HideAndCleanup();
    }

    private void HideAndCleanup()
    {
        ClearThumbnail();
        Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        ClearThumbnail();
        base.OnClosed(e);
    }
}
