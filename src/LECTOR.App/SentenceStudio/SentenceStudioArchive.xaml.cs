using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace Lector.App.SentenceStudio;

public partial class SentenceStudioArchive : UserControl
{
    private readonly record struct ScopeKey(Guid? Id, bool Uncategorized = false);
    private sealed record FolderRow(ScopeKey Key, string Name, int Count)
    {
        public Guid? Id => Key.Id;
    }
    private sealed record CategoryChoice(Guid? Id, string Name);
    private sealed record AnalysisRow(ArchiveEntry Entry, string? CategoryName)
    {
        public string Path => Entry.Path;
        public string Preview => Entry.Preview;
    }

    private readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    private IReadingArchive? archiveStore;
    private CancellationTokenSource? search;
    private HashSet<string>? textMatches;
    private IReadOnlyList<AnalysisRow> rows = [];
    private IReadOnlyList<CategoryChoice> choices = [];
    private ScopeKey scope;
    private ArchiveEntry[] entriesToClassify = [];
    private Guid? categoryToRename;
    private long revision;
    private bool busy;
    private bool refreshing;
    private bool adding;
    private bool selectingRecords;
    private bool selecting => adding || selectingRecords;
    private bool stacked;

    public SentenceStudioArchive() => InitializeComponent();

    internal event Func<ArchiveEntry, Task>? OpenRequested;

    internal Task OpenAsync(IReadingArchive store)
    {
        archiveStore = store;
        ArchiveChatFilter.Visibility = store is ConversationArchive ? Visibility.Visible : Visibility.Collapsed;
        Language = XmlLanguage.GetLanguage(Localizer.Language);
        return UpdateAsync();
    }

    internal Task RefreshAsync() => UpdateAsync();
    internal void RefreshDeleteState() => RefreshSelection();

    internal void Close()
    {
        revision++;
        archiveStore = null;
        search?.Cancel();
        textMatches = null;
        busy = false;
        ArchiveCategoryEditor.Visibility = Visibility.Collapsed;
        EndSelection();
        rows = [];
        choices = [];
        refreshing = true;
        try
        {
            ArchiveFolders.ItemsSource = null;
            ArchiveEntries.ItemsSource = null;
            ArchiveSearch.Clear();
        }
        finally { refreshing = false; }
    }

    internal bool TryEscape()
    {
        if (ArchiveCategoryMenu.IsOpen)
        {
            CloseCategoryMenu(restoreFocus: true);
            return true;
        }

        if (ArchiveCategoryEditor.IsVisible)
        {
            CloseCategoryEditor(restoreFocus: true);
            return true;
        }

        if (selecting && !busy)
        {
            var target = SelectionButton();
            EndSelection();
            RefreshEntries();
            target.Focus();
            return true;
        }

        return false;
    }

    private async Task UpdateAsync(Func<IReadingArchive, Task<ScopeKey?>>? change = null, Action? onSuccess = null)
    {
        if (busy || archiveStore is not { } store)
            return;

        var version = revision;
        busy = true;
        ArchiveLayout.IsEnabled = false;
        SetNotice(change is null ? "Studio.HistoryLoading" : null);
        try
        {
            var next = change is null ? null : await change(store);
            var archive = await store.ListArchiveAsync();
            if (revision != version)
                return;
            onSuccess?.Invoke();
            ShowArchive(archive, next ?? scope);
        }
        catch (ArgumentException) when (change is not null)
        {
            if (revision == version)
                SetNotice("Studio.ArchiveInvalidCategory");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or SqliteException)
        {
            if (revision == version && selectingRecords && change is not null)
            {
                try
                {
                    var archive = await store.ListArchiveAsync();
                    if (revision == version) ShowArchive(archive, scope);
                }
                catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or JsonException or SqliteException) { }
            }
            if (revision == version)
                SetNotice(change is null ? "Studio.ArchiveReadFailed" : "Studio.ArchiveWriteFailed");
        }
        finally
        {
            if (revision == version)
            {
                busy = false;
                ArchiveLayout.IsEnabled = true;
            }
        }
    }

    private void ShowArchive(ArchiveSnapshot archive, ScopeKey requestedScope)
    {
        var categories = archive.Categories.ToDictionary(category => category.Id, category => category.Name);
        var counts = archive.Entries.CountBy(entry => entry.CategoryId.GetValueOrDefault()).ToDictionary();
        var unclassified = Localizer.Text("Studio.ArchiveUnclassified");
        var folders = new List<FolderRow>
        {
            new(default, Localizer.Text(archiveStore is ConversationArchive ? "Main.BackToChats" : "Studio.ArchiveAll"), archive.Entries.Count),
            new(new(null, Uncategorized: true), unclassified, counts.GetValueOrDefault(Guid.Empty))
        };
        var targets = new List<CategoryChoice> { new(null, unclassified) };
        foreach (var category in archive.Categories)
        {
            folders.Add(new(new(category.Id), category.Name, counts.GetValueOrDefault(category.Id)));
            targets.Add(new(category.Id, category.Name));
        }

        choices = targets;
        rows = archive.Entries.Select(entry => new AnalysisRow(entry,
            entry.CategoryId is { } id ? categories.GetValueOrDefault(id) : null)).ToArray();
        pending.IntersectWith(rows.Select(row => row.Path));
        var selected = folders.FirstOrDefault(folder => folder.Key == requestedScope) ?? folders[0];
        scope = selected.Key;
        refreshing = true;
        try
        {
            ArchiveFolders.ItemsSource = folders;
            ArchiveFolders.SelectedItem = selected;
        }
        finally { refreshing = false; }
        RefreshEntries();
    }

    private void RefreshEntries()
    {
        if (archiveStore is null || refreshing || ArchiveEntries is null)
            return;

        var namedCategory = scope.Id.HasValue;
        var actions = namedCategory && !selecting ? Visibility.Visible : Visibility.Collapsed;
        RenameArchiveCategoryButton.Visibility = actions;
        DeleteArchiveCategoryButton.Visibility = actions;
        ArchiveAddButton.Visibility = actions;
        ArchiveSelectButton.Visibility = selecting ? Visibility.Collapsed : Visibility.Visible;
        ArchiveRecordActions.Visibility = selectingRecords ? Visibility.Visible : Visibility.Collapsed;
        ArchiveSelectionControls.Visibility = adding ? Visibility.Visible : Visibility.Collapsed;
        ArchiveEntries.ItemTemplate = (DataTemplate)Resources[selecting ? "ArchiveCandidate" : "ArchiveRecord"];
        ArchiveScopeHeading.Text = ArchiveFolders.SelectedItem is FolderRow folder
            ? adding ? Localizer.Text("Studio.ArchiveAddTo", folder.Name) : folder.Name
            : Localizer.Text("Studio.ArchiveAll");

        var candidates = FilterScope().ToArray();
        var text = ArchiveSearch.Text.Trim();
        var compare = Localizer.Culture.CompareInfo;
        const CompareOptions ignore = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var visible = text.Length == 0 ? candidates : candidates.Where(row =>
            compare.IndexOf(row.Preview, text, ignore) >= 0 ||
            textMatches?.Contains(row.Path) == true ||
            (row.Entry.Excerpt is { } preview && compare.IndexOf(preview, text, ignore) >= 0) ||
            (row.CategoryName is { } category && compare.IndexOf(category, text, ignore) >= 0)).ToArray();
        refreshing = true;
        try
        {
            ArchiveEntries.ItemsSource = visible;
            ArchiveSelectButton.IsEnabled = visible.Length > 0;
            if (selecting && pending.Count > 0)
                foreach (var row in visible.Where(row => pending.Contains(row.Path)))
                    ArchiveEntries.SelectedItems.Add(row);
        }
        finally { refreshing = false; }
        SetNotice(visible.Length == 0
            ? candidates.Length > 0 ? "Studio.ArchiveNoMatches" : adding ? "Studio.ArchiveNoCandidates" : "Studio.ArchiveNoEntries"
            : adding ? "Studio.ArchivePick" : null);
        RefreshSelection();
    }

    private IEnumerable<AnalysisRow> FilterScope()
    {
        var filtered = archiveStore is ConversationArchive && ArchiveChatFilter.SelectedIndex is 1 or 2
            ? rows.Where(row => row.Entry.IsArchived == (ArchiveChatFilter.SelectedIndex == 2)) : rows;
        if (adding) return filtered.Where(row => row.Entry.CategoryId != scope.Id);
        if (scope.Id is { } category) return filtered.Where(row => row.Entry.CategoryId == category);
        return scope.Uncategorized ? filtered.Where(row => row.Entry.CategoryId is null) : filtered;
    }

    private void RefreshSelection()
    {
        ArchiveAddSelectedButton.IsEnabled = adding && pending.Count > 0;
        ArchiveAddSelectedButton.Content = pending.Count == 0
            ? Localizer.Text("Studio.ArchiveAddSelected")
            : Localizer.Text("Studio.ArchiveSelectionCount", pending.Count);
        var selectedCount = ArchiveEntries.SelectedItems.Count;
        ArchiveSelectAllButton.IsEnabled = selectingRecords && ArchiveEntries.Items.Count > 0;
        ArchiveClassifySelectedButton.IsEnabled = selectingRecords && selectedCount > 0;
        ArchiveDeleteSelectedButton.IsEnabled = selectingRecords && selectedCount > 0 &&
            (archiveStore is not ConversationArchive chats || chats.CanDelete);
        ArchiveDeleteSelectedButton.Content = selectedCount == 0
            ? Localizer.Text("Studio.ArchiveDeleteEntries")
            : Localizer.Text("Studio.ArchiveDeleteCount", selectedCount);
    }

    private void SetNotice(string? key)
    {
        ArchiveNotice.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
        if (key is not null)
            ArchiveNotice.SetResourceReference(TextBlock.TextProperty, key);
    }

    private void Folder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || ArchiveFolders.SelectedItem is not FolderRow folder)
            return;
        scope = folder.Key;
        EndSelection();
        CloseCategoryEditor(restoreFocus: false);
        RefreshEntries();
    }

    private async void Search_Changed(object sender, TextChangedEventArgs e)
    {
        search?.Cancel();
        textMatches = null;
        if (selectingRecords) pending.Clear();
        RefreshEntries();
        if (refreshing || archiveStore is not ConversationArchive chats || ArchiveSearch.Text.Trim() is not { Length: > 0 } query)
            return;
        using var request = new CancellationTokenSource();
        search = request;
        try
        {
            await Task.Delay(170, request.Token);
            var matches = await chats.SearchAsync(query, request.Token);
            if (request.IsCancellationRequested) return;
            textMatches = matches;
            RefreshEntries();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or SqliteException)
        {
            if (!request.IsCancellationRequested) SetNotice("Studio.ArchiveReadFailed");
        }
        finally { if (ReferenceEquals(search, request)) search = null; }
    }

    private void ChatFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (archiveStore is not ConversationArchive) return;
        if (selectingRecords) pending.Clear();
        RefreshEntries();
    }

    private void Entry_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || !selecting)
            return;
        foreach (var row in e.RemovedItems.OfType<AnalysisRow>())
            pending.Remove(row.Path);
        foreach (var row in e.AddedItems.OfType<AnalysisRow>())
            pending.Add(row.Path);
        RefreshSelection();
    }

    private void AddEntries_Click(object sender, RoutedEventArgs e)
    {
        if (scope.Id is null || busy)
            return;
        CloseCategoryEditor(restoreFocus: false);
        adding = true;
        pending.Clear();
        ArchiveSearch.Clear();
        RefreshEntries();
        ArchiveEntries.Focus();
    }

    private void EndSelection()
    {
        CloseCategoryMenu(restoreFocus: false);
        adding = selectingRecords = false;
        pending.Clear();
    }

    private void CancelSelection_Click(object sender, RoutedEventArgs e)
    {
        var target = SelectionButton();
        EndSelection();
        RefreshEntries();
        target.Focus();
    }

    private Button SelectionButton() => selectingRecords ? ArchiveSelectButton : ArchiveAddButton;

    private void SelectRecords_Click(object sender, RoutedEventArgs e)
    {
        if (busy || selecting) return;
        CloseCategoryEditor(restoreFocus: false);
        selectingRecords = true;
        pending.Clear();
        RefreshEntries();
        ArchiveEntries.Focus();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => ArchiveEntries.SelectAll();

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var entries = ArchiveEntries.SelectedItems.OfType<AnalysisRow>().Select(row => row.Entry).ToArray();
        if (!selectingRecords || busy || entries.Length == 0 || Window.GetWindow(this) is not { } owner ||
            LocalizedDialog.Choose(owner, "Studio.ArchiveDeleteEntries", Localizer.Text("Studio.ArchiveDeleteEntryConfirm", entries.Length),
                destructive: true, "Studio.ArchiveDeleteEntries", "Common.Cancel") != 0) return;
        await UpdateAsync(async store =>
        {
            await store.DeleteManyAsync(entries);
            return null;
        }, EndSelection);
    }

    private async void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!adding || scope.Id is not { } category || pending.Count == 0)
            return;

        var entries = rows.Where(row => pending.Contains(row.Path)).Select(row => row.Entry).ToArray();
        await MoveEntriesAsync(entries, category);
    }

    private async void OpenEntry_Click(object sender, RoutedEventArgs e)
    {
        if (!busy && !selecting && sender is Button { DataContext: AnalysisRow row } && OpenRequested is { } open)
            await open(row.Entry);
    }

    private void ClassifySelected_Click(object sender, RoutedEventArgs e)
    {
        if (busy || !selectingRecords || ArchiveEntries.SelectedItems.Count == 0)
            return;

        var entries = ArchiveEntries.SelectedItems.Cast<AnalysisRow>().Select(row => row.Entry).ToArray();
        entriesToClassify = entries;
        var firstCategory = entries[0].CategoryId;
        ArchiveCategoryMenu.PlacementTarget = ArchiveClassifySelectedButton;
        ArchiveCategoryChoices.ItemsSource = choices;
        ArchiveCategoryChoices.SelectedItem = entries.All(entry => entry.CategoryId == firstCategory)
            ? choices.FirstOrDefault(choice => choice.Id == firstCategory) : null;
        ArchiveCategoryMenu.IsOpen = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!ArchiveCategoryMenu.IsOpen || entriesToClassify != entries)
                return;
            if (ArchiveCategoryChoices.SelectedItem is { } item)
                ArchiveCategoryChoices.ScrollIntoView(item);
            ArchiveCategoryChoices.Focus();
        }));
    }

    private async void ChooseCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CategoryChoice choice })
            await ClassifyEntriesAsync(choice);
    }

    private async Task ClassifyEntriesAsync(CategoryChoice choice)
    {
        if (busy || !selectingRecords || !ArchiveCategoryMenu.IsOpen || entriesToClassify.Length == 0)
            return;
        var entries = entriesToClassify;
        CloseCategoryMenu(restoreFocus: true);
        if (entries.Any(entry => entry.CategoryId != choice.Id))
            await MoveEntriesAsync(entries, choice.Id);
    }

    private Task MoveEntriesAsync(IReadOnlyList<ArchiveEntry> entries, Guid? category) =>
        UpdateAsync(async store =>
        {
            await store.SetCategoryAsync(entries, category);
            return null;
        }, EndSelection);

    private async void CategoryMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseCategoryMenu(restoreFocus: true);
        }
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is not Button &&
            ArchiveCategoryChoices.SelectedItem is CategoryChoice choice)
        {
            e.Handled = true;
            await ClassifyEntriesAsync(choice);
        }
    }

    private void CloseCategoryMenu(bool restoreFocus)
    {
        var target = ArchiveCategoryMenu.PlacementTarget;
        ArchiveCategoryMenu.IsOpen = false;
        if (restoreFocus)
            target?.Focus();
    }

    private void CategoryMenu_Closed(object? sender, EventArgs e)
    {
        ArchiveCategoryMenu.PlacementTarget = null;
        ArchiveCategoryChoices.ItemsSource = null;
        entriesToClassify = [];
    }

    private void NewCategory_Click(object sender, RoutedEventArgs e) => OpenCategoryEditor(null, "");

    private void RenameCategory_Click(object sender, RoutedEventArgs e)
    {
        if (ArchiveFolders.SelectedItem is FolderRow { Id: { } id } folder)
            OpenCategoryEditor(id, folder.Name);
    }

    private void OpenCategoryEditor(Guid? category, string name)
    {
        if (selecting)
        {
            EndSelection();
            RefreshEntries();
        }

        categoryToRename = category;
        ArchiveCategoryEditor.Visibility = Visibility.Visible;
        ArchiveCategoryName.Text = name;
        ArchiveCategoryName.Focus();
        ArchiveCategoryName.SelectAll();
    }

    private void CloseCategoryEditor(bool restoreFocus)
    {
        if (!ArchiveCategoryEditor.IsVisible)
            return;
        var target = categoryToRename.HasValue ? RenameArchiveCategoryButton : NewArchiveCategoryButton;
        ArchiveCategoryEditor.Visibility = Visibility.Collapsed;
        ArchiveCategoryName.Clear();
        categoryToRename = null;
        if (restoreFocus)
            target.Focus();
    }

    private async void CategoryName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await SaveCategoryAsync();
    }

    private async void SaveCategory_Click(object sender, RoutedEventArgs e) => await SaveCategoryAsync();
    private void CancelCategory_Click(object sender, RoutedEventArgs e) => CloseCategoryEditor(restoreFocus: true);

    private Task SaveCategoryAsync()
    {
        var name = ArchiveCategoryName.Text;
        var id = categoryToRename;
        return UpdateAsync(async store =>
        {
            if (id is { } category)
            {
                await store.RenameCategoryAsync(category, name);
                return new ScopeKey(category);
            }

            var created = await store.CreateCategoryAsync(name);
            return new ScopeKey(created.Id);
        }, () => CloseCategoryEditor(restoreFocus: false));
    }

    private async void DeleteCategory_Click(object sender, RoutedEventArgs e)
    {
        if (scope.Id is not { } category || Window.GetWindow(this) is not { } owner ||
            !LocalizedDialog.Confirm(owner, "Studio.ArchiveDelete", "Studio.ArchiveDeleteConfirm", destructive: true))
            return;

        await UpdateAsync(async store =>
        {
            await store.DeleteCategoryAsync(category);
            return new ScopeKey(null, Uncategorized: true);
        }, () => CloseCategoryEditor(restoreFocus: false));
    }

    private void Archive_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width > 0 && e.NewSize.Width < 545;
        if (ArchiveLayout is null || narrow == stacked)
            return;
        stacked = narrow;
        ArchiveSidebarColumn.Width = narrow ? new(1, GridUnitType.Star) : new(174);
        ArchiveDividerColumn.Width = narrow ? new(0) : new(14);
        ArchiveContentsColumn.Width = narrow ? new(0) : new(1, GridUnitType.Star);
        ArchiveSidebarRow.Height = narrow ? GridLength.Auto : new(1, GridUnitType.Star);
        ArchiveContentsRow.Height = narrow ? new(1, GridUnitType.Star) : new(0);
        ArchiveFolders.MaxHeight = narrow ? 98 : double.PositiveInfinity;
        ArchiveContents.Margin = narrow ? new(0, 10, 0, 0) : new(0);
        Grid.SetColumn(ArchiveContents, narrow ? 0 : 2);
        Grid.SetRow(ArchiveContents, narrow ? 1 : 0);
    }
}
