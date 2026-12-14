using Lector.App.SentenceStudio;

namespace Lector.App;

internal sealed class WindowManager(ConversationManager conversations, string dataDirectory, SentenceStudioSessions studioSessions,
    Action<bool> openWorkspace, Action openSyntaxWorkspace)
{
    private FloatingChatWindow? floating;

    internal event Action<ChatSurface>? FloatingCreated;
    internal event Action<bool>? FloatingSelectionStateChanged;

    internal void ShowFloating(bool pin, bool activate)
    {
        if (floating is null)
        {
            floating = new FloatingChatWindow(conversations, dataDirectory, studioSessions);
            floating.WorkspaceRequested += openWorkspace;
            floating.SyntaxWorkspaceRequested += openSyntaxWorkspace;
            floating.SelectionStateChanged += active => FloatingSelectionStateChanged?.Invoke(active);
            FloatingCreated?.Invoke(floating.Surface);
        }
        floating.ShowChat(pin, activate);
    }

    internal bool HideFloating()
    {
        if (floating?.IsVisible != true)
            return false;
        floating.HideWithPlacement();
        return true;
    }

    internal void RefreshReadingActions() => floating?.Surface.RefreshReadingActions();

    internal void CloseFloating()
    {
        floating?.CloseForExit();
        floating = null;
    }
}
