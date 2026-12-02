using System.Text.Json;
using HuperPOP.Core.Config;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class HuperConfigTests
{
    [Fact]
    public void DefaultConfig_HasSensibleTwoUpScrollDefaults()
    {
        var config = new HuperConfig();

        Assert.Equal(10, config.GapsIn);
        Assert.Equal(12, config.GapsOut);
        Assert.Equal(56, config.DockHeightPx);
        Assert.Equal(0.5, config.DefaultColumnWidthFraction);
        Assert.Equal(9, config.WorkspaceCount);
        Assert.Equal(AnimationMode.Spring, config.AnimationMode);
        Assert.True(config.EnableGradientBorderOverlay);
    }

    [Fact]
    public void Config_RoundTripsThroughJson()
    {
        var original = new HuperConfig
        {
            GapsIn = 14,
            GapsOut = 16,
            AutoHideDock = true,
            WindowRules =
            [
                new WindowRule("Telegram", null, null, WindowRuleAction.Float, WorkspaceId: 2)
            ]
        };

        string json = JsonSerializer.Serialize(original);
        var loaded = JsonSerializer.Deserialize<HuperConfig>(json);

        Assert.NotNull(loaded);
        Assert.Equal(14, loaded.GapsIn);
        Assert.True(loaded.AutoHideDock);
        Assert.Single(loaded.WindowRules);
        Assert.Equal(WindowRuleAction.Float, loaded.WindowRules[0].Action);
        Assert.Equal(2, loaded.WindowRules[0].WorkspaceId);
    }

    [Fact]
    public void RectF_ToRoundedPx_RoundsCorrectly()
    {
        var rf = new RectF(10.6, 20.4, 100.5, 200.2);
        Assert.Equal(new RectPx(11, 20, 101, 200), rf.ToRoundedPx());
    }
}
