using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using HuperPOP.App.Services;
using HuperPOP.Core.Config;
using HuperPOP.Win32.Positioning;

namespace HuperPOP.App.Views;

public partial class SettingsFlyoutWindow : Window
{
    private readonly HuperEngineService _engine;
    private readonly ConfigService _configService;
    private nint _hwnd;
    private bool _loading;

    public SettingsFlyoutWindow(HuperEngineService engine, ConfigService configService)
    {
        _engine = engine;
        _configService = configService;
        _loading = true;
        InitializeComponent();
        _loading = false;

        CmbAnimMode.ItemsSource = Enum.GetValues<AnimationMode>();

        SourceInitialized += (_, _) =>
        {
            _hwnd = FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme);
        };
    }

    public void ShowAboveDock()
    {
        LoadFromConfig(_configService.Current);

        var mon = DisplayMonitorService.GetPrimaryMonitor();
        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int physW = (int)Math.Round(Width * scaleX);
        int physH = (int)Math.Round(Height * scaleY);
        int x = mon.WorkArea.Right - physW - 16;
        int y = mon.WorkArea.Bottom - _engine.Config.DockHeightPx - _engine.Config.DockBottomMarginPx - physH - 10;

        Show();
        if (_hwnd != 0)
        {
            FluentWindowHelper.MovePhysicalPosition(_hwnd, x, y, topmost: true);
        }
        Activate();
    }

    private void LoadFromConfig(HuperConfig cfg)
    {
        _loading = true;
        try
        {
            SldGapsIn.Value = cfg.GapsIn;
            SldGapsOut.Value = cfg.GapsOut;
            SldWheelStep.Value = cfg.WheelScrollStepPx;
            CmbAnimMode.SelectedItem = cfg.AnimationMode;
            ChkGradientBorder.IsChecked = cfg.EnableGradientBorderOverlay;
            ChkSystemAccent.IsChecked = cfg.UseSystemAccentColor;
            ChkAutoHideDock.IsChecked = cfg.AutoHideDock;
            UpdateValueLabels();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateValueLabels()
    {
        TxtGapsInVal.Text = $"{(int)SldGapsIn.Value} px";
        TxtGapsOutVal.Text = $"{(int)SldGapsOut.Value} px";
        TxtWheelStepVal.Text = $"{(int)SldWheelStep.Value} px";
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized || SldGapsIn is null || SldGapsOut is null || SldWheelStep is null) return;
        UpdateValueLabels();

        var updated = _configService.Current with
        {
            GapsIn = (int)SldGapsIn.Value,
            GapsOut = (int)SldGapsOut.Value,
            WheelScrollStepPx = (int)SldWheelStep.Value,
            AnimationMode = CmbAnimMode.SelectedItem is AnimationMode m ? m : AnimationMode.Spring,
            EnableGradientBorderOverlay = ChkGradientBorder.IsChecked == true,
            UseSystemAccentColor = ChkSystemAccent.IsChecked == true,
            AutoHideDock = ChkAutoHideDock.IsChecked == true
        };
        _configService.Save(updated);
    }

    private void BtnOpenConfigFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_configService.ConfigPath) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void BtnCloseSettings_Click(object sender, RoutedEventArgs e) => Hide();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible) Hide();
    }
}
