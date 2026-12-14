using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Selection;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Lector.App.DesktopUi;
using static Lector.App.Localizer;

namespace Lector.App;

internal sealed class ArchiveWindow : Window
{
    internal ArchiveWindow(string title, IReadingArchive archive, Func<ArchiveEntry, Task> open,
        Func<string, CancellationToken, Task<HashSet<string>>>? search = null)
    {
        Title = title;
        Width = 900;
        Height = 620;
        MinWidth = 440;
        MinHeight = 310;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var view = new ArchiveView(title, archive, open, search) { Margin = new Thickness(16) };
        Content = view;
        view.OpenedEntry += Close;
    }
}

internal sealed class ArchiveView : UserControl
{
    private sealed record Scope(Guid? Id, string Name, int Count, bool Uncategorized = false);
    private readonly IReadingArchive archive;
    private readonly Func<ArchiveEntry, Task> open;
    private readonly Func<string, CancellationToken, Task<HashSet<string>>>? search;
    private readonly ListBox folders = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly ListBox entries = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle };
    private readonly TextBox query = Input();
    private readonly ComboBox state = new();
    private readonly TextBlock scopeHeading = DesktopUi.Text(null, 17, true);
    private readonly TextBlock notice = DesktopUi.Text(null);
    private readonly TextBox categoryName = Input();
    private readonly TextBlock categoryHeading = DesktopUi.Text(null, 14, true);
    private readonly Button select;
    private readonly Button rename;
    private readonly Button deleteCategory;
    private readonly Button addEntries;
    private readonly Button classify;
    private readonly Button delete;
    private readonly Button addSelected;
    private readonly WrapPanel selectionActions;
    private readonly WrapPanel addActions;
    private readonly Control categoryEditor;
    private readonly Grid layout = new();
    private readonly DockPanel side = new();
    private readonly DockPanel contents = new();
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private ArchiveSnapshot snapshot = new([], []);
    private ArchiveEntry[] visible = [];
    private HashSet<string>? textMatches;
    private Scope? scope;
    private Guid? editingCategory;
    private CancellationTokenSource? filtering;
    private bool refreshing;
    private bool selecting;
    private bool adding;
    private bool busy;
    private bool active;
    private bool stacked;

    internal event Action? OpenedEntry;

    internal ArchiveView(string title, IReadingArchive archive, Func<ArchiveEntry, Task> open,
        Func<string, CancellationToken, Task<HashSet<string>>>? search = null)
    {
        this.archive = archive;
        this.open = open;
        folders.Classes.Add("archive-folders");
        entries.Classes.Add("archive-records");
        this.search = search;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(this, title);
        var border = Card(layout);
        border.CornerRadius = new CornerRadius(13);
        border.Padding = new Thickness(13);
        Content = border;
        side.LastChildFill = true;
        var newCategory = Icon("+", "Studio.ArchiveNewCategory", BeginNewCategory);
        DockPanel.SetDock(newCategory, Dock.Right);
        var sidebarHeading = new DockPanel { Margin = new Thickness(3, 0, 0, 7), Children = { newCategory, categoryHeading } };
        DockPanel.SetDock(sidebarHeading, Dock.Top);
        side.Children.Add(sidebarHeading);
        categoryName.MaxLength = 60;
        categoryName.MinWidth = 42;
        categoryName.Padding = new Thickness(5, 3);
        var editRow = new DockPanel { Margin = new Thickness(0, 7, 0, 0), IsVisible = false };
        var cancelCategory = Icon("×", "Studio.ArchiveCancel", () => editRow.IsVisible = false);
        var saveCategory = Icon("✓", "Studio.ArchiveSave", () => _ = Run(SaveCategory));
        DockPanel.SetDock(cancelCategory, Dock.Right);
        DockPanel.SetDock(saveCategory, Dock.Right);
        editRow.Children.Add(cancelCategory);
        editRow.Children.Add(saveCategory);
        editRow.Children.Add(categoryName);
        categoryEditor = editRow;
        DockPanel.SetDock(editRow, Dock.Bottom);
        side.Children.Add(editRow);
        side.Children.Add(folders);
        folders.ItemTemplate = new FuncDataTemplate<Scope>((item, _) =>
        {
            var row = new DockPanel();
            var count = DesktopUi.Text(item?.Count.ToString(), 11);
            count.Classes.Add("muted");
            count.Margin = new Thickness(4, 0, 0, 0);
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
            row.Children.Add(new TextBlock { Text = item?.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            return row;
        });
        folders.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            scope = folders.SelectedItem as Scope;
            EndSelection();
            categoryEditor.IsVisible = false;
            RenderEntries();
        };
        contents.LastChildFill = true;
        var header = new DockPanel { Margin = new Thickness(4, 0, 0, 7) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        rename = Icon("✎", "Studio.ArchiveRename", BeginRename);
        deleteCategory = Icon("⌫", "Studio.ArchiveDelete", () => _ = Run(DeleteCategory));
        deleteCategory.Classes.Add("danger");
        addEntries = Button(TextKey("Studio.ArchiveAdd"), () => { adding = true; selecting = false; selected.Clear(); RenderEntries(); });
        addEntries.Classes.Add("accent");
        select = Button(TextKey("Studio.ArchiveSelect"), () => { selecting = true; adding = false; selected.Clear(); RenderEntries(); });
        classify = Button(TextKey("Studio.ArchiveClassify"), () => _ = Run(Classify));
        delete = DesktopUi.IconButton("delete", TextKey("Studio.ArchiveDeleteEntries"), () => Run(DeleteEntries));
        delete.Classes.Add("danger");
        selectionActions = Tools(Button(TextKey("Studio.ArchiveCancel"), () => { EndSelection(); RenderEntries(); }),
            Button(TextKey("Studio.ArchiveSelectAll"), () => { selected.UnionWith(visible.Select(item => item.Path)); RenderEntries(); }), classify, delete);
        foreach (var control in new Control[] { rename, deleteCategory, addEntries, select, selectionActions }) actions.Children.Add(control);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);
        header.Children.Add(scopeHeading);
        DockPanel.SetDock(header, Dock.Top);
        contents.Children.Add(header);
        query.Watermark = TextKey("Studio.ArchiveFilter");
        query.Padding = new Thickness(9, 5);
        AutomationProperties.SetName(query, query.Watermark);
        var searchRow = new DockPanel { Margin = new Thickness(0, 2, 0, 7) };
        state.IsVisible = search is not null;
        state.MinWidth = 90;
        state.Margin = new Thickness(6, 0, 0, 0);
        state.ItemsSource = new[] { TextKey("Chat.All"), TextKey("Chat.Active"), TextKey("Chat.Archived") };
        state.SelectedIndex = 0;
        DockPanel.SetDock(state, Dock.Right);
        searchRow.Children.Add(state);
        searchRow.Children.Add(query);
        DockPanel.SetDock(searchRow, Dock.Top);
        contents.Children.Add(searchRow);
        notice.Classes.Add("muted");
        notice.Margin = new Thickness(3, 0, 1, 6);
        DockPanel.SetDock(notice, Dock.Top);
        contents.Children.Add(notice);
        addSelected = Button(TextKey("Studio.ArchiveAddSelected"), () => _ = Run(AddSelected), true);
        addActions = Tools(Button(TextKey("Studio.ArchiveCancel"), () => { EndSelection(); RenderEntries(); }), addSelected);
        addActions.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(addActions, Dock.Bottom);
        contents.Children.Add(addActions);
        contents.Children.Add(entries);
        entries.SelectionChanged += (_, _) =>
        {
            if (refreshing || !(adding || selecting)) return;
            selected.Clear();
            selected.UnionWith(entries.SelectedItems!.OfType<ArchiveEntry>().Select(item => item.Path));
            RefreshSelectionActions();
        };
        entries.ItemTemplate = new FuncDataTemplate<ArchiveEntry>((item, _) => item is null ? new Border() : EntryVisual(item));
        query.TextChanged += (_, _) => { if (!refreshing) { debounce.Stop(); debounce.Start(); } };
        debounce.Tick += async (_, _) => { debounce.Stop(); await SearchAsync(); };
        state.SelectionChanged += (_, _) => { if (!refreshing) RenderEntries(); };
        categoryName.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { categoryEditor.IsVisible = false; e.Handled = true; }
            if (e.Key == Key.Enter) { _ = Run(SaveCategory); e.Handled = true; }
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape && TryEscape()) e.Handled = true; };
        AttachedToVisualTree += async (_, _) => { active = true; await Run(ReloadAsync); };
        DetachedFromVisualTree += (_, _) => { active = false; debounce.Stop(); filtering?.Cancel(); };
        SizeChanged += (_, _) => Layout();
        categoryHeading.Text = TextKey("Studio.ArchiveCategories");
        Layout();
    }

    internal async Task ReloadAsync()
    {
        snapshot = await archive.ListArchiveAsync();
        if (!active) return;
        selected.IntersectWith(snapshot.Entries.Select(item => item.Path));
        var previous = scope;
        var scopes = new List<Scope>
        {
            new(null, TextKey(search is not null ? "Main.BackToChats" : "Studio.ArchiveAll"), snapshot.Entries.Count),
            new(null, TextKey("Studio.ArchiveUnclassified"), snapshot.Entries.Count(item => item.CategoryId is null), true)
        };
        scopes.AddRange(snapshot.Categories.Select(item => new Scope(item.Id, item.Name, snapshot.Entries.Count(entry => entry.CategoryId == item.Id))));
        scope = scopes.FirstOrDefault(item => item.Id == previous?.Id && item.Uncategorized == (previous?.Uncategorized ?? false)) ?? scopes[0];
        refreshing = true;
        folders.ItemsSource = scopes;
        folders.SelectedItem = scope;
        refreshing = false;
        await FilterAsync();
    }

    private Control EntryVisual(ArchiveEntry item)
    {
        var label = new TextBlock { Text = item.Preview, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(label, item.Preview);
        if (selecting || adding)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("25,*"), Margin = new Thickness(7, 6) };
            var check = new CheckBox { IsHitTestVisible = false, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
            check.Bind(CheckBox.IsCheckedProperty, new Binding("IsSelected")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) }, Mode = BindingMode.OneWay
            });
            row.Children.Add(check);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            return row;
        }
        var openButton = Button("", () => Run(async () => { await open(item); OpenedEntry?.Invoke(); }));
        openButton.Content = label;
        openButton.Padding = new Thickness(8, 7);
        openButton.Margin = new Thickness(0);
        openButton.MinHeight = 0;
        openButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        openButton.Background = Brushes.Transparent;
        openButton.BorderBrush = Brushes.Transparent;
        AutomationProperties.SetName(openButton, item.Preview);
        ToolTip.SetTip(openButton, item.Preview);
        return openButton;
    }

    private async Task SearchAsync()
    {
        try { await FilterAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!active) return;
            notice.Text = TextKey("Studio.ArchiveReadFailed");
            notice.IsVisible = true;
        }
    }

    private async Task FilterAsync()
    {
        filtering?.Cancel();
        filtering?.Dispose();
        using var request = new CancellationTokenSource();
        filtering = request;
        var phrase = query.Text?.Trim() ?? "";
        try
        {
            var matches = phrase.Length != 0 && search is not null ? await search(phrase, request.Token) : null;
            request.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(filtering, request)) return;
            textMatches = matches;
            RenderEntries();
        }
        finally { if (ReferenceEquals(filtering, request)) filtering = null; }
    }

    private void RenderEntries()
    {
        var category = scope?.Id;
        var phrase = query.Text?.Trim() ?? "";
        var comparer = Localizer.Culture.CompareInfo;
        var categoryNames = snapshot.Categories.ToDictionary(item => item.Id, item => item.Name);
        bool Matches(string? text) => text is not null && comparer.IndexOf(text, phrase, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;
        visible = snapshot.Entries.Where(item =>
            (adding ? item.CategoryId != category : category is { } id ? item.CategoryId == id : scope?.Uncategorized != true || item.CategoryId is null) &&
            (search is null || state.SelectedIndex <= 0 || item.IsArchived == (state.SelectedIndex == 2)) &&
            (phrase.Length == 0 || Matches(item.Preview) || Matches(item.Excerpt) || textMatches?.Contains(item.Path) == true ||
                (item.CategoryId is { } folderId && Matches(categoryNames.GetValueOrDefault(folderId))))).ToArray();
        selected.IntersectWith(visible.Select(item => item.Path));
        scopeHeading.Text = adding ? Localizer.Text("Studio.ArchiveAddTo", scope?.Name) : scope?.Name;
        var named = category is not null && !(adding || selecting);
        rename.IsVisible = deleteCategory.IsVisible = addEntries.IsVisible = named;
        select.IsVisible = !(adding || selecting);
        selectionActions.IsVisible = selecting;
        addActions.IsVisible = adding;
        notice.Text = adding ? TextKey("Studio.ArchivePick") : visible.Length == 0 ? TextKey(phrase.Length == 0 ? "Studio.ArchiveNoEntries" : "Studio.ArchiveNoMatches") : null;
        notice.IsVisible = !string.IsNullOrEmpty(notice.Text);
        refreshing = true;
        entries.ItemsSource = null;
        entries.ItemsSource = visible;
        foreach (var item in visible.Where(item => selected.Contains(item.Path))) entries.SelectedItems!.Add(item);
        refreshing = false;
        RefreshSelectionActions();
    }

    private void RefreshSelectionActions()
    {
        classify.IsEnabled = delete.IsEnabled = addSelected.IsEnabled = selected.Count > 0;
        ToolTip.SetTip(delete, selected.Count == 0 ? TextKey("Studio.ArchiveDeleteEntries") : Localizer.Text("Studio.ArchiveDeleteCount", selected.Count));
        addSelected.Content = selected.Count == 0 ? TextKey("Studio.ArchiveAddSelected") : Localizer.Text("Studio.ArchiveSelectionCount", selected.Count);
    }

    private void EndSelection() { selecting = adding = false; selected.Clear(); }
    internal bool TryEscape()
    {
        if (categoryEditor.IsVisible) { categoryEditor.IsVisible = false; return true; }
        if (!(selecting || adding)) return false;
        EndSelection();
        RenderEntries();
        return true;
    }
    private void BeginNewCategory() { editingCategory = null; categoryName.Text = ""; categoryEditor.IsVisible = true; categoryName.Focus(); }
    private void BeginRename() { if (scope?.Id is null) return; editingCategory = scope.Id; categoryName.Text = scope.Name; categoryEditor.IsVisible = true; categoryName.Focus(); categoryName.SelectAll(); }
    private async Task SaveCategory()
    {
        var name = categoryName.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name)) { notice.Text = TextKey("Studio.ArchiveInvalidCategory"); notice.IsVisible = true; return; }
        if (editingCategory is { } id) await archive.RenameCategoryAsync(id, name);
        else await archive.CreateCategoryAsync(name);
        categoryEditor.IsVisible = false;
        await ReloadAsync();
    }
    private async Task DeleteCategory()
    {
        if (scope?.Id is not { } id || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await Confirm(owner, TextKey("Studio.ArchiveDeleteConfirm"), TextKey("Studio.ArchiveDelete"))) return;
        await archive.DeleteCategoryAsync(id);
        await ReloadAsync();
    }
    private Task Classify()
    {
        if (selected.Count == 0) return Task.CompletedTask;
        var items = SelectedEntries();
        var choices = new[] { new Scope(null, TextKey("Studio.ArchiveUnclassified"), 0) }
            .Concat(snapshot.Categories.Select(item => new Scope(item.Id, item.Name, 0)));
        var menu = new ContextMenu();
        foreach (var choice in choices)
        {
            var entry = new MenuItem { Header = choice.Name };
            entry.Click += async (_, _) => await Run(async () =>
            {
                await archive.SetCategoryAsync(items, choice.Id);
                EndSelection();
                await ReloadAsync();
            });
            menu.Items.Add(entry);
        }
        menu.Open(classify);
        return Task.CompletedTask;
    }
    private async Task AddSelected()
    {
        if (scope?.Id is not { } id || selected.Count == 0) return;
        await archive.SetCategoryAsync(SelectedEntries(), id);
        EndSelection();
        await ReloadAsync();
    }
    private async Task DeleteEntries()
    {
        var items = SelectedEntries();
        if (items.Length == 0 || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (!await Confirm(owner, Localizer.Text("Studio.ArchiveDeleteEntryConfirm", items.Length), TextKey("Studio.ArchiveDeleteEntries"))) return;
        await archive.DeleteManyAsync(items);
        EndSelection();
        await ReloadAsync();
    }
    private ArchiveEntry[] SelectedEntries() => snapshot.Entries.Where(item => selected.Contains(item.Path)).ToArray();
    private async Task Run(Func<Task> work)
    {
        if (busy) return;
        busy = true;
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { notice.Text = TextKey(error is ArgumentException ? "Studio.ArchiveInvalidCategory" : "Studio.ArchiveWriteFailed"); notice.IsVisible = true; }
        finally { busy = false; }
    }
    private void Layout()
    {
        var narrow = Bounds.Width > 0 && Bounds.Width < 660;
        if (layout.Children.Count != 0 && stacked == narrow) return;
        stacked = narrow;
        layout.Children.Clear();
        layout.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "174,14,*");
        layout.RowDefinitions = new RowDefinitions(narrow ? "150,14,*" : "*");
        Grid.SetColumn(side, 0);
        Grid.SetRow(side, 0);
        Grid.SetColumn(contents, narrow ? 0 : 2);
        Grid.SetRow(contents, narrow ? 2 : 0);
        layout.Children.Add(side);
        layout.Children.Add(contents);
    }
    private static Button Icon(string glyph, string key, Action action)
    {
        var button = Button("", action);
        if (glyph == "✓")
        {
            button.Content = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M4,12 L9,17 20,6"), Width = 15, Height = 15, Stretch = Stretch.Uniform,
                StrokeThickness = 1.5, [!Avalonia.Controls.Shapes.Shape.StrokeProperty] =
                    new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Ink")
            };
        }
        else button.Content = DesktopUi.Icon(glyph switch { "+" => "add", "×" => "close", "✎" => "rename", _ => "delete" }, 15);
        button.Width = button.Height = 32;
        button.Padding = new Thickness(0);
        button.Classes.Add("icon");
        AutomationProperties.SetName(button, TextKey(key));
        ToolTip.SetTip(button, TextKey(key));
        return button;
    }
}
