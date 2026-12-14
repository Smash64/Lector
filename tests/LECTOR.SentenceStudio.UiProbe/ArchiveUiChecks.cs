using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.App;
using Lector.App.SentenceStudio;
using Lector.Core;
using Lector.Infrastructure.Persistence;

internal static partial class Probe
{
    private static async Task VerifyConversationArchiveUi()
    {
        var directory = Directory.CreateTempSubdirectory("LECTOR-ChatArchiveProbe-");
        var assembly = typeof(App).Assembly;
        var storeType = assembly.GetType("Lector.App.SettingsStore", true)!;
        var store = Activator.CreateInstance(storeType, directory.FullName)!;
        var read = storeType.GetMethod("Read")!;
        var reader = read.CreateDelegate(typeof(Func<>).MakeGenericType(read.ReturnType), store);
        var managerType = assembly.GetType("Lector.App.ConversationManager", true)!;
        var repository = new SqliteConversationRepository(directory.FullName);
        var manager = Activator.CreateInstance(managerType,
            [repository, new FakeProvider(Sample("Proust-short")), reader, (Action<Exception>)(error => throw error)])!;
        var sessionsType = assembly.GetType("Lector.App.SentenceStudio.SentenceStudioSessions", true)!;
        using var sessions = (IDisposable)Activator.CreateInstance(sessionsType, [directory.FullName])!;
        var window = CreateWindow<MainWindow>(manager, store, false, sessions);
        try
        {
            var one = await Seed("Older conversation");
            await repository.SetCategoryAsync(one.Id, "旧分类");
            await repository.AppendMessageAsync(new(Guid.NewGuid(), one.Id, ChatRole.User, "Unique words in the older message", DateTimeOffset.UtcNow, []));
            await repository.AppendMessageAsync(new(Guid.NewGuid(), one.Id, ChatRole.User, "More recent preview", DateTimeOffset.UtcNow, []));
            var two = await Seed("Archived conversation");
            await repository.SetArchivedAsync(two.Id, true);
            var three = await Seed("Third conversation");
            await (Task)managerType.GetMethod("InitializeAsync")!.Invoke(manager, null)!;
            window.Show();
            Require(window.FindName("ChatCategoryFilter") is null, "The chat gallery still exposes the category selector.");
            var tab = Named<ToggleButton>(window, "ArchiveTab");
            tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var host = Named<ContentControl>(window, "ConversationArchiveHost");
            var archive = (FrameworkElement)host.Content;
            var entries = Named<ListBox>(archive, "ArchiveEntries");
            var folders = Named<ListBox>(archive, "ArchiveFolders");
            await Until(() => archive.IsVisible && entries.Items.Count == 3, "The conversation archive did not open.");
            Named<ToggleButton>(window, "ArchiveSyntax").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Until(() => !Named<ComboBox>(archive, "ArchiveChatFilter").IsVisible && entries.Items.Count == 0,
                "The unified archive did not switch to syntax analyses.");
            Named<ToggleButton>(window, "ArchiveChats").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Until(() => Named<ComboBox>(archive, "ArchiveChatFilter").IsVisible && entries.Items.Count == 3 &&
                ReferenceEquals(host.Content, archive), "The unified archive did not switch back to conversations.");
            var folder = folders.Items.Cast<object>().Single(item => Read(item, "Name") == "旧分类");
            folders.SelectedItem = folder;
            Require(entries.Items.Count == 1 && Read(entries.Items[0]!, "Path") == one.Id.ToString("N"),
                "Existing conversation category was not shown in the archive.");
            folders.SelectedIndex = 0;
            var search = Named<TextBox>(archive, "ArchiveSearch");
            search.Text = "words in the older";
            await Until(() => entries.Items.Count == 1 && Read(entries.Items[0]!, "Path") == one.Id.ToString("N"),
                "The archive did not search the full conversation history.");
            search.Clear();
            var status = Named<ComboBox>(archive, "ArchiveChatFilter");
            status.SelectedIndex = 2;
            Require(entries.Items.Count == 1 && Read(entries.Items[0]!, "Path") == two.Id.ToString("N"),
                "The archive did not filter archived conversations.");
            status.SelectedIndex = 0;
            await ClassifyArchiveRows(archive, entries, "旧分类", two.Id.ToString("N"), three.Id.ToString("N"));
            Require((await repository.ListAsync("", null)).All(chat => chat.Category == "旧分类"),
                "Moving two conversations did not persist both memberships.");
            await ClassifyArchiveRows(archive, entries, "未分类", three.Id.ToString("N"));
            Require((await repository.ListAsync("", null)).Single(chat => chat.Id == three.Id).Category is null,
                "Moving one conversation to Uncategorized did not clear its membership.");
            await VerifyArchiveDeletion(archive, entries, 3);
            Require((await repository.ListAsync("", null)).Count == 1, "The batch did not persist to the conversation database.");
            Click(await RowButton(entries, entries.Items[0]!, "OpenArchiveEntryButton"));
            await Until(() => !host.IsVisible && Named<FrameworkElement>(window, "ChatDetail").IsVisible,
                "The remaining conversation did not open from the archive.");
            Console.WriteLine("Conversation archive UI: migrated category, full-text search, archived filter, single and batch classification and confirmed batch deletion passed.");
        }
        finally
        {
            window.Close();
            ((IDisposable)manager).Dispose();
            directory.Delete(recursive: true);
        }

        Task<ChatConversation> Seed(string text) => repository.StartConversationAsync(new(Guid.NewGuid(), Guid.NewGuid(),
            ChatRole.User, text, DateTimeOffset.UtcNow, []));
    }

    private static async Task VerifyArchiveUi(MainWindow window, SentenceStudioWorkspace studio, RichTextBox original)
    {
        var archiveHost = Named<ContentControl>(window, "ConversationArchiveHost");
        Require(Named<FrameworkElement>(window, "MainNavigation").IsVisible &&
            Named<ToggleButton>(window, "ArchiveTab").IsVisible, "The Studio hid the shared main navigation.");
        Require(window.TryFindResource(typeof(ScrollBar)) is Style scrollStyle &&
            ReferenceEquals(studio.TryFindResource(typeof(ScrollBar)), scrollStyle),
            "The main window and Studio do not share the scrollbar style.");
        var openArchive = Named<ToggleButton>(window, "ArchiveTab");
        var analysis = Named<SentenceStudioView>(studio, "AnalysisView");
        var history = Named<Button>(studio, "HistoryButton");
        var export = Named<Button>(analysis, "ExportImageButton");
        var tools = (WrapPanel)VisualTreeHelper.GetParent(history);
        Require(studio.FindName("BackButton") is null && studio.FindName("ArchiveButton") is null &&
            history.Content is System.Windows.Shapes.Path && tools.Children.IndexOf(history) == tools.Children.IndexOf(export) + 1 &&
            Math.Abs(tools.ActualHeight - 32) < 1,
            "The toolbar should be 32 units tall and put the history icon immediately after export.");
        foreach (var button in new[] { history, export, Named<Button>(studio, "AnalyzeButton"), Named<Button>(studio, "SourceButton") })
            Require(Math.Abs(button.TranslatePoint(new Point(0, button.ActualHeight / 2), tools).Y - tools.ActualHeight / 2) < 1,
                "The Studio toolbar controls should be vertically centered.");
        openArchive.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var archive = archiveHost.Content as FrameworkElement ?? throw new InvalidOperationException("Archive failed to open.");
        var folders = Named<ListBox>(archive, "ArchiveFolders");
        var entries = Named<ListBox>(archive, "ArchiveEntries");
        await Until(() => archive.IsVisible && folders.Items.Count >= 2 && entries.Items.Count >= 3,
            "Archive did not list the existing completed analyses.");

        var search = Named<TextBox>(archive, "ArchiveSearch");
        var total = entries.Items.Count;
        search.Text = "无匹配句法记录0123456789";
        await Until(() => entries.Items.Count == 0, "Archive search did not filter the available analyses.");
        search.Clear();
        await Until(() => entries.Items.Count == total, "Clearing the archive search did not restore all analyses.");

        async Task CreateFolder(string name)
        {
            Click(Named<Button>(archive, "NewArchiveCategoryButton"));
            var editor = Named<TextBox>(archive, "ArchiveCategoryName");
            await Until(() => editor.IsVisible, "The archive did not open the category name field.");
            editor.Text = name;
            Click(Named<Button>(archive, "SaveArchiveCategoryButton"));
            await Until(() => folders.SelectedItem is { } item && Read(item, "Name") == name && !editor.IsVisible,
                "The new archive category was not saved and selected.");
        }

        const string group = "文学长句";
        const string single = "待复习";
        await CreateFolder(group);
        Require(entries.Items.Count == 0, "A new category unexpectedly contains analyses.");
        Click(Named<Button>(archive, "ArchiveAddButton"));
        var addSelected = Named<Button>(archive, "ArchiveAddSelectedButton");
        await Until(() => entries.Items.Count == total && addSelected.IsVisible && entries.SelectionMode != SelectionMode.Single,
            "Add Analyses did not open the batch chooser.");
        entries.SelectedItems.Add(entries.Items[0]);
        entries.SelectedItems.Add(entries.Items[1]);
        Click(addSelected);
        await Until(() => entries.Items.Count == 2 && !addSelected.IsVisible,
            "Bulk assignment did not put both selected analyses in the category.");
        if (Environment.GetEnvironmentVariable("LECTOR_ARCHIVE_PROBE_PREVIEW") == "1")
        {
            await Pump();
            var bitmap = new RenderTargetBitmap((int)archive.ActualWidth, (int)archive.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(archive);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(root, ".local", "archive-preview.png"));
            png.Save(output);
        }

        await CreateFolder(single);
        folders.SelectedItem = folders.Items.Cast<object>().Single(item => Read(item, "Name") == group);
        await Until(() => entries.Items.Count == 2, "Returning to the category lost its analyses.");
        var paths = entries.Items.Cast<object>().Select(item => Read(item, "Path")).ToArray();
        await ClassifyArchiveRows(archive, entries, single, paths);
        Require(entries.Items.Count == 0, "Batch assignment left analyses in the original category.");

        folders.SelectedItem = folders.Items.Cast<object>().Single(item => Read(item, "Name") == single);
        Require(entries.Items.Cast<object>().Select(item => Read(item, "Path")).ToHashSet().SetEquals(paths),
            "The destination did not contain both moved analyses.");
        await ClassifyArchiveRows(archive, entries, group, paths[1]);
        var record = paths[0];
        await Until(() => entries.Items.Count == 1 && Read(entries.Items[0]!, "Path") == record,
            "Individual assignment did not leave the unselected analysis in place.");
        var expected = JsonSerializer.Deserialize<string>(File.ReadLines(record).First());
        Click(await RowButton(entries, entries.Items[0]!, "OpenArchiveEntryButton"));
        await Until(() => !archive.IsVisible &&
            new TextRange(original.Document.ContentStart, original.Document.ContentEnd).Text.TrimEnd('\r', '\n') == expected,
            "Opening an archive entry did not restore its saved analysis.");

        openArchive.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await Until(() => entries.Items.Count > 0 && folders.Items.Count >= 2, "The archive did not reopen.");
        folders.SelectedIndex = 0;
        await Until(() => entries.Items.Count == total, "Not all analyses were displayed for deletion.");
        await VerifyArchiveDeletion(archive, entries, total);
        Console.WriteLine("Studio archive UI: search, single and batch classification, opening analyses and confirmed multi-delete passed.");
    }

    private static async Task ClassifyArchiveRows(FrameworkElement archive, ListBox entries, string category, params string[] paths)
    {
        var toggle = Named<Button>(archive, "ArchiveSelectButton");
        var classify = Named<Button>(archive, "ArchiveClassifySelectedButton");
        Click(toggle);
        Require(classify.IsVisible && !classify.IsEnabled, "Categorize should require a selection.");
        foreach (var path in paths)
            entries.SelectedItems.Add(entries.Items.Cast<object>().Single(item => Read(item, "Path") == path));
        Require(classify.IsEnabled, "Categorize did not activate for the selected rows.");
        Click(classify);

        var menu = Named<Popup>(archive, "ArchiveCategoryMenu");
        var choices = Named<ListBox>(archive, "ArchiveCategoryChoices");
        await Until(() => menu.IsOpen && choices.Items.Cast<object>().Any(item => Read(item, "Name") == category),
            "The category picker did not display the destination.");
        var destination = choices.Items.Cast<object>().Single(item => Read(item, "Name") == category);
        Click(await RowButton(choices, destination, "ChooseArchiveCategoryButton"));
        await Until(() => !menu.IsOpen && toggle.IsVisible && entries.SelectedItems.Count == 0,
            "Categorizing records did not return to the archive list.");
    }

    private static async Task VerifyArchiveDeletion(FrameworkElement archive, ListBox entries, int expected)
    {
        var toggle = Named<Button>(archive, "ArchiveSelectButton");
        var toolbar = toggle.Parent;
        await Until(() => toggle.IsEnabled, "The archive was still loading when selection became available.");
        Require(Equals(toggle.Content, "选择"), "The record selection button should be labeled Select.");
        Require(entries.ItemTemplate.LoadContent() is Button { Name: "OpenArchiveEntryButton", Content: TextBlock title } &&
            TitleOnly(title), "The archive record should be a title button without a category icon.");
        Click(toggle);
        var controls = Named<WrapPanel>(archive, "ArchiveRecordActions");
        var cancel = Named<Button>(archive, "ArchiveCancelSelectingButton");
        var delete = Named<Button>(archive, "ArchiveDeleteSelectedButton");
        var selectAll = Named<Button>(archive, "ArchiveSelectAllButton");
        var classify = Named<Button>(archive, "ArchiveClassifySelectedButton");
        Require(controls.IsVisible && ReferenceEquals(controls.Parent, toolbar) && !toggle.IsVisible &&
            !Named<StackPanel>(archive, "ArchiveSelectionControls").IsVisible &&
            ReferenceEquals(cancel.Parent, controls) && ReferenceEquals(selectAll.Parent, controls) &&
            ReferenceEquals(delete.Parent, controls) && ReferenceEquals(classify.Parent, controls),
            "Record actions should replace the toolbar's selection button.");
        var candidate = (Grid)entries.ItemTemplate.LoadContent();
        Require(candidate.Children.Count == 2 && candidate.Children[0] is CheckBox &&
            TitleOnly(candidate.Children[1] as TextBlock), "The archive selection row should display only the checkbox and title.");
        Click(cancel);
        Require(toggle.IsVisible && !controls.IsVisible, "Cancelling should restore the multi-select button.");
        Click(toggle);
        Click(selectAll);
        Require(entries.SelectedItems.Count == expected && delete.IsEnabled, "Selecting all visible archive rows failed.");
        entries.UnselectAll();
        var selected = new[] { entries.Items[0]!, entries.Items[1]! }.Select(row => Read(row, "Path")).ToHashSet();
        entries.SelectedItems.Add(entries.Items[0]);
        entries.SelectedItems.Add(entries.Items[1]);

        var owner = Window.GetWindow(archive)!;
        ChooseInDialog("取消");
        Click(delete);
        Require(entries.Items.Count == expected && entries.SelectedItems.Count == 2, "Cancelling deleted or unselected records.");
        ChooseInDialog("删除所选");
        Click(delete);
        await Until(() => entries.Items.Count == expected - 2 && toggle.IsVisible, "The archive did not refresh after deletion.");
        Require(entries.Items.Cast<object>().All(row => !selected.Contains(Read(row, "Path"))),
            "A selected record survived or the wrong records were deleted.");

        static bool TitleOnly(TextBlock? title) => title is { TextTrimming: TextTrimming.CharacterEllipsis } &&
            title.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == "Preview";

        void ChooseInDialog(string choice) => owner.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                var dialog = owner.OwnedWindows.Cast<Window>().Single(window => window.IsVisible);
                var body = (StackPanel)dialog.Content;
                Require(body.Children.OfType<TextBlock>().Any(text => text.Text.Contains("2", StringComparison.Ordinal)),
                    "The deletion confirmation did not show the number of selected records.");
                var actions = body.Children.OfType<WrapPanel>().Single();
                Click(actions.Children.OfType<Button>().Single(button => Equals(button.Content, choice)));
            }));
    }

    private static string Read(object row, string property) =>
        (string)row.GetType().GetProperty(property)!.GetValue(row)!;

    private static async Task<Button> RowButton(ListBox list, object row, string name)
    {
        list.ScrollIntoView(row);
        await Until(() => list.ItemContainerGenerator.ContainerFromItem(row) is not null,
            "The archive row was not realized.");
        return DescendantButton(list.ItemContainerGenerator.ContainerFromItem(row)!, name);
    }
}
