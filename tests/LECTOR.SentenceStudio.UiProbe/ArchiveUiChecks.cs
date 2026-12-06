using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.App.SentenceStudio;

internal static partial class Probe
{
    private static async Task VerifyArchiveUi(SentenceStudioWorkspace studio, RichTextBox original)
    {
        var archiveHost = Named<ContentControl>(studio, "ArchiveHost");
        Require(archiveHost.Content is null, "The archive should be created when first opened.");
        var openArchive = Named<Button>(studio, "ArchiveButton");
        Click(openArchive);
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
        var row = entries.Items[0]!;
        var record = Read(row, "Path");
        Click(await RowButton(entries, row, "ClassifyArchiveEntryButton"));
        var menu = Named<Popup>(archive, "ArchiveCategoryMenu");
        var choices = Named<ListBox>(archive, "ArchiveCategoryChoices");
        await Until(() => menu.IsOpen && choices.Items.Cast<object>().Any(item => Read(item, "Name") == single),
            "A single analysis could not open its category menu.");
        var destination = choices.Items.Cast<object>().Single(item => Read(item, "Name") == single);
        Click(await RowButton(choices, destination, "ChooseArchiveCategoryButton"));
        await Until(() => !menu.IsOpen && entries.Items.Count == 1, "Single assignment did not move the selected analysis.");

        folders.SelectedItem = folders.Items.Cast<object>().Single(item => Read(item, "Name") == single);
        await Until(() => entries.Items.Count == 1 && Read(entries.Items[0]!, "Path") == record,
            "The individually assigned analysis is missing from its destination.");
        var expected = JsonSerializer.Deserialize<string>(File.ReadLines(record).First());
        Click(await RowButton(entries, entries.Items[0]!, "OpenArchiveEntryButton"));
        await Until(() => !archive.IsVisible &&
            new TextRange(original.Document.ContentStart, original.Document.ContentEnd).Text.TrimEnd('\r', '\n') == expected,
            "Opening an archive entry did not restore its saved analysis.");
        Console.WriteLine("Studio archive UI: search, category creation, batch add, individual reassignment and opening a saved analysis passed.");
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
