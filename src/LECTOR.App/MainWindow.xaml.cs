using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Lector.App.SentenceStudio;

namespace Lector.App;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty CompactConversationCardsProperty = DependencyProperty.Register(
        nameof(CompactConversationCards), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    private enum Section { Chats, History, Settings }
    private sealed record CategoryFilter(string Label, string? Category, bool IsAll = false);

    private readonly ConversationManager conversations;
    private readonly SettingsStore settingsStore;
    private readonly SentenceStudioSessions studioSessions;
    private readonly DispatcherTimer historyTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private CancellationTokenSource? historySearch;
    private Section current;
    private bool chatCardsDirty = true;
    private bool refreshingChatCategories;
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
        historyTimer.Tick += async (_, _) => { historyTimer.Stop(); await UpdateHistoryAsync(); };
        InitializeComponent();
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
            historyTimer.Stop();
            historySearch?.Cancel();
        };
        ShowSection(Section.Chats);
        RefreshStatus();
    }

    internal void ShowChats()
    {
        ShowSection(Section.Chats);
        ChatGallery.Visibility = Visibility.Collapsed;
        ChatDetail.Visibility = Visibility.Visible;
    }
    internal void RestoreNavigation() => ShowSection(current);

    internal void ShowHome()
    {
        ShowSection(Section.Chats);
        ShowGallery();
    }

    private void Home_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void SentenceStudio_Click(object sender, RoutedEventArgs e) => ShowSentenceStudio();

    internal SentenceStudioWorkspace ShowSentenceStudio() =>
        studioSessions.Show(this, MainNavigation, SentenceStudioHost, conversations);

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && studioSessions.TryEscape(this))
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

    private void LanguageChanged(object? sender, EventArgs args)
    {
        RefreshStatus();
        HistoryList.Items.Refresh();
        InvalidateConversationCards();
    }

    private void ShowSection(Section section)
    {
        if (section != Section.Settings)
            current = section;
        ChatsTab.IsChecked = section == Section.Chats;
        HistoryTab.IsChecked = section == Section.History;
        SettingsTab.IsChecked = section == Section.Settings;
        ChatsPage.Visibility = current == Section.Chats ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = current == Section.History ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Navigate_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string name } || !Enum.TryParse<Section>(name, out var section))
            return;
        ShowSection(section);
        switch (section)
        {
            case Section.Chats:
                ShowGallery();
                break;
            case Section.History:
                await UpdateHistoryAsync();
                break;
            case Section.Settings:
                SettingsRequested?.Invoke();
                break;
        }
    }

    private void Float_Click(object sender, RoutedEventArgs args) => FloatRequested?.Invoke();
    private void New_Click(object sender, RoutedEventArgs args) => StartNewChat();

    internal void StartNewChat()
    {
        if (conversations.StartNewDraft())
        {
            studioSessions.Hide(this);
            ChatCategoryFilter.SelectedIndex = 0;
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

        var hasCategory = menu.PlacementTarget is FrameworkElement { DataContext: ConversationRow { Category: not null } };
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.IsCheckable)
                item.IsChecked = (item.Tag is "Compact") == CompactConversationCards;
            else
                item.IsEnabled = !conversations.HasLocalOperation && (item.Tag is not "RemoveCategory" || hasCategory);
        }
    }

    private async void RenameCard_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: ConversationRow row })
            await ConversationDialogs.RenameCardAsync(this, conversations, row);
    }

    private async void SetCardCategory_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: ConversationRow row })
            await ConversationDialogs.CategorizeCardAsync(this, conversations, row, CategoryNames(conversations.Recent));
    }

    private async void RemoveCardCategory_Click(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: ConversationRow { Category: not null } row })
            await conversations.SetCategoryAsync(row.Id, null);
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
        RefreshCategoryOptions(rows);
        RenderConversationCards(rows, selected);
        chatCardsDirty = false;
    }

    private void InvalidateConversationCards()
    {
        chatCardsDirty = true;
        if (ChatGallery.IsVisible)
            RefreshConversationCards();
    }

    private static string[] CategoryNames(IReadOnlyList<ConversationRow> rows) =>
        rows.Select(row => row.Category).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private void RefreshCategoryOptions(IReadOnlyList<ConversationRow> rows)
    {
        var previous = ChatCategoryFilter.SelectedItem as CategoryFilter;
        CategoryFilter[] options =
        [
            new(Localizer.Text("Main.BackToChats"), null, IsAll: true),
            new(Localizer.Text("Main.UncategorizedChats"), null),
            .. CategoryNames(rows).Select(name => new CategoryFilter(name, name))
        ];
        var selection = previous is { IsAll: false }
            ? options.FirstOrDefault(option => !option.IsAll &&
                string.Equals(option.Category, previous.Category, StringComparison.OrdinalIgnoreCase))
            : null;
        refreshingChatCategories = true;
        try
        {
            ChatCategoryFilter.ItemsSource = options;
            ChatCategoryFilter.SelectedItem = selection ?? options[0];
        }
        finally { refreshingChatCategories = false; }
    }

    private void ChatCategoryFilter_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!refreshingChatCategories && ConversationCards is not null)
        {
            ConversationCards.UnselectAll();
            RenderConversationCards(conversations.Recent, []);
        }
    }

    private void RenderConversationCards(IReadOnlyList<ConversationRow> allRows, HashSet<Guid> selected)
    {
        var filter = ChatCategoryFilter.SelectedItem as CategoryFilter;
        var rows = filter is { IsAll: false }
            ? allRows.Where(row => string.Equals(row.Category, filter.Category, StringComparison.OrdinalIgnoreCase)).ToArray()
            : allRows;
        ConversationCards.ItemsSource = rows;
        foreach (var row in rows.Where(row => selected.Contains(row.Id)))
            ConversationCards.SelectedItems.Add(row);
        EmptyChatGallery.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyChatGallery.SetResourceReference(TextBlock.TextProperty,
            filter is { IsAll: false } ? "Main.NoChatsInCategory" : "Main.NoChats");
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

    private void HistorySearch_Changed(object sender, TextChangedEventArgs args) => ScheduleHistory();
    private void HistoryFilter_Changed(object sender, SelectionChangedEventArgs args) => ScheduleHistory();
    private void Conversations_Changed(object? sender, EventArgs args)
    {
        InvalidateConversationCards();
        ScheduleHistory();
    }

    private void ConversationState_Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationManager.CanDeleteMany))
            RefreshChatSelection();
    }

    private void ScheduleHistory()
    {
        if (current != Section.History)
            return;
        historyTimer.Stop();
        historyTimer.Start();
    }

    private async Task UpdateHistoryAsync()
    {
        if (current != Section.History)
            return;
        using var request = new CancellationTokenSource();
        var previous = historySearch;
        historySearch = request;
        previous?.Cancel();
        try
        {
            bool? archived = HistoryFilter.SelectedIndex switch { 0 => false, 1 => true, _ => null };
            var results = await conversations.SearchAsync(HistorySearch.Text, archived, request.Token);
            if (!request.IsCancellationRequested)
            {
                HistoryList.ItemsSource = results;
                HistoryEmpty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception) { SetStatus("Chat.LocalError"); }
        finally
        {
            if (ReferenceEquals(historySearch, request))
                historySearch = null;
        }
    }

    private async void History_Open(object sender, MouseButtonEventArgs args) => await OpenHistoryAsync();
    private async void OpenHistory_Click(object sender, RoutedEventArgs args) => await OpenHistoryAsync();
    private async void History_KeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
            await OpenHistoryAsync();
    }
    private void HistorySelection_Changed(object sender, SelectionChangedEventArgs args) =>
        OpenHistoryButton.IsEnabled = HistoryList.SelectedItem is ConversationRow;

    private async Task OpenHistoryAsync()
    {
        if (HistoryList.SelectedItem is ConversationRow row)
        {
            await conversations.SelectAsync(row.Id);
            if (conversations.ActiveId == row.Id)
                ShowChats();
        }
    }
}
