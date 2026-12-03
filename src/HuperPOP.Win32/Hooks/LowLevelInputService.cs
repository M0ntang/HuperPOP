using System.Runtime.InteropServices;
using System.Threading.Channels;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Native;

namespace HuperPOP.Win32.Hooks;

public enum InputCommandKind
{
    SwitchWorkspace,
    MoveToWorkspace,
    WorkspaceHistoryBack,
    WorkspaceHistoryForward,
    ScrollStripPixels,
    ScrollStripSnap,
    PanCanvas,
    FocusDirection,
    MoveWindowDirection,
    ConsumeOrExpelRight,
    CycleColumnWidth,
    SetColumnPreset,
    ToggleMaximizeColumn,
    CenterColumn,
    ToggleFloating,
    ToggleFullscreen,
    TogglePin,
    CycleLayout,
    SetInfiniteCanvasLayout,
    ToggleScratchpad,
    MoveToScratchpad,
    ToggleLauncher,
    ToggleOverview,
    ToggleMenu,
    HoverPoint,
    LaunchTerminal,
    ExitWm,
    DragBegin,
    DragDelta,
    DragEnd
}

public enum DragMode
{
    MoveOrSwap,
    Resize,
    Pan2D
}

public sealed record InputCommand(
    InputCommandKind Kind,
    int IntArg = 0,
    double DoubleX = 0,
    double DoubleY = 0,
    Direction Direction = Direction.Left,
    DragMode DragMode = DragMode.MoveOrSwap);

/// <summary>
/// Dedicated high-priority thread running WH_KEYBOARD_LL and WH_MOUSE_LL hooks.
/// Dispatches commands through an unbounded Channel so hook callbacks never stall Windows input.
/// </summary>
public sealed class LowLevelInputService : IDisposable
{
    private const int VkShift = 0x10;
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;
    private const int VkSpace = 0x20;
    private const int VkReturn = 0x0D;
    private const int VkLeft = 0x25;
    private const int VkUp = 0x26;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;
    private const int VkOemComma = 0xBC;
    private const int VkOemOpenBrackets = 0xDB;
    private const int VkOemCloseBrackets = 0xDD;

    private readonly LowLevelHookProc _kbdProc;
    private readonly LowLevelHookProc _mouseProc;
    private readonly Action<InputCommand> _onCommand;
    private readonly Func<int> _getWheelStepPx;
    private readonly Channel<InputCommand> _dispatchChannel = Channel.CreateUnbounded<InputCommand>();
    private readonly CancellationTokenSource _cts = new();

    private Thread? _hookThread;
    private Task? _consumerTask;
    private uint _hookThreadId;
    private nint _kbdHook;
    private nint _mouseHook;
    private volatile bool _running;
    private bool _lShiftDown;
    private bool _rShiftDown;
    private bool _lCtrlDown;
    private bool _rCtrlDown;
    private bool _lAltDown;
    private bool _rAltDown;
    private bool _floatSpaceHeld;
    private bool _swallowNextSpaceUp;
    private bool _ctrlShiftConsumedByCombo;
    private bool _altConsumedByCombo;
    private bool _swallowNextXButtonUp;
    private int _wheelDeltaAccum;
    private long _lastWheelTickMs;
    private DragMode? _activeDrag;
    private POINT _lastDragPoint;
    private long _lastHoverTickMs;

    public LowLevelInputService(Action<InputCommand> onCommand, Func<int> getWheelStepPx)
    {
        _onCommand = onCommand ?? throw new ArgumentNullException(nameof(onCommand));
        _getWheelStepPx = getWheelStepPx ?? throw new ArgumentNullException(nameof(getWheelStepPx));
        _kbdProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        _consumerTask = Task.Run(ConsumeCommandsAsync);

        var ready = new ManualResetEventSlim(false);
        _hookThread = new Thread(() =>
        {
            _hookThreadId = User32.GetCurrentThreadId();
            nint hMod = User32.GetModuleHandleW(null);
            _kbdHook = User32.SetWindowsHookExW(Win32Constants.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
            _mouseHook = User32.SetWindowsHookExW(Win32Constants.WH_MOUSE_LL, _mouseProc, hMod, 0);
            ready.Set();

            while (User32.GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                User32.TranslateMessage(ref msg);
                User32.DispatchMessageW(ref msg);
            }

            if (_kbdHook != 0) User32.UnhookWindowsHookEx(_kbdHook);
            if (_mouseHook != 0) User32.UnhookWindowsHookEx(_mouseHook);
            _kbdHook = 0;
            _mouseHook = 0;
        })
        {
            IsBackground = true,
            Name = "HuperPOP.InputHookThread",
            Priority = ThreadPriority.Highest
        };

        _hookThread.Start();
        ready.Wait();
    }

    private async Task ConsumeCommandsAsync()
    {
        try
        {
            await foreach (var cmd in _dispatchChannel.Reader.ReadAllAsync(_cts.Token))
            {
                try
                {
                    _onCommand(cmd);
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Enqueue(InputCommand cmd) => _dispatchChannel.Writer.TryWrite(cmd);

    private bool IsAltPressed() =>
        _lAltDown || _rAltDown ||
        (User32.GetAsyncKeyState(VkMenu) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkLMenu) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkRMenu) & 0x8000) != 0;

    private bool IsCtrlPressed() =>
        _lCtrlDown || _rCtrlDown ||
        (User32.GetAsyncKeyState(VkControl) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkLControl) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkRControl) & 0x8000) != 0;

    private bool IsShiftPressed() =>
        _lShiftDown || _rShiftDown ||
        (User32.GetAsyncKeyState(VkShift) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkLShift) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkRShift) & 0x8000) != 0;

    private static bool IsWinPressed() =>
        (User32.GetAsyncKeyState(VkLWin) & 0x8000) != 0 ||
        (User32.GetAsyncKeyState(VkRWin) & 0x8000) != 0;

    private void UpdateModifierState(int vk, bool isKeyDown, bool isKeyUp)
    {
        bool pressed = isKeyDown && !isKeyUp;
        switch (vk)
        {
            case VkLShift: _lShiftDown = pressed; break;
            case VkRShift: _rShiftDown = pressed; break;
            case VkShift: _lShiftDown = pressed; break;
            case VkLControl: _lCtrlDown = pressed; break;
            case VkRControl: _rCtrlDown = pressed; break;
            case VkControl: _lCtrlDown = pressed; break;
            case VkLMenu: _lAltDown = pressed; break;
            case VkRMenu: _rAltDown = pressed; break;
            case VkMenu: _lAltDown = pressed; break;
        }
    }

    private nint KeyboardHookCallback(int nCode, nuint wParam, nint lParam)
    {
        if (nCode < 0)
        {
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        if ((kb.flags & Win32Constants.LLKHF_INJECTED) != 0)
        {
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        uint msg = (uint)wParam;
        bool isKeyDown = msg == Win32Constants.WM_KEYDOWN || msg == Win32Constants.WM_SYSKEYDOWN;
        bool isKeyUp = msg == Win32Constants.WM_KEYUP || msg == Win32Constants.WM_SYSKEYUP;
        int vk = (int)kb.vkCode;

        UpdateModifierState(vk, isKeyDown, isKeyUp);

        if (isKeyUp && vk == VkSpace && _swallowNextSpaceUp)
        {
            _floatSpaceHeld = false;
            _swallowNextSpaceUp = false;
            return 1;
        }

        if (isKeyUp && (vk == VkLMenu || vk == VkRMenu || vk == VkMenu))
        {
            if (_altConsumedByCombo)
            {
                _altConsumedByCombo = false;
                User32.keybd_event(0xFF, 0, 0, 0);
                User32.keybd_event(0xFF, 0, Win32Constants.KEYEVENTF_KEYUP, 0);
            }
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        if (isKeyUp && _ctrlShiftConsumedByCombo &&
            (vk == VkLControl || vk == VkRControl || vk == VkControl ||
             vk == VkLShift || vk == VkRShift || vk == VkShift))
        {
            _ctrlShiftConsumedByCombo = false;
            User32.keybd_event(0xFF, 0, 0, 0);
            User32.keybd_event(0xFF, 0, Win32Constants.KEYEVENTF_KEYUP, 0);
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        if (!isKeyDown || IsWinPressed())
        {
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        bool alt = IsAltPressed();
        bool ctrl = IsCtrlPressed();
        bool shift = IsShiftPressed();

        // Ctrl + Shift + Space (or Alt + Shift + Space) -> Immediate Toggle Floating (no popup menu!)
        if (((ctrl && shift && !alt) || (alt && shift && !ctrl)) && vk == VkSpace)
        {
            if (!_floatSpaceHeld)
            {
                _floatSpaceHeld = true;
                _swallowNextSpaceUp = true;
                if (ctrl && shift) _ctrlShiftConsumedByCombo = true;
                if (alt) _altConsumedByCombo = true;
                Enqueue(new InputCommand(InputCommandKind.ToggleFloating));
            }
            return 1;
        }

        // Ctrl + Alt + 1..4 -> Column count (1..3) or 2x2 Grid (4)
        if (ctrl && alt && !shift && vk >= '1' && vk <= '4')
        {
            _altConsumedByCombo = true;
            Enqueue(new InputCommand(InputCommandKind.SetColumnPreset, IntArg: vk - '0'));
            return 1;
        }

        if (!alt || ctrl)
        {
            return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        InputCommand? cmd = ResolveAltKeyCombo(vk, shift);
        if (cmd is not null)
        {
            _altConsumedByCombo = true;
            Enqueue(cmd);
            return 1;
        }

        return User32.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    private nint MouseHookCallback(int nCode, nuint wParam, nint lParam)
    {
        if (nCode < 0)
        {
            return User32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        uint msg = (uint)wParam;
        bool altOnly = IsAltPressed() && !IsCtrlPressed() && !IsWinPressed();

        // Alt + Mouse Back/Forward (XBUTTON1 / XBUTTON2) -> MRU Workspace History Back/Forward
        if (msg == Win32Constants.WM_XBUTTONDOWN && altOnly)
        {
            ushort xbtn = (ushort)((ms.mouseData >> 16) & 0xFFFF);
            if (xbtn == Win32Constants.XBUTTON1 || xbtn == Win32Constants.XBUTTON2)
            {
                _altConsumedByCombo = true;
                _swallowNextXButtonUp = true;
                Enqueue(new InputCommand(xbtn == Win32Constants.XBUTTON1
                    ? InputCommandKind.WorkspaceHistoryBack
                    : InputCommandKind.WorkspaceHistoryForward));
                return 1;
            }
        }
        if (msg == Win32Constants.WM_XBUTTONUP && _swallowNextXButtonUp)
        {
            _swallowNextXButtonUp = false;
            return 1;
        }

        if ((msg == Win32Constants.WM_MOUSEWHEEL || msg == Win32Constants.WM_MOUSEHWHEEL) && altOnly)
        {
            short wheelDelta = (short)((ms.mouseData >> 16) & 0xFFFF);
            _altConsumedByCombo = true;

            if (msg == Win32Constants.WM_MOUSEWHEEL && IsShiftPressed())
            {
                double notches = -wheelDelta / 120.0;
                Enqueue(new InputCommand(InputCommandKind.PanCanvas, DoubleX: 0, DoubleY: notches * _getWheelStepPx()));
            }
            else
            {
                int signedDelta = msg == Win32Constants.WM_MOUSEWHEEL ? -wheelDelta : wheelDelta;
                long now = Environment.TickCount64;
                if (now - _lastWheelTickMs > 350 || (_wheelDeltaAccum != 0 && Math.Sign(_wheelDeltaAccum) != Math.Sign(signedDelta)))
                {
                    _wheelDeltaAccum = 0;
                }
                _lastWheelTickMs = now;
                _wheelDeltaAccum += signedDelta;

                int steps = _wheelDeltaAccum / 120;
                if (steps != 0)
                {
                    _wheelDeltaAccum -= steps * 120;
                    Enqueue(new InputCommand(InputCommandKind.ScrollStripSnap, IntArg: steps));
                }
            }
            return 1;
        }

        if (altOnly && _activeDrag is null &&
            (msg == Win32Constants.WM_LBUTTONDOWN || msg == Win32Constants.WM_RBUTTONDOWN || msg == Win32Constants.WM_MBUTTONDOWN))
        {
            _activeDrag = msg switch
            {
                Win32Constants.WM_LBUTTONDOWN => DragMode.MoveOrSwap,
                Win32Constants.WM_RBUTTONDOWN => DragMode.Resize,
                _ => DragMode.Pan2D
            };
            _lastDragPoint = ms.pt;
            _altConsumedByCombo = true;
            Enqueue(new InputCommand(InputCommandKind.DragBegin, DoubleX: ms.pt.X, DoubleY: ms.pt.Y, DragMode: _activeDrag.Value));
            return 1;
        }

        if (_activeDrag is { } mode)
        {
            if (msg == Win32Constants.WM_MOUSEMOVE)
            {
                int dx = ms.pt.X - _lastDragPoint.X;
                int dy = ms.pt.Y - _lastDragPoint.Y;
                _lastDragPoint = ms.pt;
                if (dx != 0 || dy != 0)
                {
                    Enqueue(new InputCommand(InputCommandKind.DragDelta, DoubleX: dx, DoubleY: dy, DragMode: mode));
                }
                return User32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (msg == Win32Constants.WM_LBUTTONUP || msg == Win32Constants.WM_RBUTTONUP || msg == Win32Constants.WM_MBUTTONUP)
            {
                _activeDrag = null;
                Enqueue(new InputCommand(InputCommandKind.DragEnd, DragMode: mode));
                return 1;
            }
        }
        else if (msg == Win32Constants.WM_MOUSEMOVE && !IsAltPressed())
        {
            long now = Environment.TickCount64;
            if (now - _lastHoverTickMs >= 35)
            {
                _lastHoverTickMs = now;
                Enqueue(new InputCommand(InputCommandKind.HoverPoint, DoubleX: ms.pt.X, DoubleY: ms.pt.Y));
            }
        }

        return User32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static InputCommand? ResolveAltKeyCombo(int vk, bool shift)
    {
        if (vk >= '1' && vk <= '9')
        {
            int ws = vk - '0';
            return new InputCommand(shift ? InputCommandKind.MoveToWorkspace : InputCommandKind.SwitchWorkspace, IntArg: ws);
        }

        return vk switch
        {
            VkSpace when !shift => new InputCommand(InputCommandKind.ToggleLauncher),
            VkReturn => new InputCommand(InputCommandKind.LaunchTerminal),
            'M' or VkOemComma => new InputCommand(InputCommandKind.ToggleMenu),
            'O' => new InputCommand(InputCommandKind.ToggleOverview),
            'S' => new InputCommand(shift ? InputCommandKind.MoveToScratchpad : InputCommandKind.ToggleScratchpad),
            'Q' when shift => new InputCommand(InputCommandKind.ExitWm), // Alt+Q intentionally removed
            'F' => new InputCommand(shift ? InputCommandKind.ToggleFullscreen : InputCommandKind.ToggleMaximizeColumn),
            'V' => new InputCommand(InputCommandKind.ToggleFloating),
            'P' => new InputCommand(InputCommandKind.TogglePin),
            'R' => new InputCommand(InputCommandKind.CycleColumnWidth),
            'T' => new InputCommand(InputCommandKind.CycleLayout),
            'I' => new InputCommand(InputCommandKind.SetInfiniteCanvasLayout),
            'C' => new InputCommand(InputCommandKind.CenterColumn),
            VkOemOpenBrackets or VkOemCloseBrackets => new InputCommand(InputCommandKind.ConsumeOrExpelRight),
            VkLeft or 'H' => new InputCommand(shift ? InputCommandKind.MoveWindowDirection : InputCommandKind.FocusDirection, Direction: Direction.Left),
            VkRight or 'L' => new InputCommand(shift ? InputCommandKind.MoveWindowDirection : InputCommandKind.FocusDirection, Direction: Direction.Right),
            VkUp or 'K' => new InputCommand(shift ? InputCommandKind.MoveWindowDirection : InputCommandKind.FocusDirection, Direction: Direction.Up),
            VkDown or 'J' => new InputCommand(shift ? InputCommandKind.MoveWindowDirection : InputCommandKind.FocusDirection, Direction: Direction.Down),
            _ => null
        };
    }

    public void Dispose()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _dispatchChannel.Writer.TryComplete();
        _cts.Cancel();
        if (_hookThreadId != 0)
        {
            User32.PostThreadMessageW(_hookThreadId, Win32Constants.WM_QUIT, 0, 0);
        }
        _hookThread?.Join(1000);
        _cts.Dispose();
        GC.KeepAlive(_kbdProc);
        GC.KeepAlive(_mouseProc);
    }
}
