namespace OrionStore.Services;

public enum EscapeAction
{
    None,
    ClosePalette,
    GoBack
}

public static class WindowShortcutLogic
{
    public static EscapeAction ShouldHandleEscape(
        bool isPaletteOpen,
        bool isTextBoxFocused,
        bool isDialogOpen,
        bool isAiStreaming,
        bool canGoBack)
    {
        if (isPaletteOpen)
            return EscapeAction.ClosePalette;

        if (isTextBoxFocused || isDialogOpen || isAiStreaming || !canGoBack)
            return EscapeAction.None;

        return EscapeAction.GoBack;
    }

    public static string? ResolveCtrlNumberTag(int number) => number switch
    {
        1 => "Discover",
        2 => "Browse",
        3 => "Updates",
        4 => "Installed",
        5 => "Downloads",
        6 => "Orbit",
        7 => "Ai",
        _ => null
    };
}
