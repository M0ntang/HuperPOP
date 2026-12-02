using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Launcher;

public sealed record AppLaunchEntry(
    string Name,
    string LaunchPath,
    string Subtitle,
    ImageSource? Icon);

public static class StartMenuAppScanner
{
    public static IReadOnlyList<AppLaunchEntry> ScanInstalledApps()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<AppLaunchEntry>();

        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (string.IsNullOrWhiteSpace(name) ||
                        name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Удалить", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!seen.Add(name))
                    {
                        continue;
                    }

                    entries.Add(new AppLaunchEntry(name, lnk, "Приложение", TryGetFileIcon(lnk)));
                }
            }
            catch
            {
                // Skip restricted subdirectories.
            }
        }

        // Add handy built-in Windows 11 quick apps if missing
        AddFallback(entries, seen, "Windows Terminal", "wt.exe", "Терминал");
        AddFallback(entries, seen, "PowerShell", "powershell.exe", "Командная строка");
        AddFallback(entries, seen, "Проводник", "explorer.exe", "Файлы");
        AddFallback(entries, seen, "Блокнот", "notepad.exe", "Редактор");

        return entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static bool Launch(string pathOrCommand)
    {
        try
        {
            Process.Start(new ProcessStartInfo(pathOrCommand) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AddFallback(List<AppLaunchEntry> list, HashSet<string> seen, string name, string cmd, string subtitle)
    {
        if (seen.Add(name))
        {
            list.Add(new AppLaunchEntry(name, cmd, subtitle, null));
        }
    }

    private static ImageSource? TryGetFileIcon(string path)
    {
        try
        {
            var shfi = new SHFILEINFOW();
            if (Shell32.SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), Shell32.SHGFI_ICON | Shell32.SHGFI_LARGEICON) == 0 ||
                shfi.hIcon == 0)
            {
                return null;
            }

            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(shfi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(24, 24));
                src.Freeze();
                return src;
            }
            finally
            {
                User32.DestroyIcon(shfi.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }
}
