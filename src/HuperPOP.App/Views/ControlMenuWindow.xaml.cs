using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HuperPOP.App.Services;
using HuperPOP.Core.Config;
using HuperPOP.Core.Rules;
using HuperPOP.Win32.Compatibility;
using HuperPOP.Win32.Launcher;
using Microsoft.Win32;

namespace HuperPOP.App.Views;

public partial class ControlMenuWindow : Window
{
    public sealed record OpenWindowRowVm(
        long Hwnd,
        string Title,
        string ProcessName,
        ImageSource? Icon,
        bool IsConfiguredFloating,
        string ModeButtonText,
        Brush ModeButtonBrush);

    private readonly HuperEngineService _engine;
    private readonly ConfigService _configService;
    private readonly Action _requestExit;
    private IReadOnlyList<AppLaunchEntry> _installedApps = [];
    private bool _loading;

    public ControlMenuWindow(HuperEngineService engine, ConfigService configService, Action requestExit)
    {
        _engine = engine;
        _configService = configService;
        _requestExit = requestExit;

        _loading = true;
        InitializeComponent();
        _loading = false;

        CmbAnimMode.ItemsSource = Enum.GetValues<AnimationMode>();
        SourceInitialized += (_, _) => FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme);
        _engine.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible) RefreshLists();
        });
    }

    public void ShowMenu()
    {
        LoadFromConfig(_configService.Current);
        RefreshLists();
        Show();
        Activate();

        if (_installedApps.Count == 0)
        {
            _ = Task.Run(() => StartMenuAppScanner.ScanInstalledApps()).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        _installedApps = t.Result;
                        CmbInstalledApps.ItemsSource = _installedApps;
                        if (_installedApps.Count > 0 && CmbInstalledApps.SelectedIndex < 0)
                        {
                            CmbInstalledApps.SelectedIndex = 0;
                        }
                    });
                }
            });
        }
    }

    private void LoadFromConfig(HuperConfig cfg)
    {
        _loading = true;
        try
        {
            ChkActiveBorder.IsChecked = cfg.EnableActiveWindowBorder;
            ChkFocusFollowsMouse.IsChecked = cfg.EnableFocusFollowsMouse;
            ChkSystemAccent.IsChecked = cfg.UseSystemAccentColor;
            CmbAnimMode.SelectedItem = cfg.AnimationMode;
            SldWheelStep.Value = cfg.WheelScrollStepPx;
            SldMagnetPx.Value = cfg.ScrollMagnetThresholdPx;
            SldMagnetSpeed.Value = cfg.ScrollMagnetStiffness;
            SldGapsIn.Value = cfg.GapsIn;
            SldGapsOut.Value = cfg.GapsOut;
            UpdateValueLabels();
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshLists()
    {
        var cfg = _configService.Current;
        var accent = TryFindResource("HuperAccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var secondary = TryFindResource("HuperTextSecondaryBrush") as Brush ?? Brushes.LightGray;

        LstFloatingRules.ItemsSource = cfg.FloatingApps.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();

        var openRows = _engine.GetAllManagedWindows()
            .Where(w => !string.IsNullOrWhiteSpace(w.ProcessName))
            .GroupBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                bool isFloat = WindowEligibilityEvaluator.MatchesFloatingAppList(first.ProcessName, first.Title, cfg.FloatingApps) || first.IsFloating;
                return new OpenWindowRowVm(
                    first.Hwnd,
                    first.Title,
                    first.ProcessName,
                    first.Icon,
                    isFloat,
                    isFloat ? "Летающее" : "В тайлинге",
                    isFloat ? accent : secondary);
            })
            .ToList();

        LstOpenWindows.ItemsSource = openRows;

        if (!string.IsNullOrWhiteSpace(_engine.ConflictingWmName))
        {
            BtnPauseGlazeWm.Visibility = Visibility.Visible;
            TxtConflictLabel.Text = $"Пауза {_engine.ConflictingWmName}";
        }
        else
        {
            BtnPauseGlazeWm.Visibility = Visibility.Collapsed;
        }
    }

    private void AddFloatingAppEntry(string rawName)
    {
        string name = rawName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        if (string.IsNullOrWhiteSpace(name)) return;

        var list = _configService.Current.FloatingApps.ToList();
        if (!list.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(name);
            _configService.Save(_configService.Current with { FloatingApps = list });
        }
        RefreshLists();
    }

    private void RemoveFloatingAppEntry(string name)
    {
        var list = _configService.Current.FloatingApps
            .Where(a => !string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _configService.Save(_configService.Current with { FloatingApps = list });
        RefreshLists();
    }

    private void BtnAddFloatApp_Click(object sender, RoutedEventArgs e)
    {
        AddFloatingAppEntry(TxtCustomFloatProcess.Text);
        TxtCustomFloatProcess.Text = string.Empty;
    }

    private void TxtCustomFloatProcess_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddFloatingAppEntry(TxtCustomFloatProcess.Text);
            TxtCustomFloatProcess.Text = string.Empty;
            e.Handled = true;
        }
    }

    private void BtnAddInstalledFloat_Click(object sender, RoutedEventArgs e)
    {
        if (CmbInstalledApps.SelectedItem is AppLaunchEntry entry)
        {
            string candidate = Path.GetFileNameWithoutExtension(entry.LaunchPath);
            if (string.Equals(candidate, "wt", StringComparison.OrdinalIgnoreCase)) candidate = "WindowsTerminal";
            AddFloatingAppEntry(string.IsNullOrWhiteSpace(candidate) ? entry.Name : candidate);
        }
    }

    private void BtnBrowseFloatExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выберите приложение (.exe) для режима летающих окон",
            Filter = "Приложения (*.exe)|*.exe|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            AddFloatingAppEntry(Path.GetFileNameWithoutExtension(dlg.FileName));
        }
    }

    private void BtnRemoveFloatApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
        {
            RemoveFloatingAppEntry(name);
        }
    }

    private void BtnToggleOpenAppFloat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string procName } || string.IsNullOrWhiteSpace(procName)) return;

        bool alreadyInList = _configService.Current.FloatingApps.Contains(procName, StringComparer.OrdinalIgnoreCase);
        if (alreadyInList)
        {
            RemoveFloatingAppEntry(procName);
        }
        else
        {
            AddFloatingAppEntry(procName);
        }
    }

    private void BtnTabFloating_Click(object sender, RoutedEventArgs e)
    {
        PanelFloating.Visibility = Visibility.Visible;
        PanelSettings.Visibility = Visibility.Collapsed;
        BtnTabFloating.Style = TryFindResource("FluentCardButtonStyle") as Style;
        BtnTabSettings.Style = TryFindResource("FluentPillButtonStyle") as Style;
    }

    private void BtnTabSettings_Click(object sender, RoutedEventArgs e)
    {
        PanelFloating.Visibility = Visibility.Collapsed;
        PanelSettings.Visibility = Visibility.Visible;
        BtnTabFloating.Style = TryFindResource("FluentPillButtonStyle") as Style;
        BtnTabSettings.Style = TryFindResource("FluentCardButtonStyle") as Style;
    }

    private void UpdateValueLabels()
    {
        TxtGapsInVal.Text = $"{(int)SldGapsIn.Value} px";
        TxtGapsOutVal.Text = $"{(int)SldGapsOut.Value} px";
        TxtWheelStepVal.Text = $"{(int)SldWheelStep.Value} px";
        int mag = (int)SldMagnetPx.Value;
        TxtMagnetPxVal.Text = mag <= 0 ? "Выкл" : $"{mag} px";
        TxtMagnetSpeedVal.Text = $"{(int)SldMagnetSpeed.Value}";
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized || SldGapsIn is null || SldGapsOut is null || SldWheelStep is null || SldMagnetPx is null || SldMagnetSpeed is null) return;
        UpdateValueLabels();

        var updated = _configService.Current with
        {
            GapsIn = (int)SldGapsIn.Value,
            GapsOut = (int)SldGapsOut.Value,
            WheelScrollStepPx = (int)SldWheelStep.Value,
            ScrollMagnetThresholdPx = (int)SldMagnetPx.Value,
            ScrollMagnetStiffness = SldMagnetSpeed.Value,
            AnimationMode = CmbAnimMode.SelectedItem is AnimationMode m ? m : AnimationMode.Spring,
            EnableActiveWindowBorder = ChkActiveBorder.IsChecked == true,
            EnableFocusFollowsMouse = ChkFocusFollowsMouse.IsChecked == true,
            UseSystemAccentColor = ChkSystemAccent.IsChecked == true
        };
        _configService.Save(updated);
    }

    private async void BtnPauseGlazeWm_Click(object sender, RoutedEventArgs e)
    {
        if (await ConflictingWmDetector.TryPauseGlazeWmAsync())
        {
            _engine.ClearConflictBanner();
            RefreshLists();
        }
    }

    private void BtnRescanWindows_Click(object sender, RoutedEventArgs e)
    {
        _engine.RescanWindows();
        RefreshLists();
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

    private void BtnExitApp_Click(object sender, RoutedEventArgs e) => _requestExit();

    private void BtnCloseMenu_Click(object sender, RoutedEventArgs e) => Hide();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }
}
