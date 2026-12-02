using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class GeometryFrameCompensationTests
{
    [Fact]
    public void CompensateForSetWindowPos_ExpandsByInvisibleFrameInsets()
    {
        var visible = new RectPx(12, 12, 943, 940);
        var insets = new FrameInsets(7, 0, 7, 7);

        var actual = insets.CompensateForSetWindowPos(visible);

        Assert.Equal(new RectPx(5, 12, 957, 947), actual);
    }

    [Fact]
    public void RectPx_DeflateAndIntersects_WorkCorrectly()
    {
        var a = new RectPx(0, 0, 100, 100);
        var b = new RectPx(90, 0, 100, 100);
        var c = new RectPx(110, 0, 100, 100);

        Assert.True(a.Intersects(b));
        Assert.False(a.Intersects(c));
        Assert.Equal(new RectPx(10, 10, 80, 80), a.Deflate(10, 10, 10, 10));
    }
}
