using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using HuperPOP.App.Services;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Native;

namespace HuperPOP.App.Views;

public partial class ActiveBorderOverlayWindow : Window
{
    private readonly HuperEngineService _engine;
    private readonly DispatcherTimer _angleTimer;
    private nint _hwnd;
    private double _angle;

    public ActiveBorderOverlayWindow(HuperEngineService engine)
    {
        _engine = engine;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _hwnd = FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme, clickThrough: true);
        };

        _angleTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _angleTimer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            _angle = (_angle + 0.04) % (Math.PI * 2);
            double x = 0.5 + 0.5 * Math.Cos(_angle);
            double y = 0.5 + 0.5 * Math.Sin(_angle);
            BorderBrushGrad.StartPoint = new Point(x, y);
            BorderBrushGrad.EndPoint = new Point(1.0 - x, 1.0 - y);
        };
        _angleTimer.Start();

        _engine.FocusedBorderChanged += rect => Dispatcher.BeginInvoke(() => UpdateBounds(rect));
    }

    private void UpdateBounds(RectPx? focusedRect)
    {
        if (!_engine.Config.EnableGradientBorderOverlay || focusedRect is not { } r || r.Width < 50 || r.Height < 50)
        {
            if (IsVisible && _hwnd != 0)
            {
                User32.ShowWindowAsync(_hwnd, 0); // SW_HIDE
            }
            return;
        }

        var theme = _engine.Theme;
        StopA.Color = theme.AccentColor;
        StopB.Color = theme.SecondaryAccentColor;

        if (_hwnd != 0)
        {
            var expanded = new RectPx(r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4);
            FluentWindowHelper.PositionPhysicalRect(_hwnd, expanded, topmost: true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _angleTimer.Stop();
        base.OnClosed(e);
    }
}
