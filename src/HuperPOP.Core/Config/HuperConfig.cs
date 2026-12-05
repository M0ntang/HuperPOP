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
/// Hot-reloadable configuration for HuperPOP layout, physics, floating apps, and window rules.
/// </summary>
public sealed record HuperConfig
{
    public int ConfigVersion { get; init; } = 8;
    public int GapsIn { get; init; } = 0;
    public int GapsOut { get; init; } = 0;
    public double DefaultColumnWidthFraction { get; init; } = 0.5;
    public double[] WidthPresets { get; init; } = [0.333333, 0.5, 0.666667, 1.0];
    public int WheelScrollStepPx { get; init; } = 180;
    public int ScrollMagnetThresholdPx { get; init; } = 140;
    public double ScrollMagnetStiffness { get; init; } = 420.0;
    public int ScrollMagnetDelayMs { get; init; } = 75;
    public double SpringStiffness { get; init; } = 780.0;
    public double SpringDamping { get; init; } = 56.0;
    public double ScrollSpringStiffness { get; init; } = 130.0;
    public double ScrollSpringDamping { get; init; } = 22.8;
    public AnimationMode AnimationMode { get; init; } = AnimationMode.Spring;
    public bool EnableActiveWindowBorder { get; init; } = true;
    public bool EnableFocusFollowsMouse { get; init; } = true;
    public bool UseSystemAccentColor { get; init; } = true;
    public string CustomAccentHex { get; init; } = "#60CDFF";
    public int WorkspaceCount { get; init; } = 9;
    public string TerminalCommand { get; init; } = "wt.exe";
    public string? SandboxTitlePrefix { get; init; }
    public IReadOnlyList<string> FloatingApps { get; init; } = [];
    public IReadOnlyList<WindowRule> WindowRules { get; init; } = [];
}
