using HuperPOP.Core.Config;
using HuperPOP.Core.Rules;
using Xunit;

namespace HuperPOP.Tests;

public sealed class WindowEligibilityTests
{
    [Fact]
    public void EvaluatesStandardAppAsTile_AndToolOrCloakedOrPopupAsIgnoreOrFloat()
    {
        var config = new HuperConfig();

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
            HasOwner: false,
            IsPopup: false,
            Width: 1200,
            Height: 800);

        Assert.Equal(EligibilityDecision.Tile, WindowEligibilityEvaluator.Evaluate(standard, config));

        var cloaked = standard with { IsCloaked = true };
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(cloaked, config));

        var tool = standard with { IsToolWindow = true };
        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(tool, config));

        var dialog = standard with { HasOwner = true, HasThickFrame = false };
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(dialog, config));

        var taskMgr = standard with { ProcessName = "Taskmgr" };
        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(taskMgr, config));
    }

    [Fact]
    public void SandboxPrefix_IgnoresNonMatchingWindows()
    {
        var config = new HuperConfig { SandboxTitlePrefix = "HUPERPOP_E2E_" };
        var regular = new WindowCandidateInfo(1, "Notepad", "Notepad", "notepad", true, false, false, false, false, true, true, false, false, 800, 600);
        var sandboxed = regular with { Title = "HUPERPOP_E2E_Alpha" };

        Assert.Equal(EligibilityDecision.Ignore, WindowEligibilityEvaluator.Evaluate(regular, config));
        Assert.Equal(EligibilityDecision.Tile, WindowEligibilityEvaluator.Evaluate(sandboxed, config));
    }
}
