using HuperPOP.Core.Animation;
using HuperPOP.Core.Config;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class SpringAnimatorTests
{
    [Fact]
    public void SpringAnimator_ConvergesToTargetAndSleeps()
    {
        var animator = new SpringAnimator();
        animator.SetScrollTarget(1, 953.0, 0.0, immediate: false);
        animator.SetWindowTarget(101, new RectPx(12, 12, 943, 938), immediate: true);
        animator.SetWindowTarget(101, new RectPx(965, 12, 943, 938), immediate: false);

        Assert.True(animator.IsAnimating);

        for (int i = 0; i < 120; i++)
        {
            animator.Step(1.0 / 60.0, AnimationMode.Spring, stiffness: 450.0, damping: 36.0);
        }

        Assert.False(animator.IsAnimating);
        Assert.Equal(953.0, animator.GetScroll(1).X, precision: 2);
        Assert.Equal(new RectPx(965, 12, 943, 938), animator.GetWindowCurrentRect(101));
    }

    [Fact]
    public void SpringAnimator_LargeDeltaTime_RemainsStableViaSubStepping()
    {
        var animator = new SpringAnimator();
        animator.SetScrollTarget(1, 0, 0, immediate: true);
        animator.SetScrollTarget(1, 1000, 0, immediate: false);

        animator.Step(0.25, AnimationMode.Spring, stiffness: 500.0, damping: 35.0);
        var pos = animator.GetScroll(1).X;

        Assert.True(double.IsFinite(pos));
        Assert.InRange(pos, 0.0, 1200.0);
    }

    [Fact]
    public void SpringAnimator_InstantMode_SnapsImmediatelyInSingleStep()
    {
        var animator = new SpringAnimator();
        animator.SetScrollTarget(1, 0, 0, immediate: true);
        animator.SetScrollTarget(1, 700, 200, immediate: false);

        animator.Step(0.016, AnimationMode.Instant, 450, 36);

        Assert.False(animator.IsAnimating);
        Assert.Equal(700, animator.GetScroll(1).X);
        Assert.Equal(200, animator.GetScroll(1).Y);
    }

    [Fact]
    public void SpringAnimator_ShiftWindowPosition_KeepsWidthAnimationSmoothDuringScroll()
    {
        var animator = new SpringAnimator();
        animator.SetWindowTarget(101, new RectPx(960, 0, 960, 1028), immediate: true);
        animator.SetWindowTarget(101, new RectPx(960, 0, 1920, 1028), immediate: false);

        animator.Step(1.0 / 60.0, AnimationMode.Spring, 450, 44);
        var beforeShift = animator.GetWindowCurrentRect(101)!.Value;
        Assert.InRange(beforeShift.Width, 970, 1910);

        animator.ShiftWindowPosition(101, -40, 0);
        var afterShift = animator.GetWindowCurrentRect(101)!.Value;
        Assert.Equal(beforeShift.X - 40, afterShift.X);
        Assert.Equal(beforeShift.Width, afterShift.Width);
    }

    [Fact]
    public void SpringAnimator_HigherMagnetStiffness_ConvergesFasterToSeam()
    {
        var slow = new SpringAnimator();
        var fast = new SpringAnimator();
        slow.SetScrollTarget(1, 0, 0, immediate: true);
        fast.SetScrollTarget(1, 0, 0, immediate: true);
        slow.SetScrollTarget(1, 140, 0, immediate: false);
        fast.SetScrollTarget(1, 140, 0, immediate: false);

        for (int i = 0; i < 6; i++)
        {
            slow.Step(1.0 / 60.0, AnimationMode.Spring, 450, 44, 130, 22.8);
            fast.Step(1.0 / 60.0, AnimationMode.Spring, 450, 44, 420, 2.0 * Math.Sqrt(420));
        }

        Assert.True(fast.GetScroll(1).X > slow.GetScroll(1).X);
    }

    [Fact]
    public void SpringAnimator_SnapSizeOnlyAndSnapWindowSizeToTarget_KeepPositionSpringSmooth()
    {
        var animator = new SpringAnimator();
        animator.SetWindowTarget(101, new RectPx(0, 0, 600, 500), immediate: true);
        animator.SetWindowTarget(101, new RectPx(500, 0, 1200, 900), immediate: false, snapSizeOnly: true);

        var rect = animator.GetWindowCurrentRect(101)!.Value;
        Assert.Equal(0, rect.X);
        Assert.Equal(1200, rect.Width);
        Assert.Equal(900, rect.Height);
        Assert.True(animator.IsAnimating);

        animator.SetWindowTarget(101, new RectPx(900, 0, 1600, 1000), immediate: false);
        animator.SnapWindowSizeToTarget(101);
        var snapped = animator.GetWindowCurrentRect(101)!.Value;
        Assert.Equal(1600, snapped.Width);
        Assert.Equal(1000, snapped.Height);
        Assert.Equal(0, snapped.X);
    }
}
