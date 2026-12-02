namespace HuperPOP.Core.Primitives;

public enum Direction
{
    Left,
    Right,
    Up,
    Down
}

/// <summary>
/// Physical pixel rectangle in virtual screen coordinates.
/// </summary>
public readonly record struct RectPx(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + (Width / 2);
    public int CenterY => Y + (Height / 2);

    public bool Intersects(RectPx other) =>
        X < other.Right &&
        Right > other.X &&
        Y < other.Bottom &&
        Bottom > other.Y;

    public RectPx Deflate(int left, int top, int right, int bottom) =>
        new(
            X + left,
            Y + top,
            Math.Max(1, Width - left - right),
            Math.Max(1, Height - top - bottom));

    public RectF ToRectF() => new(X, Y, Width, Height);
}

/// <summary>
/// Floating-point rectangle used during spring/bezier interpolation.
/// </summary>
public readonly record struct RectF(double X, double Y, double Width, double Height)
{
    public RectPx ToRoundedPx() =>
        new(
            (int)Math.Round(X, MidpointRounding.AwayFromZero),
            (int)Math.Round(Y, MidpointRounding.AwayFromZero),
            Math.Max(1, (int)Math.Round(Width, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(Height, MidpointRounding.AwayFromZero)));
}

/// <summary>
/// Invisible DWM drop-shadow/resize border thickness between GetWindowRect and DWMWA_EXTENDED_FRAME_BOUNDS.
/// </summary>
public readonly record struct FrameInsets(int Left, int Top, int Right, int Bottom)
{
    public static readonly FrameInsets Zero = new(0, 0, 0, 0);

    /// <summary>
    /// Expands a desired visible rectangle so Win32 SetWindowPos aligns the visible DWM frame cleanly.
    /// </summary>
    public RectPx CompensateForSetWindowPos(RectPx visibleRect) =>
        new(
            visibleRect.X - Left,
            visibleRect.Y - Top,
            visibleRect.Width + Left + Right,
            visibleRect.Height + Top + Bottom);
}
