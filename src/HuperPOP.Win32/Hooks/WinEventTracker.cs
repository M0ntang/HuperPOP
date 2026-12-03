using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Hooks;

public enum WindowLifecycleEventKind
{
    ShownOrCreated,
    Destroyed,
    Hidden,
    ForegroundChanged,
    Minimized,
    Restored,
    MoveSizeStarted,
    MoveSizeEnded,
    LocationChanged,
    TitleChanged
}

public sealed record WindowLifecycleEvent(WindowLifecycleEventKind Kind, nint Hwnd);

/// <summary>
/// Tracks top-level Win32 window lifecycle and live resize events via SetWinEventHook.
/// Keeps hook delegates pinned in instance fields so GC never collects them.
/// </summary>
public sealed class WinEventTracker : IDisposable
{
    private readonly WinEventDelegate _winEventProc;
    private readonly List<nint> _hooks = [];
    private readonly Action<WindowLifecycleEvent> _onEvent;
    private bool _disposed;

    public WinEventTracker(Action<WindowLifecycleEvent> onEvent)
    {
        _onEvent = onEvent ?? throw new ArgumentNullException(nameof(onEvent));
        _winEventProc = OnWinEvent;
    }

    public void Start()
    {
        if (_hooks.Count > 0)
        {
            return;
        }

        uint flags = Win32Constants.WINEVENT_OUTOFCONTEXT | Win32Constants.WINEVENT_SKIPOWNPROCESS;
        AddHook(Win32Constants.EVENT_SYSTEM_FOREGROUND, Win32Constants.EVENT_SYSTEM_FOREGROUND, flags);
        AddHook(Win32Constants.EVENT_SYSTEM_MOVESIZESTART, Win32Constants.EVENT_SYSTEM_MOVESIZEEND, flags);
        AddHook(Win32Constants.EVENT_SYSTEM_MINIMIZESTART, Win32Constants.EVENT_SYSTEM_MINIMIZEEND, flags);
        AddHook(Win32Constants.EVENT_OBJECT_DESTROY, Win32Constants.EVENT_OBJECT_NAMECHANGE, flags);
        AddHook(Win32Constants.EVENT_OBJECT_CLOAKED, Win32Constants.EVENT_OBJECT_UNCLOAKED, flags);
    }

    private void AddHook(uint minEvent, uint maxEvent, uint flags)
    {
        nint h = User32.SetWinEventHook(minEvent, maxEvent, 0, _winEventProc, 0, 0, flags);
        if (h != 0)
        {
            _hooks.Add(h);
        }
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == 0 || idObject != 0 || idChild != 0)
        {
            return;
        }

        WindowLifecycleEventKind? kind = eventType switch
        {
            Win32Constants.EVENT_OBJECT_SHOW or Win32Constants.EVENT_OBJECT_UNCLOAKED => WindowLifecycleEventKind.ShownOrCreated,
            Win32Constants.EVENT_OBJECT_DESTROY => WindowLifecycleEventKind.Destroyed,
            Win32Constants.EVENT_OBJECT_HIDE or Win32Constants.EVENT_OBJECT_CLOAKED => WindowLifecycleEventKind.Hidden,
            Win32Constants.EVENT_SYSTEM_FOREGROUND => WindowLifecycleEventKind.ForegroundChanged,
            Win32Constants.EVENT_SYSTEM_MINIMIZESTART => WindowLifecycleEventKind.Minimized,
            Win32Constants.EVENT_SYSTEM_MINIMIZEEND => WindowLifecycleEventKind.Restored,
            Win32Constants.EVENT_SYSTEM_MOVESIZESTART => WindowLifecycleEventKind.MoveSizeStarted,
            Win32Constants.EVENT_SYSTEM_MOVESIZEEND => WindowLifecycleEventKind.MoveSizeEnded,
            Win32Constants.EVENT_OBJECT_LOCATIONCHANGE => WindowLifecycleEventKind.LocationChanged,
            Win32Constants.EVENT_OBJECT_NAMECHANGE => WindowLifecycleEventKind.TitleChanged,
            _ => null
        };

        if (kind is { } k)
        {
            _onEvent(new WindowLifecycleEvent(k, hwnd));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        foreach (nint h in _hooks)
        {
            User32.UnhookWinEvent(h);
        }
        _hooks.Clear();
        GC.KeepAlive(_winEventProc);
    }
}
