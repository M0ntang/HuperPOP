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
}
