using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Lector.App.SentenceStudio;

internal sealed class SentenceStudioSessions(string dataDirectory) : IDisposable
{
    private sealed record PageHost(Window Window, FrameworkElement Navigation, ContentControl Slot,
        SizeToContent PreviousSizeMode, double PreviousWidth, double PreviousHeight);

    private sealed record FullScreenHost(Window Window, ContentControl Slot);

    private SentenceStudioWorkspace? workspace;
    private PageHost? activeHost;
    private FullScreenHost? fullScreen;
    private readonly SentenceStudioHistory history = new(dataDirectory);
    internal IReadingArchive Archive => history;

    internal bool IsOpen(Window window) => activeHost?.Window == window;

    internal Task<IReadOnlyList<ArchiveEntry>> ListRecentAsync(int count, CancellationToken ct) =>
        history.ListRecentAsync(count, ct);

    internal SentenceStudioWorkspace Show(Window window, FrameworkElement navigation, ContentControl slot,
        ConversationManager conversations)
    {
        if (IsOpen(window))
            return workspace!;

        Detach();
        var created = workspace is null;
        if (workspace is null)
        {
            workspace = new SentenceStudioWorkspace();
            workspace.AnalysisView.ExportDefaults = new(dataDirectory);
            workspace.CloseRequested += Detach;
            workspace.AnalysisView.StructureFullScreenChanged += SetFullScreen;
        }

        var sizeMode = window.SizeToContent;
        activeHost = new(window, navigation, slot, sizeMode, window.Width, window.Height);
        if (sizeMode != SizeToContent.Manual)
        {
            // Freeze an auto-sized chat window at its current size while its content is swapped.
            var (width, height) = (window.ActualWidth, window.ActualHeight);
            window.SizeToContent = SizeToContent.Manual;
            if (sizeMode is SizeToContent.Width or SizeToContent.WidthAndHeight)
                window.Width = width;
            if (sizeMode is SizeToContent.Height or SizeToContent.WidthAndHeight)
                window.Height = height;
        }
        navigation.Visibility = Visibility.Collapsed;
        slot.Content = workspace;
        slot.Visibility = Visibility.Visible;
        if (created)
            workspace.Open(conversations, history);
        return workspace;
    }

    internal bool TryEscape(Window window)
    {
        if (!IsOpen(window) || workspace is null)
            return false;
        workspace.Escape();
        return true;
    }

    internal void Hide(Window window, bool restoreWindow = true)
    {
        if (IsOpen(window))
            Detach(restoreWindow);
    }

    private void SetFullScreen(bool enabled)
    {
        workspace?.CloseHistoryPopup();
        if (!enabled)
        {
            if (fullScreen is { } screen)
            {
                var activateOwner = screen.Window.IsActive;
                ReleaseFullScreen(screen);
                screen.Window.Close();
                if (activateOwner && activeHost is { Window.IsVisible: true } host)
                    host.Window.Activate();
            }
            return;
        }

        if (activeHost is not { } owner || workspace is not { } studio)
            return;

        var bounds = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(owner.Window).Handle).Bounds;
        var slot = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var window = new Window
        {
            Owner = owner.Window,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = owner.Window.IsActive,
            Topmost = true,
            Opacity = 0,
            Content = slot
        };
        window.SetResourceReference(Window.BackgroundProperty, "Page");
        window.SetResourceReference(Window.TitleProperty, "Studio.FullStructure");
        window.PreviewKeyDown += (_, args) => studio.HandleStudioKey(args);
        var opened = new FullScreenHost(window, slot);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(fullScreen, opened))
            {
                ReleaseFullScreen(opened);
                studio.AnalysisView.ExitStructureFullScreen();
            }
        };
        fullScreen = opened;
        owner.Slot.Content = null;
        slot.Content = studio;
        window.Show();
        // Use physical monitor bounds, including the taskbar, even when monitors use different DPI.
        const uint noZOrderOrActivation = 0x0004 | 0x0010;
        if (!SetWindowPos(new WindowInteropHelper(window).Handle, 0, bounds.X, bounds.Y,
                bounds.Width, bounds.Height, noZOrderOrActivation))
        {
            studio.AnalysisView.ExitStructureFullScreen();
            return;
        }
        window.Opacity = owner.Window.Opacity;
    }

    private void ReleaseFullScreen(FullScreenHost screen)
    {
        fullScreen = null;
        screen.Slot.Content = null;
        if (activeHost is { } host)
            host.Slot.Content = workspace;
    }

    private void Detach() => Detach(restoreWindow: true);

    private void Detach(bool restoreWindow)
    {
        if (activeHost is not { } host)
            return;

        activeHost = null;
        workspace?.CloseHistoryPopup();
        workspace?.AnalysisView.ExitStructureFullScreen();
        host.Slot.Visibility = Visibility.Collapsed;
        host.Slot.Content = null;
        if (!restoreWindow)
            return;

        host.Navigation.Visibility = Visibility.Visible;
        if (host.PreviousSizeMode != SizeToContent.Manual)
        {
            host.Window.SizeToContent = host.PreviousSizeMode;
            if (host.PreviousSizeMode is SizeToContent.Width or SizeToContent.WidthAndHeight)
                host.Window.Width = host.PreviousWidth;
            if (host.PreviousSizeMode is SizeToContent.Height or SizeToContent.WidthAndHeight)
                host.Window.Height = host.PreviousHeight;
        }
    }

    public void Dispose()
    {
        Detach();
        if (workspace is not { } used)
            return;
        used.CloseRequested -= Detach;
        used.AnalysisView.StructureFullScreenChanged -= SetFullScreen;
        used.Discard();
        workspace = null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int left, int top, int width, int height, uint flags);
}
