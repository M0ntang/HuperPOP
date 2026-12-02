using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HuperPOP.App.Services;
using HuperPOP.Win32.Launcher;

namespace HuperPOP.App.Views;

public partial class AppLauncherWindow : Window
{
    public sealed record LauncherItem(
        string Title,
        string Subtitle,
        string KindTag,
        ImageSource? Icon,
        Action Execute);

    private readonly HuperEngineService _engine;
    private readonly Action _openMenu;
    private IReadOnlyList<AppLaunchEntry> _cachedApps = [];
    private List<LauncherItem> _allItems = [];

    public AppLauncherWindow(HuperEngineService engine, Action openMenu)
    {
        _engine = engine;
        _openMenu = openMenu;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            FluentWindowHelper.EnableAcrylicSurface(this, _engine.Theme);
        };
    }

    public void ShowAndFocus()
    {
        if (_cachedApps.Count == 0)
        {
            _cachedApps = StartMenuAppScanner.ScanInstalledApps();
        }

        RebuildItems();
        TxtLauncherSearch.Text = string.Empty;
        ApplyFilter(string.Empty);

        Show();
        Activate();
        TxtLauncherSearch.Focus();
    }

    private void RebuildItems()
    {
        var items = new List<LauncherItem>
        {
            new("Меню: Летающие окна и настройки", "Добавить плавающие приложения, параметры (Alt + M)", "Меню", null, _openMenu)
        };

        foreach (var w in _engine.GetAllManagedWindows())
        {
            long hwnd = w.Hwnd;
            items.Add(new LauncherItem(
                w.Title,
                $"Стол {w.WorkspaceId} · {w.ProcessName}",
                "Окно",
                w.Icon,
                () => _engine.FocusAndRevealWindow((nint)hwnd)));
        }

        foreach (var app in _cachedApps)
        {
            string launch = app.LaunchPath;
            items.Add(new LauncherItem(
                app.Name,
                app.Subtitle,
                "Запуск",
                app.Icon,
                () => StartMenuAppScanner.Launch(launch)));
        }

        _allItems = items;
    }

    private void ApplyFilter(string query)
    {
        string q = query.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allItems.Take(40).ToList()
            : _allItems.Where(i =>
                i.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                i.Subtitle.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                .Take(40)
                .ToList();

        LstLauncherResults.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            LstLauncherResults.SelectedIndex = 0;
        }
    }

    private void TxtLauncherSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        ApplyFilter(TxtLauncherSearch.Text);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down && LstLauncherResults.Items.Count > 0)
        {
            LstLauncherResults.SelectedIndex = Math.Min(LstLauncherResults.Items.Count - 1, LstLauncherResults.SelectedIndex + 1);
            LstLauncherResults.ScrollIntoView(LstLauncherResults.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && LstLauncherResults.Items.Count > 0)
        {
            LstLauncherResults.SelectedIndex = Math.Max(0, LstLauncherResults.SelectedIndex - 1);
            LstLauncherResults.ScrollIntoView(LstLauncherResults.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelected();
            e.Handled = true;
        }
    }

    private void LstLauncherResults_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelected();

    private void ExecuteSelected()
    {
        if (LstLauncherResults.SelectedItem is LauncherItem item)
        {
            Hide();
            item.Execute();
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible)
        {
            Hide();
        }
    }
}
