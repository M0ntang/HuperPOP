using System.Text.RegularExpressions;
using HuperPOP.Core.Config;

namespace HuperPOP.Core.Rules;

public enum EligibilityDecision
{
    Ignore,
    Tile,
    Float,
    Fullscreen
}

public sealed record WindowCandidateInfo(
    nint Hwnd,
    string Title,
    string ClassName,
    string ProcessName,
    bool IsVisible,
    bool IsCloaked,
    bool IsMinimized,
    bool IsToolWindow,
    bool IsTopMost,
    bool HasCaption,
    bool HasThickFrame,
    bool HasOwner,
    bool IsPopup,
    int Width,
    int Height);

public static class WindowEligibilityEvaluator
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Xaml_WindowedPopupClass",
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame",
        "ForegroundStaging"
    };

    private static readonly HashSet<string> FloatingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Taskmgr",
        "SnippingTool",
        "ScreenClippingHost",
        "CalculatorApp",
        "LockApp",
        "CredentialUIBroker",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost"
    };

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "HuperPOP",
        "HuperPOP.App",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "TextInputHost"
    };

    public static EligibilityDecision Evaluate(WindowCandidateInfo info, HuperConfig config)
    {
        if (!info.IsVisible || info.IsCloaked || info.IsMinimized)
        {
            return EligibilityDecision.Ignore;
        }

        if (!string.IsNullOrWhiteSpace(config.SandboxTitlePrefix))
        {
            return info.Title.StartsWith(config.SandboxTitlePrefix, StringComparison.Ordinal)
                ? EligibilityDecision.Tile
                : EligibilityDecision.Ignore;
        }

        if (IgnoredClasses.Contains(info.ClassName) || IgnoredProcesses.Contains(info.ProcessName))
        {
            return EligibilityDecision.Ignore;
        }

        if (info.IsToolWindow || info.Width < 120 || info.Height < 80)
        {
            return EligibilityDecision.Ignore;
        }

        if (string.IsNullOrWhiteSpace(info.Title))
        {
            return EligibilityDecision.Ignore;
        }

        foreach (var rule in config.WindowRules)
        {
            if (MatchesRule(info, rule))
            {
                return rule.Action switch
                {
                    WindowRuleAction.Ignore => EligibilityDecision.Ignore,
                    WindowRuleAction.Float => EligibilityDecision.Float,
                    WindowRuleAction.Fullscreen => EligibilityDecision.Fullscreen,
                    _ => EligibilityDecision.Tile
                };
            }
        }

        if (FloatingProcesses.Contains(info.ProcessName))
        {
            return EligibilityDecision.Float;
        }

        if (info.HasOwner || (info.IsPopup && !info.HasThickFrame) || (!info.HasThickFrame && !info.HasCaption) || info.IsTopMost)
        {
            return EligibilityDecision.Float;
        }

        return EligibilityDecision.Tile;
    }

    public static int? FindRuleWorkspaceId(WindowCandidateInfo info, HuperConfig config)
    {
        foreach (var rule in config.WindowRules)
        {
            if (rule.WorkspaceId is int wsId && wsId >= 1 && wsId <= config.WorkspaceCount && MatchesRule(info, rule))
            {
                return wsId;
            }
        }

        return null;
    }

    private static bool MatchesRule(WindowCandidateInfo info, WindowRule rule)
    {
        if (!string.IsNullOrEmpty(rule.ProcessRegex) &&
            !Regex.IsMatch(info.ProcessName, rule.ProcessRegex, RegexOptions.IgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(rule.ClassRegex) &&
            !Regex.IsMatch(info.ClassName, rule.ClassRegex, RegexOptions.IgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(rule.TitleRegex) &&
            !Regex.IsMatch(info.Title, rule.TitleRegex, RegexOptions.IgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrEmpty(rule.ProcessRegex) ||
               !string.IsNullOrEmpty(rule.ClassRegex) ||
               !string.IsNullOrEmpty(rule.TitleRegex);
    }
}
