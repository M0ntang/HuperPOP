using HuperPOP.Core.Config;
using HuperPOP.Core.Rules;
using Xunit;

namespace HuperPOP.Tests;

public sealed class WindowEligibilityTests
{
    [Fact]
    public void EvaluatesStandardResizableAppAsTile_AndHandlesChildHiddenOwnerNonMaxAndFloatingApps()
    {
        var config = new HuperConfig { FloatingApps = ["Telegram"] };

        var standard = new WindowCandidateInfo(
            Hwnd: 1,
            Title: "Visual Studio Code",
            ClassName: "Chrome_WidgetWin_1",
            ProcessName: "Code",
            IsVisible: true,
            IsCloaked: false,
            IsMinimized: false,
            IsToolWindow: false,
            IsTopMost: false,
            HasCaption: true,
            HasThickFrame: true,
            HasMaximizeBox: true,
            HasVisibleOwner: false,
            IsPopup: false,
            IsChildWindow: false,
            Width: 1200,
            Height: 800);

        Assert.Equal(EligibilityDecision.Tile, WindowEligibilityEvaluator.Evaluate(standard, config));

        // Child / internal Chrome host windows must always be ignored
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(standard with { IsChildWindow = true }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(standard with { Title = "Chrome Legacy Window" }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(standard with { ClassName = "Chrome_RenderWidgetHostHWND" }, config));

        // Cloaked and tool windows ignored
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(standard with { IsCloaked = true }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(standard with { IsToolWindow = true }, config));

        // Non-maximizable / fixed-size apps (e.g. AmneziaVPN) or visible owner dialogs float
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(standard with { HasMaximizeBox = false }, config));
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(standard with { HasVisibleOwner = true }, config));
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(standard with { ProcessName = "AmneziaVPN" }, config));
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(standard with { ProcessName = "Telegram" }, config));
    }

    [Fact]
    public void SandboxPrefix_IgnoresNonMatchingWindows()
    {
        var config = new HuperConfig { SandboxTitlePrefix = "HUPERPOP_E2E_" };
        var regular = new WindowCandidateInfo(1, "Notepad", "Notepad", "notepad", true, false, false, false, false, true, true, true, false, false, false, 800, 600);
        var sandboxed = regular with { Title = "HUPERPOP_E2E_Alpha" };

        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(regular, config));
        Assert.Equal(EligibilityDecision.Tile, WindowEligibilityEvaluator.Evaluate(sandboxed, config));
    }

    [Fact]
    public void EvaluatesTransientPopupsLayeredFlyoutsAndZoomPopupsAsIgnore_WhileKeepingCaptionedOwnedDialogsFloat()
    {
        var config = new HuperConfig();
        var baseWin = new WindowCandidateInfo(
            Hwnd: 10,
            Title: "Zoom Meeting Info",
            ClassName: "ZPContentViewWndClass",
            ProcessName: "Zoom",
            IsVisible: true,
            IsCloaked: false,
            IsMinimized: false,
            IsToolWindow: false,
            IsTopMost: true,
            HasCaption: false,
            HasThickFrame: false,
            HasMaximizeBox: false,
            HasVisibleOwner: true,
            IsPopup: true,
            IsChildWindow: false,
            Width: 420,
            Height: 360,
            IsLayered: true);

        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(baseWin, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(baseWin with { ClassName = "CustomFlyout", IsPopup = true, IsLayered = true }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(baseWin with { ClassName = "NormalWin", IsNoActivate = true, HasCaption = true, HasThickFrame = true }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(baseWin with { ClassName = "NormalWin", IsTransparent = true, HasCaption = true, HasThickFrame = true }, config));
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(baseWin with { ClassName = "NormalWin", IsPopup = false, IsLayered = false, HasVisibleOwner = true, HasCaption = false, HasThickFrame = false }, config));

        // Captioned or thick-frame owned dialogs must still float
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(baseWin with { ClassName = "#32770", IsPopup = true, IsLayered = false, HasCaption = true, HasVisibleOwner = true }, config));
    }
}
