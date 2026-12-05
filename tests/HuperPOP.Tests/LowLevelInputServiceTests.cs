using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Hooks;
using HuperPOP.Win32.Native;
using Xunit;

namespace HuperPOP.Tests;

public sealed class LowLevelInputServiceTests
{
    private const int VkLeft = 0x25;
    private const int VkRight = 0x27;
    private const int VkBrowserBack = 0xA6;
    private const int VkBrowserForward = 0xA7;

    [Fact]
    public void ResolveMouseXButtonCombo_MatchesLeftRightArrowBehaviorWithAndWithoutShift()
    {
        var xBackFocus = LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON1, alt: true, ctrl: false, shift: false, win: false);
        var keyLeftFocus = LowLevelInputService.ResolveAltKeyCombo(VkLeft, shift: false);
        Assert.Equal(keyLeftFocus, xBackFocus);
        Assert.Equal(new InputCommand(InputCommandKind.FocusDirection, Direction: Direction.Left), xBackFocus);

        var xFwdFocus = LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON2, alt: true, ctrl: false, shift: false, win: false);
        var keyRightFocus = LowLevelInputService.ResolveAltKeyCombo(VkRight, shift: false);
        Assert.Equal(keyRightFocus, xFwdFocus);
        Assert.Equal(new InputCommand(InputCommandKind.FocusDirection, Direction: Direction.Right), xFwdFocus);

        var xBackMove = LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON1, alt: true, ctrl: false, shift: true, win: false);
        var keyLeftMove = LowLevelInputService.ResolveAltKeyCombo(VkLeft, shift: true);
        Assert.Equal(keyLeftMove, xBackMove);
        Assert.Equal(new InputCommand(InputCommandKind.MoveWindowDirection, Direction: Direction.Left), xBackMove);

        var xFwdMove = LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON2, alt: true, ctrl: false, shift: true, win: false);
        var keyRightMove = LowLevelInputService.ResolveAltKeyCombo(VkRight, shift: true);
        Assert.Equal(keyRightMove, xFwdMove);
        Assert.Equal(new InputCommand(InputCommandKind.MoveWindowDirection, Direction: Direction.Right), xFwdMove);
    }

    [Fact]
    public void ResolveMouseXButtonCombo_RequiresAltWithoutCtrlOrWin()
    {
        Assert.Null(LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON1, alt: false, ctrl: false, shift: false, win: false));
        Assert.Null(LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON2, alt: false, ctrl: false, shift: true, win: false));
        Assert.Null(LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON1, alt: true, ctrl: true, shift: true, win: false));
        Assert.Null(LowLevelInputService.ResolveMouseXButtonCombo(Win32Constants.XBUTTON2, alt: true, ctrl: false, shift: true, win: true));
    }

    [Fact]
    public void ResolveAltKeyCombo_MapsBrowserBackForwardIdenticallyToLeftRightArrows()
    {
        Assert.Equal(
            LowLevelInputService.ResolveAltKeyCombo(VkLeft, shift: false),
            LowLevelInputService.ResolveAltKeyCombo(VkBrowserBack, shift: false));
        Assert.Equal(
            LowLevelInputService.ResolveAltKeyCombo(VkRight, shift: false),
            LowLevelInputService.ResolveAltKeyCombo(VkBrowserForward, shift: false));
        Assert.Equal(
            LowLevelInputService.ResolveAltKeyCombo(VkLeft, shift: true),
            LowLevelInputService.ResolveAltKeyCombo(VkBrowserBack, shift: true));
        Assert.Equal(
            LowLevelInputService.ResolveAltKeyCombo(VkRight, shift: true),
            LowLevelInputService.ResolveAltKeyCombo(VkBrowserForward, shift: true));
    }

    [Fact]
    public void TryConsumeSwallowedXButtonUp_TracksEachSideButtonBitIndependently()
    {
        ushort mask = (ushort)(Win32Constants.XBUTTON1 | Win32Constants.XBUTTON2);

        Assert.True(LowLevelInputService.TryConsumeSwallowedXButtonUp(ref mask, Win32Constants.XBUTTON1));
        Assert.Equal(Win32Constants.XBUTTON2, mask);

        Assert.False(LowLevelInputService.TryConsumeSwallowedXButtonUp(ref mask, Win32Constants.XBUTTON1));
        Assert.Equal(Win32Constants.XBUTTON2, mask);

        Assert.True(LowLevelInputService.TryConsumeSwallowedXButtonUp(ref mask, Win32Constants.XBUTTON2));
        Assert.Equal((ushort)0, mask);
    }
}
