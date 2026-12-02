using System.Windows;
using HuperPOP.App.Services;
using HuperPOP.App.Views;
using Microsoft.Win32;

namespace HuperPOP.App;

public partial class App : Application
{
    private readonly StartupOptions _options;
    private ConfigService? _configService;
    private HuperEngineService? _engine;
    private FluentDockWindow? _dockWindow;
    private ActiveBorderOverlayWindow? _borderOverlay;
    private AppLauncherWindow? _launcherWindow;
    private WorkspaceOverviewWindow? _overviewWindow;
    private SettingsFlyoutWindow? _settingsWindow;
    private TrayIconService? _tray;
    private bool _exiting;

    public App() : this(StartupOptions.Parse([]))
    {
    }

    public App(StartupOptions options)
    {
        _options = options;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _configService = new ConfigService(_options.ConfigPath, _options.SandboxPrefix);
        _engine = new HuperEngineService(_options, _configService);

        FluentWindowHelper.SyncAppResourceTheme(Resources, _engine.Theme);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _dockWindow = new FluentDockWindow(_engine, ToggleLauncher, ToggleOverview, ToggleSettings, GracefulShutdown);
        _borderOverlay = new ActiveBorderOverlayWindow(_engine);
        _launcherWindow = new AppLauncherWindow(_engine);
        _overviewWindow = new WorkspaceOverviewWindow(_engine);
        _settingsWindow = new SettingsFlyoutWindow(_engine, _configService);

        _engine.ToggleLauncherRequested += () => Dispatcher.BeginInvoke(ToggleLauncher);
        _engine.ToggleOverviewRequested += () => Dispatcher.BeginInvoke(ToggleOverview);
        _engine.ExitRequested += () => Dispatcher.BeginInvoke(GracefulShutdown);

        if (string.IsNullOrWhiteSpace(_options.SandboxPrefix))
        {
            _tray = new TrayIconService(
                onLeftClick: () => Dispatcher.BeginInvoke(ToggleOverview),
                onRightClick: () => Dispatcher.BeginInvoke(ToggleSettings));
        }

        _dockWindow.Show();
        if (_engine.Config.EnableGradientBorderOverlay && string.IsNullOrWhiteSpace(_options.SandboxPrefix))
        {
            _borderOverlay.Show();
        }

        _engine.Start();
        _dockWindow.ApplySnapshot(_engine.GetCurrentSnapshot());
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_engine is null) return;
                _engine.RefreshTheme();
                FluentWindowHelper.SyncAppResourceTheme(Resources, _engine.Theme);
            });
        }
    }

    private void ToggleLauncher()
    {
        if (_launcherWindow is null) return;
        if (_launcherWindow.IsVisible) _launcherWindow.Hide();
        else _launcherWindow.ShowAndFocus();
    }

    private void ToggleOverview()
    {
        if (_overviewWindow is null) return;
        if (_overviewWindow.IsVisible) _overviewWindow.Hide();
        else _overviewWindow.ShowAndRefresh();
    }

    private void ToggleSettings()
    {
        if (_settingsWindow is null) return;
        if (_settingsWindow.IsVisible) _settingsWindow.Hide();
        else _settingsWindow.ShowAboveDock();
    }

    public void GracefulShutdown()
    {
        if (_exiting) return;
        _exiting = true;

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _tray?.Dispose();
        _launcherWindow?.Close();
        _overviewWindow?.Close();
        _settingsWindow?.Close();
        _borderOverlay?.Close();
        _dockWindow?.Close();
        _engine?.Dispose();
        _configService?.Dispose();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_exiting)
        {
            _tray?.Dispose();
            _engine?.Dispose();
            _configService?.Dispose();
        }
        base.OnExit(e);
    }
}
