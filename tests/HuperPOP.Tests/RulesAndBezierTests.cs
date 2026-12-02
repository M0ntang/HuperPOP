using HuperPOP.Core.Animation;
using HuperPOP.Core.Config;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Core.Rules;
using HuperPOP.Core.Workspace;
using Xunit;

namespace HuperPOP.Tests;

public sealed class RulesAndBezierTests
{
    [Fact]
    public void WindowRules_RouteMatchingAppToDesignatedWorkspaceAndFloat()
    {
        var config = new HuperConfig
        {
            WindowRules =
            [
                new WindowRule("Discord", null, null, WindowRuleAction.Float, WorkspaceId: 4)
            ]
        };

        var info = new WindowCandidateInfo(
            1, "Discord", "Chrome_WidgetWin_1", "Discord",
            true, false, false, false, false, true, true, true, false, false, false, 1000, 700);

        Assert.Equal(EligibilityDecision.Float, WindowEligibilityEvaluator.Evaluate(info, config));
        Assert.Equal(4, WindowEligibilityEvaluator.FindRuleWorkspaceId(info, config));
    }

    [Fact]
    public void SpringAnimator_HyprBezierAndSnappy_ConvergeSmoothly()
    {
        var animator = new SpringAnimator();
        animator.SetScrollTarget(1, 0, 0, immediate: true);
        animator.SetScrollTarget(1, 500, 0, immediate: false);

        for (int i = 0; i < 120; i++)
        {
            animator.Step(1.0 / 60.0, AnimationMode.HyprBezier, 450, 36);
        }
        Assert.False(animator.IsAnimating);
        Assert.Equal(500.0, animator.GetScroll(1).X, precision: 1);

        animator.SetScrollTarget(1, 1000, 0, immediate: false);
        for (int i = 0; i < 120; i++)
        {
            animator.Step(1.0 / 60.0, AnimationMode.Snappy, 450, 36);
        }
        Assert.False(animator.IsAnimating);
        Assert.Equal(1000.0, animator.GetScroll(1).X, precision: 1);
    }

    [Fact]
    public void UpdateCanvasWorldRect_UpdatesWindowWorldCoordinates()
    {
        var mgr = new WorkspaceManager(new HuperConfig(), new RectPx(0, 0, 1920, 1028), new RectPx(0, 0, 1920, 1080));
        mgr.SetLayoutMode(WorkspaceLayoutKind.InfiniteCanvas2D);
        mgr.AdoptWindow(1, "A", "App", WindowMode.Tiled, FrameInsets.Zero);

        var moved = new RectPx(400, 200, 800, 600);
        mgr.UpdateCanvasWorldRect(1, moved);

        var p = mgr.ComputeTargetPlacements().Single(x => x.Hwnd == 1);
        Assert.Equal(moved, p.VisibleRect);
    }
}
