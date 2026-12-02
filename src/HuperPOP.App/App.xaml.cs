using System.Windows;
using System.Windows.Controls;
using HuperPOP.App.Services;
using HuperPOP.App.Views;
using HuperPOP.Win32.Hooks;
using Microsoft.Win32;

namespace HuperPOP.App;

public partial class App : Application
{
    private readonly StartupOptions _options;
    private ConfigService? _configService;
    private HuperEngineService? _engine;
    private AppLauncherWindow? _launcherWindow;
    private WorkspaceOverviewWindow? _overviewWindow;
    private ControlMenuWindow? _controlMenuWindow;
    private TrayIconService? _tray;
    private ContextMenu? _trayMenu;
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

        _controlMenuWindow = new ControlMenuWindow(_engine, _configService, GracefulShutdown);
        _launcherWindow = new AppLauncherWindow(_engine, ToggleMenu);
        _overviewWindow = new WorkspaceOverviewWindow(_engine);

        _engine.ToggleLauncherRequested += () => Dispatcher.BeginInvoke(ToggleLauncher);
        _engine.ToggleOverviewRequested += () => Dispatcher.BeginInvoke(ToggleOverview);
        _engine.ToggleMenuRequested += () => Dispatcher.BeginInvoke(ToggleMenu);
        _engine.ExitRequested += () => Dispatcher.BeginInvoke(GracefulShutdown);

        _engine.SetOverlayVisibilityProbe(() =>
            (_launcherWindow?.IsVisible == true) ||
            (_overviewWindow?.IsVisible == true) ||
            (_controlMenuWindow?.IsVisible == true));

        if (string.IsNullOrWhiteSpace(_options.SandboxPrefix))
        {
            _trayMenu = BuildTrayContextMenu();
            _tray = new TrayIconService(
                onLeftClick: () => Dispatcher.BeginInvoke(ToggleMenu),
                onRightClick: () => Dispatcher.BeginInvoke(() =>
                {
                    if (_trayMenu is not null) _trayMenu.IsOpen = true;
                }));
        }

        _engine.Start();
    }

    private ContextMenu BuildTrayContextMenu()
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "Плавающие окна и настройки (Alt+M)", ToggleMenu);
        AddMenuItem(menu, "Лаунчер приложений (Alt+Space)", ToggleLauncher);
        AddMenuItem(menu, "Обзор столов HyprExpo (Alt+O)", ToggleOverview);
        AddMenuItem(menu, "Пересканировать окна", () => _engine?.RescanWindows());
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "Выйти из HuperPOP (Alt+Shift+Q)", GracefulShutdown);
        return menu;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        menu.Items.Add(item);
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

    private void ToggleMenu()
    {
        if (_controlMenuWindow is null) return;
        if (_controlMenuWindow.IsVisible) _controlMenuWindow.Hide();
        else _controlMenuWindow.ShowMenu();
    }

    public void GracefulShutdown()
    {
        if (_exiting) return;
        _exiting = true;

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _tray?.Dispose();
        _launcherWindow?.Close();
        _overviewWindow?.Close();
        _controlMenuWindow?.Close();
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
