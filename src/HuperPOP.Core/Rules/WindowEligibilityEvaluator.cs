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
    bool HasMaximizeBox,
    bool HasVisibleOwner,
    bool IsPopup,
    bool IsChildWindow,
    int Width,
    int Height,
    bool IsLayered = false,
    bool IsNoActivate = false,
    bool IsTransparent = false,
    bool HasAppWindow = false);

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
        "ForegroundStaging",
        "Chrome_RenderWidgetHostHWND",
        "Intermediate D3D Window",
        "CEF-OSC-WIDGET",
        "ZPFloatVideoWndClass",
        "ZPFTEWndClass",
        "ZPContentViewWndClass",
        "zWaitHostWndClass",
        "Zoom_ToolTip"
    };

    private static readonly HashSet<string> IgnoredTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chrome Legacy Window",
        "Default IME",
        "MSCTFIME UI"
    };

    private static readonly HashSet<string> FloatingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "AmneziaVPN",
        "Taskmgr",
        "SnippingTool",
        "ScreenClippingHost",
        "CalculatorApp",
        "LockApp",
        "CredentialUIBroker"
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
        if (!info.IsVisible || info.IsCloaked || info.IsMinimized || info.IsChildWindow)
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

        if (string.IsNullOrWhiteSpace(info.Title) || IgnoredTitles.Contains(info.Title.Trim()))
        {
            return EligibilityDecision.Ignore;
        }

        if (info.IsNoActivate ||
            info.IsTransparent ||
            ((info.IsPopup || info.IsLayered) && !info.HasCaption && !info.HasThickFrame && !info.HasAppWindow) ||
            (info.HasVisibleOwner && !info.HasCaption && !info.HasThickFrame))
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

        if (MatchesFloatingAppList(info.ProcessName, info.Title, config.FloatingApps))
        {
            return EligibilityDecision.Float;
        }

        if (FloatingProcesses.Contains(info.ProcessName))
        {
            return EligibilityDecision.Float;
        }

        if (info.HasVisibleOwner ||
            !info.HasMaximizeBox ||
            !info.HasThickFrame ||
            (info.IsPopup && !info.HasThickFrame) ||
            info.IsTopMost)
        {
            return EligibilityDecision.Float;
        }

        return EligibilityDecision.Tile;
    }

    public static bool MatchesFloatingAppList(string processName, string title, IReadOnlyList<string> floatingApps)
    {
        if (floatingApps.Count == 0)
        {
            return false;
        }

        foreach (string entry in floatingApps)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            string clean = entry.Trim();
            if (string.Equals(processName, clean, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(title) && title.Contains(clean, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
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
