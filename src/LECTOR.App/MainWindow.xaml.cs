using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Lector.App.SentenceStudio;

namespace Lector.App;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty CompactConversationCardsProperty = DependencyProperty.Register(
        nameof(CompactConversationCards), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    private enum Section { Chats, Archive, Settings }
    private enum ArchiveScope { Chats, Syntax }

    private readonly ConversationManager conversations;
    private readonly SettingsStore settingsStore;
    private readonly SentenceStudioSessions studioSessions;
    private SentenceStudioArchive? conversationArchive;
    private Section current;
    private ArchiveScope archiveScope;
    private bool chatCardsDirty = true;
    private string statusKey = "Main.Loading";
    private object?[] statusArgs = [];

    public event Action? SettingsRequested;
    public event Action? FloatRequested;

    internal ChatSurface Surface => Chat;

    public bool CompactConversationCards
    {
        get => (bool)GetValue(CompactConversationCardsProperty);
        private set => SetValue(CompactConversationCardsProperty, value);
    }

    internal MainWindow(ConversationManager conversations, SettingsStore settingsStore, bool compactConversationCards,
        SentenceStudioSessions studioSessions)
    {
        this.conversations = conversations;
        this.settingsStore = settingsStore;
        this.studioSessions = studioSessions;
        CompactConversationCards = compactConversationCards;
        InitializeComponent();
        SentenceStudioHost.IsVisibleChanged += (_, _) => RefreshNavigation();
        DataContext = conversations;
        Localizer.Changed += LanguageChanged;
        conversations.ConversationsChanged += Conversations_Changed;
        conversations.PropertyChanged += ConversationState_Changed;
        ChatGallery.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true && chatCardsDirty)
                RefreshConversationCards();
        };
        Closed += (_, _) =>
        {
            studioSessions.Hide(this, restoreWindow: false);
            Localizer.Changed -= LanguageChanged;
            conversations.ConversationsChanged -= Conversations_Changed;
            conversations.PropertyChanged -= ConversationState_Changed;
            conversationArchive?.Close();
        };
        ShowSection(Section.Chats);
        RefreshStatus();
    }

    internal void ShowChats()
    {
        studioSessions.Hide(this);
        ShowSection(Section.Chats);
        ChatGallery.Visibility = Visibility.Collapsed;
        ChatDetail.Visibility = Visibility.Visible;
    }
    internal void RestoreNavigation() => RefreshNavigation();

    internal void ShowHome()
    {
        studioSessions.Hide(this);
        ShowSection(Section.Chats);
        ShowGallery();
    }

    private void Home_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void SentenceStudio_Click(object sender, RoutedEventArgs e) => ShowSentenceStudio();

    internal SentenceStudioWorkspace ShowSentenceStudio() =>
        studioSessions.Show(this, WorkspaceContent, SentenceStudioHost, conversations);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (studioSessions.TryEscape(this) ||
            (conversationArchive is { IsVisible: true } archive && archive.TryEscape())))
            e.Handled = true;
    }

    public void SetStatus(string key, params object?[] args)
    {
        statusKey = key;
        statusArgs = args;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var showStatus = statusKey is "Main.ShortcutWarning" or "Main.CaptureError" or "Main.SettingsError" or "Chat.AttachmentFailed" or
            "Chat.LocalError" or "Common.LocalOperationFailed";
        StatusText.Text = showStatus ? Localizer.Text(statusKey, statusArgs) : "";
        StatusFooter.Visibility = showStatus ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LanguageChanged(object? sender, EventArgs args)
    {
        RefreshStatus();
        InvalidateConversationCards();
        if (current == Section.Archive && conversationArchive is { } archive)
            await archive.RefreshAsync();
    }

    private void ShowSection(Section section)
    {
        if (current == Section.Archive && section == Section.Chats)
            conversationArchive?.Close();
        current = section;
        ChatsPage.Visibility = current == Section.Chats ? Visibility.Visible : Visibility.Collapsed;
        ArchivePage.Visibility = current == Section.Archive ? Visibility.Visible : Visibility.Collapsed;
        RefreshNavigation();
    }

    private void RefreshNavigation()
    {
        var studioOpen = studioSessions.IsOpen(this);
        ChatsTab.IsChecked = !studioOpen && current == Section.Chats;
        ArchiveTab.IsChecked = !studioOpen && current == Section.Archive;
        SettingsTab.IsChecked = false;
    }

    private async void Navigate_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string name } || !Enum.TryParse<Section>(name, out var section))
            return;
        switch (section)
        {
            case Section.Chats:
                ShowHome();
                break;
            case Section.Archive:
                await OpenArchiveAsync(studioSessions.IsOpen(this) ? ArchiveScope.Syntax : archiveScope);
                break;
            case Section.Settings:
                SettingsRequested?.Invoke();
                break;
        }
    }

    private async void ArchiveScope_Click(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleButton { Tag: string name } && Enum.TryParse<ArchiveScope>(name, out var scope))
            await OpenArchiveAsync(scope);
    }

    private async Task OpenArchiveAsync(ArchiveScope scope)
    {
        IReadingArchive? store = scope == ArchiveScope.Syntax ? studioSessions.Archive : conversations.OpenArchive();
        if (store is null)
            return;
        studioSessions.Hide(this);
        ShowSection(Section.Archive);
        ArchiveChats.IsChecked = scope == ArchiveScope.Chats;
        ArchiveSyntax.IsChecked = scope == ArchiveScope.Syntax;
        if (conversationArchive is null)
        {
            conversationArchive = new SentenceStudioArchive();
            conversationArchive.OpenRequested += OpenArchiveEntryAsync;
            ConversationArchiveHost.Content = conversationArchive;
        }
        else if (archiveScope != scope)
            conversationArchive.Close();
        archiveScope = scope;
        await conversationArchive.OpenAsync(store);
    }

    private Task OpenArchiveEntryAsync(ArchiveEntry entry) => archiveScope == ArchiveScope.Syntax
        ? ShowSentenceStudio().OpenSavedAnalysisAsync(entry)
        : OpenChatAsync(Guid.Parse(entry.Path));

    private void Float_Click(object sender, RoutedEventArgs args) => FloatRequested?.Invoke();
    private void New_Click(object sender, RoutedEventArgs args) => StartNewChat();

    internal void StartNewChat()
    {
        if (conversations.StartNewDraft())
        {
            studioSessions.Hide(this);
            ShowChats();
        }
    }

    private void ShowGallery()
    {
        ChatDetail.Visibility = Visibility.Collapsed;
        ChatGallery.Visibility = Visibility.Visible;
        SetChatSelection(false);
    }

    private bool IsSelectingChats => ConversationCards.SelectionMode == SelectionMode.Multiple;

    private void SelectChats_Click(object sender, RoutedEventArgs args) => SetChatSelection(!IsSelectingChats);

    private void SetChatSelection(bool selecting)
    {
        ConversationCards.UnselectAll();
        ConversationCards.SelectionMode = selecting ? SelectionMode.Multiple : SelectionMode.Single;
        SelectChatsButton.SetResourceReference(ContentControl.ContentProperty,
            selecting ? "Common.Cancel" : "Main.SelectChats");
        DeleteChatsButton.Visibility = ChatSelectionCount.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        NewChatButton.Visibility = selecting ? Visibility.Collapsed : Visibility.Visible;
        RefreshChatSelection();
    }

    private async void ChatCard_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ConversationRow row })
            return;
        if (IsSelectingChats)
        {
            if (ConversationCards.SelectedItems.Contains(row)) ConversationCards.SelectedItems.Remove(row);
            else ConversationCards.SelectedItems.Add(row);
            return;
        }
        await OpenChatAsync(row.Id);
    }

    internal async Task OpenChatAsync(Guid id)
    {
        await conversations.SelectAsync(id);
        if (conversations.ActiveId == id)
        {
            studioSessions.Hide(this);
            ShowChats();
        }
    }

    private void ChatCardMenu_Opened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu)
            return;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.IsCheckable)
                item.IsChecked = (item.Tag is "Compact") == CompactConversationCards;
            else
                item.IsEnabled = !conversations.HasLocalOperation;
        }
    }

    private async void RenameCard_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: ConversationRow row })
            await ConversationDialogs.RenameCardAsync(this, conversations, row);
    }

    private void ChatCardMode_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem item)
            return;

        item.IsChecked = true;
        var compact = item.Tag is "Compact";
        if (compact == CompactConversationCards)
            return;

        CompactConversationCards = compact;
        try { settingsStore.Write(settingsStore.Read() with { CompactConversationCards = compact }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SetStatus("Common.LocalOperationFailed");
        }
    }

    private async void DeleteChats_Click(object sender, RoutedEventArgs args)
    {
        var ids = ConversationCards.SelectedItems.Cast<ConversationRow>().Select(row => row.Id).ToArray();
        if (ids.Length == 0 || !conversations.CanDeleteMany)
            return;
        if (LocalizedDialog.Choose(this, "Main.DeleteSelectedChats", Localizer.Text("Main.ConfirmDeleteChats", ids.Length),
                destructive: true, "Main.DeleteSelectedChats", "Common.Cancel") != 0)
            return;
        if (await conversations.DeleteManyAsync(ids))
            SetChatSelection(false);
    }

    private void ChatCards_SelectionChanged(object sender, SelectionChangedEventArgs args) => RefreshChatSelection();

    private void RefreshChatSelection()
    {
        var count = ConversationCards.SelectedItems.Count;
        ChatSelectionCount.Text = Localizer.Text("Main.SelectedChats", count);
        DeleteChatsButton.IsEnabled = IsSelectingChats && count > 0 && conversations.CanDeleteMany;
        NewChatButton.IsEnabled = !conversations.HasLocalOperation;
    }

    private void RefreshConversationCards()
    {
        var selected = IsSelectingChats
            ? ConversationCards.SelectedItems.Cast<ConversationRow>().Select(row => row.Id).ToHashSet()
            : [];
        var rows = conversations.Recent;
        RenderConversationCards(rows, selected);
        chatCardsDirty = false;
    }

    private void InvalidateConversationCards()
    {
        chatCardsDirty = true;
        if (ChatGallery.IsVisible)
            RefreshConversationCards();
    }

    private void RenderConversationCards(IReadOnlyList<ConversationRow> rows, HashSet<Guid> selected)
    {
        ConversationCards.ItemsSource = rows;
        foreach (var row in rows.Where(row => selected.Contains(row.Id)))
            ConversationCards.SelectedItems.Add(row);
        EmptyChatGallery.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectChatsButton.IsEnabled = rows.Count != 0 || IsSelectingChats;
        RefreshChatSelection();
    }

    private void Manage_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
    private void ManageMenu_Opened(object sender, RoutedEventArgs args) => ((ContextMenu)sender).DataContext = conversations;
    private async void Rename_Click(object sender, RoutedEventArgs args) => await ConversationDialogs.RenameAsync(this, conversations);
    private async void Archive_Click(object sender, RoutedEventArgs args) => await conversations.ToggleArchiveAsync();
    private async void Edit_Click(object sender, RoutedEventArgs args) => await ConversationDialogs.EditAsync(this, conversations);
    private async void Delete_Click(object sender, RoutedEventArgs args) => await ConversationDialogs.DeleteAsync(this, conversations);

    private async void Conversations_Changed(object? sender, EventArgs args)
    {
        InvalidateConversationCards();
        if (current == Section.Archive && archiveScope == ArchiveScope.Chats && conversationArchive is { } archive)
            await archive.RefreshAsync();
    }

    private void ConversationState_Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationManager.CanDeleteMany))
        {
            RefreshChatSelection();
            conversationArchive?.RefreshDeleteState();
        }
    }
}
