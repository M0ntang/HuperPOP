using HuperPOP.Core.Config;
using HuperPOP.Core.Primitives;

namespace HuperPOP.Core.Animation;

/// <summary>
/// Sub-stepped damped spring & Hyprland cubic-bezier interpolator for 120Hz+ window and scroll motion.
/// Sleeps at 0% CPU once all targets converge.
/// </summary>
public sealed class SpringAnimator
{
    private const double MaxSubStep = 1.0 / 240.0;
    private const double PosEpsilon = 0.5;
    private const double VelEpsilon = 2.0;
    private const double SizePosEpsilon = 4.0;
    private const double SizeVelEpsilon = 35.0;
    private const double ScrollPosEpsilon = 0.25;
    private const double ScrollVelEpsilon = 1.0;

    private sealed class ScrollAxisState
    {
        public double CurrentX;
        public double CurrentY;
        public double TargetX;
        public double TargetY;
        public double VelX;
        public double VelY;
    }

    private sealed class WindowAnimState
    {
        public RectF Current;
        public RectPx Target;
        public double Vx;
        public double Vy;
        public double Vw;
        public double Vh;
        public bool Active;
    }

    private readonly Dictionary<int, ScrollAxisState> _scrolls = [];
    private readonly Dictionary<nint, WindowAnimState> _windows = [];

    public bool IsAnimating { get; private set; }

    public void SetScrollTarget(int workspaceId, double targetX, double targetY, bool immediate)
    {
        if (!_scrolls.TryGetValue(workspaceId, out var state))
        {
            state = new ScrollAxisState
            {
                CurrentX = targetX,
                CurrentY = targetY,
                TargetX = targetX,
                TargetY = targetY
            };
            _scrolls[workspaceId] = state;
            return;
        }

        state.TargetX = targetX;
        state.TargetY = targetY;

        if (immediate)
        {
            state.CurrentX = targetX;
            state.CurrentY = targetY;
            state.VelX = 0;
            state.VelY = 0;
        }
        else if (Math.Abs(state.CurrentX - targetX) >= PosEpsilon || Math.Abs(state.CurrentY - targetY) >= PosEpsilon)
        {
            IsAnimating = true;
        }
    }

    public (double X, double Y) GetScroll(int workspaceId) =>
        _scrolls.TryGetValue(workspaceId, out var s) ? (s.CurrentX, s.CurrentY) : (0.0, 0.0);

    public void SetWindowTarget(nint hwnd, RectPx target, bool immediate, bool snapSizeOnly = false)
    {
        if (!_windows.TryGetValue(hwnd, out var state))
        {
            state = new WindowAnimState
            {
                Current = target.ToRectF(),
                Target = target,
                Active = false
            };
            _windows[hwnd] = state;
            return;
        }

        state.Target = target;
        if (immediate)
        {
            state.Current = target.ToRectF();
            state.Vx = state.Vy = state.Vw = state.Vh = 0;
            state.Active = false;
            return;
        }

        if (snapSizeOnly)
        {
            state.Current = state.Current with { Width = target.Width, Height = target.Height };
            state.Vw = state.Vh = 0;
            if (Math.Abs(state.Current.X - target.X) >= PosEpsilon ||
                Math.Abs(state.Current.Y - target.Y) >= PosEpsilon)
            {
                state.Active = true;
                IsAnimating = true;
            }
            return;
        }

        if (Math.Abs(state.Current.X - target.X) >= PosEpsilon ||
            Math.Abs(state.Current.Y - target.Y) >= PosEpsilon ||
            Math.Abs(state.Current.Width - target.Width) >= PosEpsilon ||
            Math.Abs(state.Current.Height - target.Height) >= PosEpsilon)
        {
            state.Active = true;
            IsAnimating = true;
        }
    }

    public void SnapWindowSizeToTarget(nint hwnd)
    {
        if (!_windows.TryGetValue(hwnd, out var state))
        {
            return;
        }

        state.Current = state.Current with { Width = state.Target.Width, Height = state.Target.Height };
        state.Vw = state.Vh = 0;
        if (Math.Abs(state.Current.X - state.Target.X) < PosEpsilon &&
            Math.Abs(state.Current.Y - state.Target.Y) < PosEpsilon)
        {
            state.Active = false;
        }
    }

    public RectPx? GetWindowCurrentRect(nint hwnd) =>
        _windows.TryGetValue(hwnd, out var s) ? s.Current.ToRoundedPx() : null;

    public void ShiftWindowPosition(nint hwnd, double dx, double dy)
    {
        if (!_windows.TryGetValue(hwnd, out var state) || (dx == 0 && dy == 0))
        {
            return;
        }

        state.Current = state.Current with { X = state.Current.X + dx, Y = state.Current.Y + dy };
        state.Target = new RectPx(
            (int)Math.Round(state.Target.X + dx),
            (int)Math.Round(state.Target.Y + dy),
            state.Target.Width,
            state.Target.Height);
    }

    public void RemoveWindow(nint hwnd) => _windows.Remove(hwnd);

    public void Step(double dtSeconds, AnimationMode mode, double stiffness, double damping) =>
        Step(dtSeconds, mode, stiffness, damping, stiffness, damping);

    public void Step(
        double dtSeconds,
        AnimationMode mode,
        double windowStiffness,
        double windowDamping,
        double scrollStiffness,
        double scrollDamping)
    {
        if (dtSeconds <= 0)
        {
            return;
        }

        if (mode == AnimationMode.Instant)
        {
            SnapAll();
            IsAnimating = false;
            return;
        }

        (double winK, double winC) = TuneConstants(mode, windowStiffness, windowDamping);
        (double scrK, double scrC) = TuneConstants(mode, scrollStiffness, scrollDamping);

        double clampedDt = Math.Min(dtSeconds, 0.25);
        int subSteps = Math.Max(1, (int)Math.Ceiling(clampedDt / MaxSubStep));
        double h = clampedDt / subSteps;

        bool anyActive = false;

        foreach (var s in _scrolls.Values)
        {
            bool xDone = StepScalar(ref s.CurrentX, ref s.VelX, s.TargetX, scrK, scrC, h, subSteps, ScrollPosEpsilon, ScrollVelEpsilon);
            bool yDone = StepScalar(ref s.CurrentY, ref s.VelY, s.TargetY, scrK, scrC, h, subSteps, ScrollPosEpsilon, ScrollVelEpsilon);
            if (!xDone || !yDone)
            {
                anyActive = true;
            }
        }

        foreach (var w in _windows.Values)
        {
            if (!w.Active)
            {
                continue;
            }

            double x = w.Current.X;
            double y = w.Current.Y;
            double width = w.Current.Width;
            double height = w.Current.Height;

            bool d1 = StepScalar(ref x, ref w.Vx, w.Target.X, winK, winC, h, subSteps, PosEpsilon, VelEpsilon);
            bool d2 = StepScalar(ref y, ref w.Vy, w.Target.Y, winK, winC, h, subSteps, PosEpsilon, VelEpsilon);
            bool d3 = StepScalar(ref width, ref w.Vw, w.Target.Width, winK, winC, h, subSteps, SizePosEpsilon, SizeVelEpsilon);
            bool d4 = StepScalar(ref height, ref w.Vh, w.Target.Height, winK, winC, h, subSteps, SizePosEpsilon, SizeVelEpsilon);

            w.Current = new RectF(x, y, Math.Max(1.0, width), Math.Max(1.0, height));
            w.Active = !(d1 && d2 && d3 && d4);
            if (w.Active)
            {
                anyActive = true;
            }
        }

        IsAnimating = anyActive;
    }

    private static (double K, double C) TuneConstants(AnimationMode mode, double stiffness, double damping) => mode switch
    {
        AnimationMode.Snappy => (stiffness * 1.6, damping * 1.28),
        AnimationMode.HyprBezier => (stiffness * 1.15, damping * 0.88),
        _ => (stiffness, damping)
    };

    private void SnapAll()
    {
        foreach (var s in _scrolls.Values)
        {
            s.CurrentX = s.TargetX;
            s.CurrentY = s.TargetY;
            s.VelX = 0;
            s.VelY = 0;
        }

        foreach (var w in _windows.Values)
        {
            w.Current = w.Target.ToRectF();
            w.Vx = w.Vy = w.Vw = w.Vh = 0;
            w.Active = false;
        }
    }

    private static bool StepScalar(
        ref double current,
        ref double velocity,
        double target,
        double k,
        double c,
        double h,
        int subSteps,
        double posEpsilon,
        double velEpsilon)
    {
        for (int i = 0; i < subSteps; i++)
        {
            double accel = k * (target - current) - c * velocity;
            velocity += accel * h;
            current += velocity * h;
        }

        if (Math.Abs(target - current) < posEpsilon && Math.Abs(velocity) < velEpsilon)
        {
            current = target;
            velocity = 0.0;
            return true;
        }

        return false;
    }
}
