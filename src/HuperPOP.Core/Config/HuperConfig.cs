using System.Text.Json.Serialization;

namespace HuperPOP.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnimationMode
{
    Spring,
    HyprBezier,
    Snappy,
    Instant
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WindowRuleAction
{
    Tile,
    Float,
    Ignore,
    Fullscreen
}

public sealed record WindowRule(
    string? ProcessRegex,
    string? ClassRegex,
    string? TitleRegex,
    WindowRuleAction Action,
    int? WorkspaceId = null,
    double? InitialWidthFraction = null);

/// <summary>
/// Hot-reloadable configuration for HuperPOP layout, Fluent Dock, physics, and window rules.
/// </summary>
public sealed record HuperConfig
{
    public int GapsIn { get; init; } = 10;
    public int GapsOut { get; init; } = 12;
    public int DockHeightPx { get; init; } = 56;
    public int DockBottomMarginPx { get; init; } = 10;
    public double DefaultColumnWidthFraction { get; init; } = 0.5;
    public double[] WidthPresets { get; init; } = [0.333333, 0.5, 0.666667, 1.0];
    public int WheelScrollStepPx { get; init; } = 480;
    public double SpringStiffness { get; init; } = 450.0;
    public double SpringDamping { get; init; } = 36.0;
    public AnimationMode AnimationMode { get; init; } = AnimationMode.Spring;
    public bool EnableGradientBorderOverlay { get; init; } = true;
    public bool UseSystemAccentColor { get; init; } = true;
    public string CustomAccentHex { get; init; } = "#60CDFF";
    public string SecondaryAccentHex { get; init; } = "#A78BFA";
    public bool AutoHideDock { get; init; } = false;
    public int WorkspaceCount { get; init; } = 9;
    public string TerminalCommand { get; init; } = "wt.exe";
    public string? SandboxTitlePrefix { get; init; }
    public IReadOnlyList<WindowRule> WindowRules { get; init; } = [];
}
