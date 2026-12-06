using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lector.App.SentenceStudio;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private static async Task VerifyHistoryReuse(SentenceStudioWorkspace studio, SentenceStudioView view, string profile,
        string source, FakeProvider provider)
    {
        var requests = provider.Requests;
        var file = Directory.GetFiles(HistoryFolder(profile), "*.jsonl").Single();
        var previous = File.ReadAllText(file);
        var editor = Named<TextBox>(studio, "SourceEditor");
        var analyze = Named<Button>(studio, "AnalyzeButton");
        var stop = Named<Button>(studio, "StopButton");
        void Reopen()
        {
            // Returning from a different source gives the ordinary Analyze button, rather than Analyze Again.
            LoadFixture(studio, "Proust-long");
            editor.Text = source;
            Click(analyze);
        }
        Reopen();
        await Until(() => stop.Visibility == Visibility.Collapsed, "Reading the matching analysis history timed out.");
        Require(provider.Requests == requests && File.ReadAllText(file) == previous &&
            BlockIds(Named<ListBox>(view, "BlocksList")).Count > 0, "An identical analysis was fetched again or failed to display.");

        var settingsPath = Path.Combine(profile, "settings.json");
        var formerSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        try
        {
            File.WriteAllText(settingsPath, """{"ResponseLanguage":"it"}""");
            Reopen();
            await Until(() => stop.Visibility == Visibility.Collapsed, "A different response language never completed.");
            Require(provider.Requests == requests + 1, "A saved analysis was reused with different language settings.");
            Reopen();
            await Until(() => stop.Visibility == Visibility.Collapsed, "Opening the new language entry timed out.");
            Require(provider.Requests == requests + 1, "A matching new language entry was missed.");
            Click(analyze);
            await Until(() => stop.Visibility == Visibility.Collapsed, "Explicit reanalysis timed out.");
            Require(provider.Requests == requests + 2, "Explicit reanalysis should request a fresh result.");
        }
        finally
        {
            if (formerSettings is null) File.Delete(settingsPath);
            else File.WriteAllText(settingsPath, formerSettings);
            File.WriteAllText(file, previous);
        }
    }

    private static async Task VerifyOdoursOutline(SentenceStudioWorkspace studio, SentenceStudioView view,
        ListBox blocks, RichTextBox original, FakeProvider provider)
    {
        var passage = File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", "Proust-odeurs.txt")).Trim();
        var source = SentenceSourceCleaner.Prepare(passage);
        var outline = File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", "Proust-odeurs-outline.txt"));
        var response = new ScriptedAnalysis(source, SentenceAnalysisService.LongTaskName, [(Task.CompletedTask, outline)]);
        provider.Response = response;
        var requests = provider.Requests;
        var editor = Named<TextBox>(studio, "SourceEditor");
        editor.Text = passage;
        Click(Named<Button>(studio, "AnalyzeButton"));
        var stop = Named<Button>(studio, "StopButton");
        await Until(() => stop.Visibility == Visibility.Collapsed, "Odours outline never completed.");
        Require(provider.Requests == requests + 1 && editor.Text == source && !source.Contains("traverse52"),
            "The odours outline was not requested against the prepared source.");
        var watch = Stopwatch.StartNew();
        Click(Named<Button>(view, "BlocksTab"));
        SetAllBranches(view, expanded: true);
        view.UpdateLayout();
        var blockCost = watch.Elapsed.TotalMilliseconds;
        var items = blocks.Items.Cast<object>().ToDictionary(item => (string)item.GetType().GetProperty("Label")!.GetValue(item)!);
        const string rootLabel = "引出外省房间";
        Require(items.Count == 26 && items.ContainsKey(rootLabel),
            "The odours outline lost branches while resolving the French text locally.");
        string Id(string label)
        {
            var item = items.Single(pair => pair.Key == label || pair.Key.EndsWith(" › " + label, StringComparison.Ordinal)).Value;
            return (string)item.GetType().GetProperty("Id")!.GetValue(item)!;
        }
        Require(BlockText(blocks, Id(rootLabel)).Trim(' ', '…', '.') == "C’étaient de ces chambres de province" &&
            BlockText(blocks, Id("qui 回指 chambres")).Contains("nous enchantent") &&
            !BlockText(blocks, Id("qui 回指 chambres")).Contains("protozoaires"),
            "The interrupted relative or main predicate was buried in a duplicate paragraph.");
        SelectBlock(blocks, Id("qui 回指 celui"));
        Require(HighlightedText(original) == "qui la traverse sans y avoir vécu",
            "The last relative did not highlight its source after footnote cleanup.");
        watch.Restart();
        Click(Named<Button>(view, "TreeTab"));
        view.UpdateLayout();
        Console.WriteLine($"Odours reference: {items.Count} cards; expanded WPF blocks {blockCost:F1} ms, tree {watch.Elapsed.TotalMilliseconds:F1} ms.");
        LoadFixture(studio, "Proust-short");
        editor.Text = passage;
        watch.Restart();
        await (Task)studio.GetType().GetMethod("AnalyzeAsync", Hidden)!.Invoke(studio, null)!;
        view.UpdateLayout();
        Console.WriteLine($"Odours reference: matching local history to displayed first level {watch.Elapsed.TotalMilliseconds:F1} ms.");
        SetAllBranches(view, expanded: true);
        Require(provider.Requests == requests + 1 && BlockText(blocks, Id(rootLabel)).Trim(' ', '…', '.') == "C’étaient de ces chambres de province",
            "Reopening a saved outline lost its main head or requested it again.");
    }
}
