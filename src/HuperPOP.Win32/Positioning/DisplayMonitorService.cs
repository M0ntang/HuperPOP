using System.Runtime.InteropServices;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Positioning;

public sealed record MonitorSnapshot(
    string DeviceName,
    RectPx Bounds,
    RectPx WorkArea,
    bool IsPrimary);

public static class DisplayMonitorService
{
    public static MonitorSnapshot GetPrimaryMonitor()
    {
        var all = GetAllMonitors();
        return all.FirstOrDefault(m => m.IsPrimary)
            ?? all.FirstOrDefault()
            ?? new MonitorSnapshot("PRIMARY", new RectPx(0, 0, 1920, 1080), new RectPx(0, 0, 1920, 1032), true);
    }

    public static IReadOnlyList<MonitorSnapshot> GetAllMonitors()
    {
        var list = new List<MonitorSnapshot>();
        MonitorEnumProc callback = (nint hMonitor, nint _, ref RECT _, nint _) =>
        {
            var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (User32.GetMonitorInfoW(hMonitor, ref mi))
            {
                var bounds = new RectPx(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height);
                var work = new RectPx(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Width, mi.rcWork.Height);
                list.Add(new MonitorSnapshot(mi.szDevice, bounds, work, (mi.dwFlags & 1) != 0));
            }
            return true;
        };

        User32.EnumDisplayMonitors(0, 0, callback, 0);
        GC.KeepAlive(callback);
        return list;
    }
}
