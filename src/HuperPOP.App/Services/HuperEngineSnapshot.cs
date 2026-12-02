using System.Windows.Media;
using HuperPOP.Core.Models;
using HuperPOP.Core.Primitives;
using HuperPOP.Win32.Appearance;

namespace HuperPOP.App.Services;

public sealed record WorkspaceBadgeSnapshot(
    int Id,
    string Name,
    bool IsActive,
    int WindowCount,
    WorkspaceLayoutKind LayoutKind);

public sealed record WindowChipSnapshot(
    long Hwnd,
    string Title,
    string ProcessName,
    bool IsFocused,
    bool IsFloating,
    bool IsPinned,
    ImageSource? Icon);

public sealed record MinimapItemSnapshot(
    long Hwnd,
    string Title,
    RectPx WorldOrStripRect,
    bool IsFocused);

public sealed record WorkspaceOverviewGroup(
    int Id,
    string Name,
    bool IsActive,
    WorkspaceLayoutKind LayoutKind,
    IReadOnlyList<WindowChipSnapshot> Windows);

public sealed record DockUiSnapshot(
    int ActiveWorkspaceId,
    WorkspaceLayoutKind ActiveLayout,
    bool IsScratchpadOpen,
    int ScratchpadCount,
    double ScrollX,
    double ScrollY,
    double MaxScrollX,
    RectPx Viewport,
    RectPx? FocusedWindowRect,
    FluentThemeColors Theme,
    IReadOnlyList<WorkspaceBadgeSnapshot> Workspaces,
    IReadOnlyList<WindowChipSnapshot> ActiveWindows,
    IReadOnlyList<MinimapItemSnapshot> MinimapItems,
    string? ConflictingWmName);
