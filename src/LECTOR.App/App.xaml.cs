using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Lector.App.SentenceStudio;
using Lector.Core;
using Lector.Infrastructure.ChatGpt;
using Lector.Infrastructure.ModelServices;
using Lector.Infrastructure.Persistence;
using Lector.Infrastructure.Windows;
using Microsoft.Win32;

namespace Lector.App;

public partial class App : Application
{
    private MainWindow? workspace;
    private Forms.NotifyIcon? tray;
    private TrayContextMenu? trayMenu;
    private Drawing.Icon? trayIcon;
    private IGlobalHotkeyService? hotkeys;
    private Mutex? instance;
    private Mutex? configurationInstance;
    private WorkspaceActivation? dataActivation;
    private WorkspaceActivation? configurationActivation;
    private string activationPath = "";
    private DataDirectoryStore? dataLocation;
    private LocalLogger? logger;
    private ChatGptAiProvider? chatGpt;
    private DeepSeekAiProvider? deepSeek;
    private AiKeyStore? geminiKeys;
    private readonly ForegroundWindowContextProvider foreground = new();
    private readonly WindowsSelectionCapture selectionCapture = new();
    private readonly GdiScreenCaptureService screenCapture = new();
    private readonly RegionSelectionService regionSelection = new();
    private readonly WindowsOcrProvider ocrProvider = new();
    private SettingsStore? settingsStore;
    private ConversationManager? conversations;
    private WindowManager? windows;
    private SentenceStudioSessions? sentenceStudios;
    private string dataDirectory = "";
    private bool exiting;
    private bool captureActive;
    private bool dialogActive;
    private bool initialized;
    private bool selectingText;
    private DispatcherTimer? selectionTimer;
    private CancellationTokenSource? pinnedSelection;
    private WindowsSelectionGesture? selectionGesture;
    private bool readingPinnedSelection;
    private (nint Window, string Text, Guid? Chat)? pendingSelection;
    private (nint Window, string Text)? lastSelection;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            Localizer.RegisterDictionaries("Localization/Chat");
            Localizer.RegisterDictionaries("Localization/SentenceStudio");
            Localizer.RegisterDictionaries("Localization/SentenceWorkspace");
            var migrationWarning = ResolveDataDirectory(e.Args);
            if (instance is null)
            {
                await WorkspaceActivation.RequestAsync(activationPath);
                Shutdown();
                return;
            }
            dataActivation = new WorkspaceActivation(dataDirectory, ActivateWorkspace);
            if (dataLocation is not null)
                configurationActivation = new WorkspaceActivation(dataLocation.ConfigurationPath, ActivateWorkspace);

            logger = new LocalLogger(Path.Combine(dataDirectory, "Logs"));
            chatGpt = new ChatGptAiProvider(dataDirectory);
            deepSeek = new DeepSeekAiProvider(dataDirectory);
            geminiKeys = new AiKeyStore(dataDirectory, GeminiCliAiProvider.CredentialFileName, "GEMINI_API_KEY");
            settingsStore = new SettingsStore(dataDirectory);
            var settings = ReadSettings();
            Localizer.SetLanguage(settings.InterfaceLanguage);
            ThemeManager.SetTheme(settings.Theme, settings.ThemeColor, settings.CustomThemeBackground, settings.CustomThemeForeground);
            Resources["ChatContentFontSize"] = (double)settings.ChatFontSize;
            Resources.MergedDictionaries.Add(Localizer.Load("ChatStyles"));
            conversations = new ConversationManager(new SqliteConversationRepository(dataDirectory), chatGpt,
                ReadSettings, error => Log(11, error)) { SelectAiService = ResolveAiService };
            sentenceStudios = new SentenceStudioSessions(dataDirectory);
            workspace = new MainWindow(conversations, settingsStore, settings.CompactConversationCards, sentenceStudios);
            windows = new WindowManager(conversations, dataDirectory, sentenceStudios, showHome =>
            {
                if (!ShowWorkspace())
                    return;
                if (showHome)
                    workspace.ShowHome();
                else
                    workspace.ShowChats();
            }, () =>
            {
                if (ShowWorkspace())
                    workspace.ShowSentenceStudio();
            });
            MainWindow = workspace;
            workspace.Closing += Workspace_Closing;
            workspace.SourceInitialized += Workspace_SourceInitialized;
            workspace.FloatRequested += () => OpenFloating(fromWorkspace: true);
            ConfigureChatSurface(workspace.Surface);
            windows.FloatingCreated += ConfigureChatSurface;
            windows.FloatingSelectionStateChanged += SetPinnedSelectionActive;
            workspace.SettingsRequested += async () => await OpenSettingsAsync();

            InitializeTray();
            workspace.Show();
            await InitializeConversationsAsync();
            initialized = true;
            if (hotkeys?.UnavailableShortcuts.Count > 0)
                workspace.SetStatus("Main.ShortcutWarning", string.Join(", ", hotkeys.UnavailableShortcuts));
            else
                workspace.SetStatus("Main.Ready");
            if (migrationWarning is not null)
                MessageBox.Show(workspace, Localizer.Text(migrationWarning), "LECTOR",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (DataDirectoryException error)
        {
            if (workspace is null) Localizer.SetLanguage(null);
            Log(1, error);
            MessageBox.Show(Localizer.Text(error.MessageKey), "LECTOR", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApplication();
        }
        catch (Exception error)
        {
            if (workspace is null) Localizer.SetLanguage(null);
            Log(1, error);
            MessageBox.Show(Localizer.Text("Main.StartError"),
                "LECTOR", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApplication();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SetPinnedSelectionActive(false);
        sentenceStudios?.Dispose();
        conversations?.Dispose();
        hotkeys?.Dispose();
        tray?.Dispose();
        trayMenu?.Dispose();
        trayIcon?.Dispose();
        chatGpt?.Dispose();
        deepSeek?.Dispose();
        dataActivation?.Dispose();
        configurationActivation?.Dispose();
        ReleaseInstance(instance);
        ReleaseInstance(configurationInstance);
        base.OnExit(e);
    }


    private async Task InitializeConversationsAsync()
    {
        try { await conversations!.InitializeAsync(); }
        catch (Exception error) { Log(11, error); conversations!.SetStatus("Chat.LocalError"); }
    }

    private void InitializeTray()
    {
        using var resource = GetResourceStream(new Uri("pack://application:,,,/Assets/LECTOR.ico")).Stream;
        using var icon = new Drawing.Icon(resource);
        trayIcon = (Drawing.Icon)icon.Clone();
        trayMenu = new TrayContextMenu(
            () => Dispatcher.InvokeAsync(ActivateWorkspace, DispatcherPriority.Input),
            () => conversations!.Recent.Select(row =>
                (row.Title, (Action)(() => Dispatcher.InvokeAsync(() => OpenTrayChatAsync(row.Id))))),
            ReadTraySyntaxAsync,
            () => Dispatcher.InvokeAsync(() => CaptureAsync(false)),
            () => Dispatcher.InvokeAsync(() => { if (ShowWorkspace() && initialized) workspace!.StartNewChat(); }),
            () => Dispatcher.InvokeAsync(ExitApplication));
        var version = typeof(App).Assembly.GetName().Version!.ToString(3);
        tray = new Forms.NotifyIcon { Icon = trayIcon, Text = $"LECTOR {version}" };
        trayMenu.AttachTo(tray);
        tray.Visible = true;
    }

    private async Task OpenTrayChatAsync(Guid id)
    {
        if (ShowWorkspace())
            await workspace!.OpenChatAsync(id);
    }

    private async Task<IReadOnlyList<(string Title, Action Open)>> ReadTraySyntaxAsync(CancellationToken ct)
    {
        var entries = await sentenceStudios!.ListRecentAsync(TrayContextMenu.RecentPerGroup + TrayContextMenu.PreviewPerGroup, ct);
        return entries.Select(entry => (entry.Preview, (Action)(() => Dispatcher.InvokeAsync(async () =>
        {
            if (ShowWorkspace())
                await workspace!.ShowSentenceStudio().OpenSavedAnalysisAsync(entry);
        })))).ToArray();
    }

    private string? ShortcutWarning() => hotkeys?.UnavailableShortcuts.Count > 0
        ? Localizer.Text("Main.ShortcutWarning", string.Join(", ", hotkeys.UnavailableShortcuts))
        : null;

    private void Workspace_SourceInitialized(object? sender, EventArgs e)
    {
        var source = (HwndSource)PresentationSource.FromVisual(workspace!)!;
        // Hide the workspace without fading it into the desktop snapshot.
        const int transitionsForceDisabled = 3;
        var disabled = 1;
        DwmSetWindowAttribute(source.Handle, transitionsForceDisabled, in disabled, sizeof(int));
        var keyboard = new WindowHotkeyService(source);
        hotkeys = keyboard;
        keyboard.CaptureRequested += async (_, textOnly) => await CaptureAsync(textOnly);
        keyboard.FloatingRequested += async (_, _) => await OpenSelectionChatAsync();
        if (ShortcutWarning() is { } warning)
            Notify(warning, Forms.ToolTipIcon.Warning);
    }

    private async Task CaptureAsync(bool textOnly)
    {
        if (!initialized || exiting || captureActive || dialogActive)
            return;

        var conversationManager = conversations!;
        var captureConversation = conversationManager.ActiveId;
        var captureDraft = conversationManager.DraftAttachments;
        captureActive = true;
        var restore = workspace!.IsVisible && workspace.WindowState != WindowState.Minimized;
        var restoreFloating = windows?.HideFloating() == true;
        var captureAttached = false;
        try
        {
            var source = foreground.GetCurrent();
            workspace.SetStatus("Main.CaptureStarted");
            if (workspace.IsVisible)
                workspace.Hide();

            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            DwmFlush();
            if (source.App.Equals("LECTOR", StringComparison.OrdinalIgnoreCase))
                source = foreground.GetCurrent();

            var capturedAt = DateTimeOffset.UtcNow;
            var frame = await SelectFrameAsync();
            if (frame is null)
            {
                workspace.SetStatus("Main.Cancelled");
                return;
            }

            var image = await Task.Run(() => ImageFormats.ToBitmap(frame));
            if (!textOnly)
            {
                captureAttached = conversationManager.ActiveId == captureConversation &&
                    ReferenceEquals(conversationManager.DraftAttachments, captureDraft) &&
                    await AttachCaptureAsync(image, source, capturedAt, newChat: conversationManager.IsArchived,
                        keepImage: true, text: "");
                var status = captureAttached ? "Chat.CaptureAttached" : "Chat.AttachmentFailed";
                workspace.SetStatus(status);
                if (captureAttached)
                    workspace.ShowChats();
                else
                {
                    conversationManager.SetStatus(status);
                    if (!restore && !restoreFloating)
                        Notify(Localizer.Text(status), Forms.ToolTipIcon.Warning);
                }
                return;
            }

            var ocr = ocrProvider;
            var current = ReadSettings();
            var review = new ReviewWindow(image, source, keepImage: false, ocr.Name,
                ct => RecognizeAsync(ocr, frame, current.Language, ct),
                (newChat, keepImage, text) => AttachCaptureAsync(image, source, capturedAt, newChat, keepImage, text));
            review.ShowDialog();
            captureAttached = review.Attached;
            workspace.SetStatus(captureAttached
                ? "Chat.CaptureAttached" : "Main.DraftDiscarded");
            if (captureAttached)
                workspace.ShowChats();
        }
        catch (Exception error)
        {
            Log(3, error);
            workspace.SetStatus("Main.CaptureError");
            if (!restore)
                Notify(Localizer.Text("Main.CaptureError"), Forms.ToolTipIcon.Warning);
        }
        finally
        {
            captureActive = false;
            if (restore)
                ShowWorkspace();
            else if (restoreFloating || captureAttached)
                OpenFloating(fromWorkspace: false, activate: !textOnly && captureAttached);
        }
    }

    private async Task<ScreenFrame?> SelectFrameAsync()
    {
        var snapshot = await Task.Run(screenCapture.CaptureDesktop);
        var region = await regionSelection.SelectAsync(snapshot.Frame, snapshot.Monitors);
        return region is PixelRect bounds ? await Task.Run(() => snapshot.Frame.Crop(bounds)) : null;
    }

    private async Task<OcrDocument> RecognizeAsync(IOcrProvider ocr, ScreenFrame frame, string? language,
        CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => ocr.RecognizeAsync(frame, language, ct), ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log(4, error);
            throw;
        }
    }

    private async Task OpenSettingsAsync()
    {
        if (!initialized || exiting || dialogActive || captureActive)
            return;

        try
        {
            ShowWorkspace();
            dialogActive = true;
            var languages = await Task.Run(() => ocrProvider.GetLanguages());
            var before = ReadSettings();
            var settingsWindow = new SettingsWindow(dataDirectory, settingsStore!, before, languages, ShortcutWarning(),
                chatGpt!, deepSeek!, geminiKeys!,
                () => conversations!.RefreshConnectionAsync(accountChanged: true), ShortcutWarning, dataLocation)
            { Owner = workspace };
            settingsWindow.ShowDialog();
            var after = ReadSettings();
            Resources["ChatContentFontSize"] = (double)after.ChatFontSize;
            var changed = before.Service != after.Service || (after.Service switch
            {
                AiService.GeminiCli => settingsWindow.GeminiCredentialChanged || before.GeminiPath != after.GeminiPath,
                AiService.DeepSeek => settingsWindow.DeepSeekCredentialChanged,
                AiService.AntigravityCli => before.AntigravityPath != after.AntigravityPath,
                _ => false
            });
            await conversations!.RefreshConnectionAsync(changed);
        }
        catch (Exception error)
        {
            Log(8, error);
            workspace!.SetStatus("Main.SettingsError");
        }
        finally { dialogActive = false; workspace!.RestoreNavigation(); }
    }

    private IAiProvider ResolveAiService(LectorSettings settings) => settings.Service switch
    {
        AiService.GeminiCli => new GeminiCliAiProvider(geminiKeys!, settings.GeminiPath),
        AiService.DeepSeek => deepSeek!,
        AiService.AntigravityCli => new AntigravityCliAiProvider(settings.AntigravityPath),
        _ => chatGpt!
    };

    private LectorSettings ReadSettings()
    {
        try { return settingsStore!.Read(); }
        catch (Exception error)
        {
            Log(9, error);
            return new();
        }
    }

    private bool ShowWorkspace()
    {
        if (workspace is null || exiting || captureActive || dialogActive)
            return false;

        windows?.HideFloating();
        workspace!.Show();
        if (workspace.WindowState == WindowState.Minimized)
            workspace.WindowState = WindowState.Normal;
        workspace.Activate();
        return true;
    }

    private void ActivateWorkspace()
    {
        trayMenu?.Dismiss();
        ShowWorkspace();
    }

    private void OpenFloating(bool fromWorkspace, bool activate = true)
    {
        if (!initialized || exiting || captureActive || dialogActive)
            return;

        workspace!.Hide();
        windows!.ShowFloating(pin: fromWorkspace, activate: activate);
    }

    private void ConfigureChatSurface(ChatSurface surface)
    {
        surface.ShowClipboardAction(true);
        surface.CaptureRequested += async () => await CaptureAsync(false);
        surface.ClipboardRequested += async () => await UseCopiedSelectionAsync();
        surface.AttachRequested += async () => await AttachLocalFileAsync(Window.GetWindow(surface) ?? workspace!);
        surface.ReadingActionSettingsRequested += () => OpenReadingActionSettings(surface);
    }

    private void OpenReadingActionSettings(ChatSurface surface)
    {
        if (!initialized || exiting || captureActive || dialogActive || Window.GetWindow(surface) is not { } owner)
            return;
        dialogActive = true;
        try
        {
            new ReadingActionsWindow(ReadSettings(), settingsStore!) { Owner = owner }.ShowDialog();
            workspace!.Surface.RefreshReadingActions();
            windows?.RefreshReadingActions();
        }
        catch (Exception error)
        {
            Log(8, error);
            conversations!.SetStatus("Main.SettingsError");
        }
        finally { dialogActive = false; }
    }

    private void SetPinnedSelectionActive(bool active)
    {
        if (active && !exiting)
        {
            if (pinnedSelection is not null)
                return;
            pinnedSelection = new CancellationTokenSource();
            selectionGesture = new WindowsSelectionGesture();
            if (selectionTimer is null)
            {
                selectionTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(260)
                };
                selectionTimer.Tick += ReadPinnedSelection;
            }
            selectionTimer.Start();
            return;
        }

        selectionTimer?.Stop();
        pinnedSelection?.Cancel();
        selectionGesture?.Dispose();
        selectionGesture = null;
        pinnedSelection?.Dispose();
        pinnedSelection = null;
        pendingSelection = null;
    }

    private bool CanReadPinnedSelection => initialized && !exiting && !captureActive && !dialogActive &&
        !selectingText && conversations?.CanEditDraft == true;

    private async void ReadPinnedSelection(object? sender, EventArgs e)
    {
        if (readingPinnedSelection || pinnedSelection is not { } session || selectionGesture is not { } gesture)
            return;
        if (!CanReadPinnedSelection)
        {
            pendingSelection = null;
            return;
        }

        var capture = selectionCapture;
        var window = capture.GetCompletedSelectionWindow();
        if (window == 0)
        {
            pendingSelection = null;
            return;
        }

        var manager = conversations!;
        var chatId = manager.ActiveId;
        var draft = manager.DraftAttachments;
        var gestureRevision = gesture.Revision;
        var cancellation = session.Token;
        readingPinnedSelection = true;
        try
        {
            var selection = await capture.TryCaptureWithStatusAsync(window, cancellation);
            var text = selection.Text?.Trim();
            var copied = false;
            if (IsCurrentSelection() && string.IsNullOrEmpty(text) && selection.AllowCopyFallback && gesture.TryConsume(window))
            {
                text = (await capture.TryCopySelectionAsync(window, cancellation))?.Trim();
                copied = true;
            }

            if (!IsCurrentSelection() || string.IsNullOrEmpty(text) || lastSelection == (window, text))
            {
                pendingSelection = null;
                return;
            }

            // UI Automation can update between keystrokes. A completed copy already has a settled selection.
            var observed = (window, text, chatId);
            if (!copied && pendingSelection != observed)
            {
                pendingSelection = observed;
                return;
            }
            pendingSelection = null;
            var source = foreground.GetCurrent();
            if (source.WindowHandle == window)
            {
                AddSelection(text, source, copied ? "copy-selection" : "uia-selection", "Chat.SelectionChip");
                lastSelection = (window, text);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { pendingSelection = null; Log(12, error); }
        finally { readingPinnedSelection = false; }

        bool IsCurrentSelection() => !cancellation.IsCancellationRequested && CanReadPinnedSelection &&
            manager.ActiveId == chatId && ReferenceEquals(manager.DraftAttachments, draft) &&
            gesture.Revision == gestureRevision && capture.GetCompletedSelectionWindow() == window;
    }

    private async Task OpenSelectionChatAsync()
    {
        if (!initialized || exiting || captureActive || dialogActive || selectingText)
            return;

        var fromWorkspace = workspace?.IsActive == true;
        selectingText = true;
        var chatId = conversations!.ActiveId;
        var draft = conversations.DraftAttachments;
        try
        {
            var source = foreground.GetCurrent();
            var selection = await selectionCapture.TryCaptureAsync(source.WindowHandle, CancellationToken.None);
            if (exiting || captureActive || dialogActive)
                return;
            if (conversations.ActiveId != chatId || !ReferenceEquals(conversations.DraftAttachments, draft))
                conversations.SetStatus("Chat.SelectionTargetChanged");
            else if (string.IsNullOrWhiteSpace(selection))
                conversations!.SetStatus("Chat.SelectionUnavailable");
            else if (AddSelection(selection, source, "uia-selection", "Chat.SelectionChip"))
                lastSelection = (source.WindowHandle, selection.Trim());
        }
        catch (Exception error)
        {
            Log(12, error);
            conversations!.SetStatus("Chat.SelectionUnavailable");
        }
        finally { selectingText = false; }

        var switchFromWorkspace = fromWorkspace && workspace?.IsActive == true;
        OpenFloating(fromWorkspace: switchFromWorkspace, activate: switchFromWorkspace);
    }

    private async Task UseCopiedSelectionAsync()
    {
        if (!initialized || exiting || !conversations!.CanEditDraft)
            return;

        var chatId = conversations.ActiveId;
        var draft = conversations.DraftAttachments;
        try
        {
            var selection = await selectionCapture.TryReadClipboardAsync(CancellationToken.None);
            if (exiting || conversations.ActiveId != chatId || !ReferenceEquals(conversations.DraftAttachments, draft))
                return;
            if (string.IsNullOrWhiteSpace(selection))
            {
                conversations.SetStatus("Chat.ClipboardEmpty");
                return;
            }
            AddSelection(selection, null, "clipboard", "Chat.ClipboardChip");
        }
        catch (Exception error)
        {
            Log(12, error);
            conversations.SetStatus("Chat.ClipboardEmpty");
        }
    }

    private bool AddSelection(string selection, CaptureSource? source, string method, string label)
    {
        var context = new ChatContext(method, source?.App, source?.WindowTitle, DateTimeOffset.UtcNow);
        if (conversations!.AddSelection(new(Guid.NewGuid(), Localizer.Text(label), "text/plain", null, selection.Trim(), context)))
        {
            conversations.SetStatus("Chat.SelectionReady");
            return true;
        }
        return false;
    }

    private async Task AttachLocalFileAsync(Window owner)
    {
        if (!initialized || exiting || dialogActive || captureActive || !conversations!.CanEditDraft)
            return;
        var chatId = conversations.ActiveId;
        var draft = conversations.DraftAttachments;
        dialogActive = true;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = Localizer.Text("Chat.Attach"),
                Filter = Localizer.Text("Chat.FilesFilter") + "|*.png;*.jpg;*.jpeg;*.txt;*.md;*.csv;*.json"
            };
            if (dialog.ShowDialog(owner) != true)
                return;

            var path = dialog.FileName;
            await using var input = File.OpenRead(path);
            if (input.Length > 10_000_000)
            {
                conversations.SetStatus("Chat.AttachmentTooLarge");
                return;
            }
            var bytes = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(bytes);
            if (conversations.ActiveId != chatId || !ReferenceEquals(conversations.DraftAttachments, draft) || exiting)
                return;

            var mediaType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".json" => "application/json",
                ".txt" or ".md" or ".csv" => "text/plain",
                _ => "application/octet-stream"
            };
            var attachment = new ChatAttachment(Guid.NewGuid(), Path.GetFileName(path), mediaType, bytes, null,
                new ChatContext("file", null, null, DateTimeOffset.UtcNow));
            if (conversations.AddAttachments([attachment]))
                conversations.SetStatus("Chat.AttachmentAttached");
        }
        catch (Exception error)
        {
            Log(13, error);
            conversations.SetStatus("Chat.AttachmentFailed");
        }
        finally { dialogActive = false; }
    }

    private async Task<bool> AttachCaptureAsync(BitmapSource image, CaptureSource source, DateTimeOffset capturedAt,
        bool newChat, bool keepImage, string text)
    {
        var chatId = conversations!.ActiveId;
        var draft = conversations.DraftAttachments;
        var attachments = new List<ChatAttachment>();
        if (keepImage)
        {
            var png = await Task.Run(() => ImageFormats.EncodePng(image));
            attachments.Add(new(Guid.NewGuid(), Localizer.Text("Chat.ScreenshotChip"), "image/png", png, null,
                new ChatContext("screen-capture", source.App, source.WindowTitle, capturedAt)));
        }
        if (text.Length > 0)
            attachments.Add(new(Guid.NewGuid(), Localizer.Text("Chat.OcrChip"), "text/plain", null, text,
                new ChatContext("reviewed-ocr", source.App, source.WindowTitle, capturedAt)));

        if (conversations.ActiveId != chatId || !ReferenceEquals(conversations.DraftAttachments, draft))
            return false;
        if (newChat && !conversations.StartNewDraft())
            return false;
        if (!conversations.AddAttachments(attachments))
            return false;
        conversations.SetStatus("Chat.CaptureAttached");
        return true;
    }

    private void Workspace_Closing(object? sender, CancelEventArgs e)
    {
        if (!exiting)
        {
            e.Cancel = true;
            workspace!.Hide();
        }
    }

    private void Notify(string message, Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info) =>
        tray?.ShowBalloonTip(3500, "LECTOR", message, icon);

    private void ExitApplication()
    {
        if (captureActive || dialogActive || conversations?.HasLocalOperation == true || conversations?.IsGenerating == true)
        {
            Notify(Localizer.Text("Main.ExitBusy"));
            return;
        }

        exiting = true;
        hotkeys?.Dispose();
        hotkeys = null;
        if (tray is not null)
            tray.Visible = false;
        windows?.CloseFloating();
        Shutdown();
    }

    private void Log(int id, Exception error) => logger?.Warn(id, error);

    private string? ResolveDataDirectory(string[] args)
    {
        if (args is ["--data-dir", var folder] && Path.IsPathFullyQualified(folder))
        {
            dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            activationPath = dataDirectory;
            instance = TryAcquireInstance(dataDirectory);
            return null;
        }
        if (args.Length != 0)
            throw new ArgumentException("Use --data-dir followed by an absolute folder path.");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        dataLocation = new DataDirectoryStore(Path.Combine(localAppData, "LECTOR"),
            Path.Combine(localAppData, "LECTOR-data-location.json"));
        activationPath = dataLocation.ConfigurationPath;
        configurationInstance = TryAcquireInstance(dataLocation.ConfigurationPath);
        if (configurationInstance is null)
            return null;

        var location = dataLocation.Read();
        dataDirectory = location.ActiveDirectory;
        activationPath = dataDirectory;
        instance = TryAcquireInstance(dataDirectory);
        if (instance is null)
            return null;
        if (!DataDirectoryStore.SameDirectory(dataDirectory, dataLocation.DefaultDirectory) && !Directory.Exists(dataDirectory))
            throw new DataDirectoryException("Settings.DataFolderUnavailable");
        if (location.PendingDirectory is not { } pending)
            return null;

        var destination = TryAcquireInstance(pending);
        if (destination is null)
            return "Settings.DataFolderInUse";
        try
        {
            try { dataLocation.PreparePending(location); }
            catch (DataDirectoryException error) { return error.MessageKey; }
            catch (IOException) { return "Settings.DataFolderMigrationFailed"; }
            catch (UnauthorizedAccessException) { return "Settings.DataFolderMigrationFailed"; }

            // If activation fails after the copy, keep the transfer pending and stop startup.
            // Opening the old data for writes here would let it diverge from the completed copy.
            try { dataLocation.ActivatePending(location); }
            catch (IOException) { throw new DataDirectoryException("Settings.DataFolderActivationFailed"); }
            catch (UnauthorizedAccessException) { throw new DataDirectoryException("Settings.DataFolderActivationFailed"); }

            ReleaseInstance(instance);
            instance = destination;
            dataDirectory = pending;
            destination = null;
            return null;
        }
        finally { ReleaseInstance(destination); }
    }

    private static Mutex? TryAcquireInstance(string path)
    {
        var key = WorkspaceActivation.Key(path);
        var mutex = new Mutex(false, $@"Local\LECTOR.{key}");
        try
        {
            if (mutex.WaitOne(0))
                return mutex;
        }
        catch (AbandonedMutexException) { return mutex; }
        mutex.Dispose();
        return null;
    }

    private static void ReleaseInstance(Mutex? mutex)
    {
        if (mutex is null)
            return;
        mutex.ReleaseMutex();
        mutex.Dispose();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int valueSize);
}
