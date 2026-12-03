using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Models;

public enum WorkspaceLayoutKind
{
    ScrollStrip,
    InfiniteCanvas2D,
    Dwindle,
    Monocle,
    Grid2x2
}

public enum WindowMode
{
    Tiled,
    Floating,
    Fullscreen,
    Scratchpad
}

public enum PlacementKind
{
    Visible,
    EdgeSlide,
    ParkedOffScreen
}

public sealed class ManagedWindow
{
    public nint Hwnd { get; }
    public string Title { get; set; }
    public string ProcessName { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public WindowMode Mode { get; set; }
    public WindowMode PreFullscreenMode { get; set; } = WindowMode.Tiled;
    public FrameInsets FrameInsets { get; set; }
    public bool IsPinned { get; set; }
    public bool IsManuallyFloated { get; set; }
    public bool IsManuallyTiled { get; set; }
    public bool IsFloatingMaximized { get; set; }
    public RectPx? PreMaximizeFloatingRect { get; set; }
    public RectPx? FloatingRect { get; set; }
    public RectPx? CanvasWorldRect { get; set; }
    public RectPx? LastVisibleRect { get; set; }

    public ManagedWindow(
        nint hwnd,
        string title,
        string processName,
        WindowMode mode,
        FrameInsets frameInsets)
    {
        Hwnd = hwnd;
        Title = title;
        ProcessName = processName;
        Mode = mode;
        FrameInsets = frameInsets;
    }
}

public sealed class StripColumn
{
    public double WidthFraction { get; set; }
    public bool IsMaximized { get; set; }
    public double PreMaximizeWidthFraction { get; set; } = 0.5;
    public List<nint> WindowHandles { get; }

    public StripColumn(double widthFraction, IEnumerable<nint>? handles = null)
    {
        WidthFraction = Math.Clamp(widthFraction, 0.2, 1.0);
        WindowHandles = handles is null ? [] : [.. handles];
    }
}

public sealed class WorkspaceState
{
    public int Id { get; }
    public string Name { get; set; }
    public WorkspaceLayoutKind LayoutKind { get; set; } = WorkspaceLayoutKind.ScrollStrip;
    public int VisibleColumnCount { get; set; } = 2;
    public List<StripColumn> Columns { get; } = [];
    public Dictionary<nint, ManagedWindow> Windows { get; } = [];
    public double ScrollX { get; set; }
    public double ScrollY { get; set; }
    public double TargetScrollX { get; set; }
    public double TargetScrollY { get; set; }
    public nint? FocusedHwnd { get; set; }

    public WorkspaceState(int id, string? name = null)
    {
        Id = id;
        Name = name ?? id.ToString();
    }
}

public sealed record WindowPlacementCommand(
    nint Hwnd,
    RectPx VisibleRect,
    FrameInsets Insets,
    PlacementKind Kind,
    bool IsFocused,
    WindowMode Mode = WindowMode.Tiled,
    bool IsMaximizedVisual = false,
    bool HideWhenParked = false)
{
    public RectPx SetWindowPosRect => Kind == PlacementKind.ParkedOffScreen
        ? VisibleRect
        : Insets.CompensateForSetWindowPos(VisibleRect);
}
