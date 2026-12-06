using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Lector.App.SentenceStudio;

public partial class SentenceStudioArchive : UserControl
{
    private readonly record struct ScopeKey(Guid? Id, bool Uncategorized = false);
    private sealed record FolderRow(ScopeKey Key, string Name, int Count)
    {
        public Guid? Id => Key.Id;
    }
    private sealed record CategoryChoice(Guid? Id, string Name);
    private sealed record AnalysisRow(SentenceStudioHistory.Entry Entry, string? CategoryName)
    {
        public string Path => Entry.Path;
        public string Preview => Entry.Preview;
        public DateTime UpdatedAt => Entry.UpdatedAt;
        public string CategoryNote => CategoryName is null ? "" : "  ·  " + CategoryName;
    }

    private readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    private SentenceStudioHistory? history;
    private IReadOnlyList<AnalysisRow> rows = [];
    private IReadOnlyList<CategoryChoice> choices = [];
    private ScopeKey scope;
    private SentenceStudioHistory.Entry? entryToClassify;
    private Guid? categoryToRename;
    private long revision;
    private bool busy;
    private bool refreshing;
    private bool adding;
    private bool stacked;

    public SentenceStudioArchive() => InitializeComponent();

    internal event Func<SentenceStudioHistory.Entry, Task>? OpenRequested;

    internal Task OpenAsync(SentenceStudioHistory store)
    {
        history = store;
        Language = XmlLanguage.GetLanguage(Localizer.Language);
        return UpdateAsync();
    }

    internal void Close()
    {
        revision++;
        history = null;
        busy = false;
        entryToClassify = null;
        ArchiveCategoryMenu.IsOpen = false;
        ArchiveCategoryEditor.Visibility = Visibility.Collapsed;
        adding = false;
        pending.Clear();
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

        if (adding && !busy)
        {
            StopAdding();
            RefreshEntries();
            ArchiveAddButton.Focus();
            return true;
        }

        return false;
    }

    private async Task UpdateAsync(Func<SentenceStudioHistory, Task<ScopeKey?>>? change = null, Action? onSuccess = null)
    {
        if (busy || history is not { } store)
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (revision == version)
                SetNotice(change is null ? "Studio.HistoryReadFailed" : "Studio.ArchiveWriteFailed");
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

    private void ShowArchive(SentenceStudioHistory.Archive archive, ScopeKey requestedScope)
    {
        var categories = archive.Categories.ToDictionary(category => category.Id, category => category.Name);
        var counts = archive.Entries.CountBy(entry => entry.CategoryId.GetValueOrDefault()).ToDictionary();
        var unclassified = Localizer.Text("Studio.ArchiveUnclassified");
        var folders = new List<FolderRow>
        {
            new(default, Localizer.Text("Studio.ArchiveAll"), archive.Entries.Count),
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
        if (history is null || refreshing || ArchiveEntries is null)
            return;

        var namedCategory = scope.Id.HasValue;
        var actions = namedCategory && !adding ? Visibility.Visible : Visibility.Collapsed;
        RenameArchiveCategoryButton.Visibility = actions;
        DeleteArchiveCategoryButton.Visibility = actions;
        ArchiveAddButton.Visibility = actions;
        ArchiveSelectionControls.Visibility = adding ? Visibility.Visible : Visibility.Collapsed;
        ArchiveEntries.ItemTemplate = (DataTemplate)Resources[adding ? "ArchiveCandidate" : "ArchiveRecord"];
        ArchiveScopeHeading.Text = ArchiveFolders.SelectedItem is FolderRow folder
            ? adding ? Localizer.Text("Studio.ArchiveAddTo", folder.Name) : folder.Name
            : Localizer.Text("Studio.ArchiveAll");

        var candidates = FilterScope().ToArray();
        var text = ArchiveSearch.Text.Trim();
        var compare = Localizer.Culture.CompareInfo;
        const CompareOptions ignore = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var visible = text.Length == 0 ? candidates : candidates.Where(row =>
            compare.IndexOf(row.Preview, text, ignore) >= 0 ||
            (row.CategoryName is { } category && compare.IndexOf(category, text, ignore) >= 0)).ToArray();
        refreshing = true;
        try
        {
            ArchiveEntries.ItemsSource = visible;
            if (adding && pending.Count > 0)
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
        if (adding)
            return rows.Where(row => row.Entry.CategoryId != scope.Id);
        if (scope.Id is { } category)
            return rows.Where(row => row.Entry.CategoryId == category);
        return scope.Uncategorized ? rows.Where(row => row.Entry.CategoryId is null) : rows;
    }

    private void RefreshSelection()
    {
        ArchiveAddSelectedButton.IsEnabled = adding && pending.Count > 0;
        ArchiveAddSelectedButton.Content = pending.Count == 0
            ? Localizer.Text("Studio.ArchiveAddSelected")
            : Localizer.Text("Studio.ArchiveSelectionCount", pending.Count);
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
        StopAdding();
        CloseCategoryEditor(restoreFocus: false);
        RefreshEntries();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => RefreshEntries();

    private void Entry_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshing || !adding)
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

    private void StopAdding()
    {
        adding = false;
        pending.Clear();
    }

    private void CancelAdding_Click(object sender, RoutedEventArgs e)
    {
        StopAdding();
        RefreshEntries();
        ArchiveAddButton.Focus();
    }

    private async void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!adding || scope.Id is not { } category || pending.Count == 0)
            return;

        var entries = rows.Where(row => pending.Contains(row.Path)).Select(row => row.Entry).ToArray();
        await UpdateAsync(async store =>
        {
            await store.SetCategoryAsync(entries, category);
            return new ScopeKey(category);
        }, StopAdding);
    }

    private async void OpenEntry_Click(object sender, RoutedEventArgs e)
    {
        if (!busy && !adding && sender is Button { DataContext: AnalysisRow row } && OpenRequested is { } open)
            await open(row.Entry);
    }

    private void ClassifyEntry_Click(object sender, RoutedEventArgs e)
    {
        if (busy || adding || sender is not Button { DataContext: AnalysisRow row } anchor)
            return;
        entryToClassify = row.Entry;
        ArchiveCategoryMenu.PlacementTarget = anchor;
        ArchiveCategoryChoices.ItemsSource = choices;
        ArchiveCategoryChoices.SelectedItem = choices.FirstOrDefault(choice => choice.Id == row.Entry.CategoryId);
        ArchiveCategoryMenu.IsOpen = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!ArchiveCategoryMenu.IsOpen || entryToClassify != row.Entry)
                return;
            if (ArchiveCategoryChoices.SelectedItem is { } item)
                ArchiveCategoryChoices.ScrollIntoView(item);
            ArchiveCategoryChoices.Focus();
        }));
    }

    private async void ChooseEntryCategory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: CategoryChoice choice })
            await SetEntryCategoryAsync(choice);
    }

    private async Task SetEntryCategoryAsync(CategoryChoice choice)
    {
        if (entryToClassify is not { } entry)
            return;
        CloseCategoryMenu(restoreFocus: true);
        if (entry.CategoryId == choice.Id)
            return;
        await UpdateAsync(async store =>
        {
            await store.SetCategoryAsync([entry], choice.Id);
            return null;
        });
    }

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
            await SetEntryCategoryAsync(choice);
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
        entryToClassify = null;
    }

    private void NewCategory_Click(object sender, RoutedEventArgs e) => OpenCategoryEditor(null, "");

    private void RenameCategory_Click(object sender, RoutedEventArgs e)
    {
        if (ArchiveFolders.SelectedItem is FolderRow { Id: { } id } folder)
            OpenCategoryEditor(id, folder.Name);
    }

    private void OpenCategoryEditor(Guid? category, string name)
    {
        if (adding)
        {
            StopAdding();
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
