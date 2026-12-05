using System.Text.Json;
using HuperPOP.Core.Config;
using HuperPOP.Core.Primitives;
using Xunit;

namespace HuperPOP.Tests;

public sealed class HuperConfigTests
{
    [Fact]
    public void DefaultConfig_HasZeroGapsAndActiveWindowBorder()
    {
        var config = new HuperConfig();

        Assert.Equal(8, config.ConfigVersion);
        Assert.Equal(0, config.GapsIn);
        Assert.Equal(0, config.GapsOut);
        Assert.Equal(180, config.WheelScrollStepPx);
        Assert.Equal(140, config.ScrollMagnetThresholdPx);
        Assert.Equal(420.0, config.ScrollMagnetStiffness);
        Assert.Equal(75, config.ScrollMagnetDelayMs);
        Assert.Equal(780.0, config.SpringStiffness);
        Assert.Equal(56.0, config.SpringDamping);
        Assert.Equal(130.0, config.ScrollSpringStiffness);
        Assert.Equal(22.8, config.ScrollSpringDamping);
        Assert.Equal(0.5, config.DefaultColumnWidthFraction);
        Assert.Equal(9, config.WorkspaceCount);
        Assert.Equal(AnimationMode.Spring, config.AnimationMode);
        Assert.True(config.EnableActiveWindowBorder);
        Assert.True(config.EnableFocusFollowsMouse);
        Assert.NotNull(config.FloatingApps);
    }

    [Fact]
    public void Config_RoundTripsThroughJson()
    {
        var original = new HuperConfig
        {
            GapsIn = 6,
            GapsOut = 8,
            FloatingApps = ["AmneziaVPN", "Telegram"],
            WindowRules =
            [
                new WindowRule("Telegram", null, null, WindowRuleAction.Float, WorkspaceId: 2)
            ]
        };

        string json = JsonSerializer.Serialize(original);
        var loaded = JsonSerializer.Deserialize<HuperConfig>(json);

        Assert.NotNull(loaded);
        Assert.Equal(6, loaded.GapsIn);
        Assert.Equal(["AmneziaVPN", "Telegram"], loaded.FloatingApps);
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
