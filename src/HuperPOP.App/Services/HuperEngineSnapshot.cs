using System.Windows.Media;
using HuperPOP.Core.Models;

namespace HuperPOP.App.Services;

public sealed record WindowChipSnapshot(
    long Hwnd,
    string Title,
    string ProcessName,
    int WorkspaceId,
    bool IsFocused,
    bool IsFloating,
    bool IsPinned,
    ImageSource? Icon);

public sealed record WorkspaceOverviewGroup(
    int Id,
    string Name,
    bool IsActive,
    WorkspaceLayoutKind LayoutKind,
    IReadOnlyList<WindowChipSnapshot> Windows);
