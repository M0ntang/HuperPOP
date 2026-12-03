using System.IO;
using System.Text.Json;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Appearance;
using HuperPOP.Win32.Native;
using HuperPOP.Win32.Positioning;

namespace HuperPOP.Win32.Safety;

/// <summary>
/// Persists managed/parked HWNDs on disk so any parked or off-screen windows can be
/// safely restored onto the visible WorkArea on exit or after an unexpected termination.
/// </summary>
public sealed class WindowRescueGuard
{
    private readonly string _stateFilePath;
    private readonly HashSet<long> _trackedHwnds = [];
    private readonly object _lock = new();

    public WindowRescueGuard(string? stateFilePath = null)
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HuperPOP");
        Directory.CreateDirectory(dir);
        _stateFilePath = stateFilePath ?? Path.Combine(dir, "session-hwnds.json");
    }

    public void RecordTrackedHwnds(IEnumerable<nint> hwnds)
    {
        lock (_lock)
        {
            bool changed = false;
            foreach (nint h in hwnds)
            {
                if (_trackedHwnds.Add((long)h))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                SaveLocked();
            }
        }
    }

    public void RescueOrphanedWindowsFromPreviousSession(RectPx workArea, RectPx monitorBounds)
    {
        if (!File.Exists(_stateFilePath))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(_stateFilePath);
            var previous = JsonSerializer.Deserialize<List<long>>(json);
            if (previous is { Count: > 0 })
            {
                RestoreHwndsToWorkArea(previous.Select(v => (nint)v), workArea, monitorBounds, onlyIfOffScreen: true);
            }
            File.Delete(_stateFilePath);
        }
        catch
        {
            // Non-fatal: continue startup cleanly.
        }
    }

    public void RestoreAllTrackedWindows(RectPx workArea, RectPx monitorBounds)
    {
        List<nint> hwnds;
        lock (_lock)
        {
            hwnds = _trackedHwnds.Select(v => (nint)v).ToList();
            _trackedHwnds.Clear();
            try
            {
                if (File.Exists(_stateFilePath))
                {
                    File.Delete(_stateFilePath);
                }
            }
            catch
            {
            }
        }

        RestoreHwndsToWorkArea(hwnds, workArea, monitorBounds, onlyIfOffScreen: false);
    }

    public static int RestoreHwndsToWorkArea(
        IEnumerable<nint> hwnds,
        RectPx workArea,
        RectPx monitorBounds,
        bool onlyIfOffScreen)
    {
        int restored = 0;
        int offset = 0;
        const uint flags =
            Win32Constants.SWP_NOZORDER |
            Win32Constants.SWP_NOACTIVATE |
            Win32Constants.SWP_NOOWNERZORDER |
            Win32Constants.SWP_ASYNCWINDOWPOS;

        foreach (nint hwnd in hwnds)
        {
            if (!User32.IsWindow(hwnd))
            {
                continue;
            }

            DwmFluentStyler.ResetWindowBorderColor(hwnd);
            DwmFluentStyler.ResetWindowCornerPreference(hwnd);
            if (!User32.IsWindowVisible(hwnd))
            {
                User32.ShowWindow(hwnd, Win32Constants.SW_SHOWNOACTIVATE);
            }
            User32.SetWindowPos(
                hwnd,
                -2, // HWND_NOTOPMOST
                0, 0, 0, 0,
                Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE | Win32Constants.SWP_NOOWNERZORDER);

            if (!User32.GetWindowRect(hwnd, out RECT wr))
            {
                continue;
            }

            bool offScreen =
                wr.Right <= monitorBounds.X + 40 ||
                wr.Left >= monitorBounds.Right - 40 ||
                wr.Bottom <= monitorBounds.Y + 40 ||
                wr.Top >= monitorBounds.Bottom - 40;

            if (onlyIfOffScreen && !offScreen)
            {
                continue;
            }

            if (offScreen)
            {
                int w = Math.Clamp(wr.Width > 200 ? wr.Width : workArea.Width / 2, 480, workArea.Width - 40);
                int h = Math.Clamp(wr.Height > 200 ? wr.Height : workArea.Height - 60, 360, workArea.Height - 40);
                int x = workArea.X + 24 + ((offset * 32) % Math.Max(64, workArea.Width - w - 48));
                int y = workArea.Y + 24 + ((offset * 24) % Math.Max(64, workArea.Height - h - 48));
                User32.SetWindowPos(hwnd, 0, x, y, w, h, flags);
                restored++;
                offset++;
            }
        }

        return restored;
    }

    private void SaveLocked()
    {
        try
        {
            string json = JsonSerializer.Serialize(_trackedHwnds.ToList());
            File.WriteAllText(_stateFilePath, json);
        }
        catch
        {
        }
    }
}
