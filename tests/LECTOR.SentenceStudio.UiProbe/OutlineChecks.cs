using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lector.App.SentenceStudio;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private static async Task VerifyMultipleRoots(SentenceStudioWorkspace studio, SentenceStudioView view, ListBox blocks,
        string sentence, FakeProvider provider)
    {
        var requests = provider.Requests;
        Named<TextBox>(studio, "SourceEditor").Text = sentence + " " + sentence;
        Click(Named<Button>(studio, "AnalyzeButton"));
        await Until(() => Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed,
            "The two-sentence analysis did not finish.");
        Require(provider.Requests == requests + 2, "The provider did not receive both sentences separately.");
        Click(Named<Button>(view, "BlocksTab"));
        SetAllBranches(view, expanded: false);
        var roots = BlockIds(blocks).Order().ToArray();
        Require(roots.Length == 2, "Both sentences must remain visible when all branches are folded.");
        Click(Named<Button>(view, "TreeTab"));
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        await Until(() => GraphElements(graph).Contains(roots[1]), "The second root did not appear.");
        Require(GraphElements(graph).Count == 2, "The folded graph must have exactly two starting points.");
        Click(GraphNodeButton(graph, roots[1]));
        var state = view.GetType().GetField("state", Hidden)!.GetValue(view)!;
        Require(Equals(state.GetType().GetProperty("Selection")!.GetValue(state), new TextSpan(sentence.Length + 1, sentence.Length)),
            "The second root selected the first occurrence.");
        var svg = await ExportSvg(view);
        Require(svg.Descendants().Count(x => x.Name.LocalName == "rect") >= 2 &&
            !svg.Descendants().Any(x => x.Name.LocalName == "path"), "The exported roots were missing or connected.");
        Console.WriteLine("Multi-sentence WPF: separate requests, two collapsed roots, exact second highlight and same-figure SVG passed.");
    }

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
        var compact = outline.Replace("les vertus, la sagesse, les habitudes, toute une vie secrète, invisible, surabondante et morale",
            "les vertus, ~ et morale", StringComparison.Ordinal);
        var split = compact.IndexOf("2 I|", StringComparison.Ordinal);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new ScriptedAnalysis(source, SentenceAnalysisService.LongTaskName,
            [(Task.CompletedTask, compact[..split]), (finish.Task, compact[split..])]);
        provider.Response = response;
        var requests = provider.Requests;
        var editor = Named<TextBox>(studio, "SourceEditor");
        editor.Text = passage;
        var timer = Stopwatch.StartNew();
        Click(Named<Button>(studio, "AnalyzeButton"));
        var stop = Named<Button>(studio, "StopButton");
        var preview = Named<Border>(view, "SpinePreviewPanel");
        var readingOffset = 0d;
        try
        {
            await Until(() => preview.IsVisible && preview.DataContext is SentenceSpinePreview { BranchHead: not null },
                "No readable spine or attachment appeared during a paused stream.");
            var shown = (SentenceSpinePreview)preview.DataContext;
            Require(shown.Head == "C’étaient de ces chambres de province" && shown.BranchHead == "qui … nous enchantent des mille odeurs" &&
                stop.IsVisible && !blocks.IsVisible && !Named<Button>(view, "ExportImageButton").IsEnabled,
                "An unverified structure became interactive or the preview failed to show its source-aligned heads.");
            Click(Named<Button>(view, "TreeTab"));
            Require(preview.IsVisible && Named<TextBlock>(view, "EmptyAnalysis").Visibility == Visibility.Collapsed,
                "Switching to the tree hid the preview.");
            Console.WriteLine($"Paused outline replay: readable spine and first relation displayed at {timer.Elapsed.TotalMilliseconds:F0} ms before releasing the remaining rows.");
            original.ScrollToVerticalOffset(36);
            await Pump();
            readingOffset = original.VerticalOffset;
        }
        finally { finish.TrySetResult(); }
        await Until(() => stop.Visibility == Visibility.Collapsed, "Odours outline never completed.");
        await Pump();
        Require(Math.Abs(original.VerticalOffset - readingOffset) < 2, "Completing the preview moved the source reading position.");
        Require(!preview.IsVisible && preview.DataContext is null && provider.Requests == requests + 1 && editor.Text == source && !source.Contains("traverse52"),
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
        var inverted = Id("倒装在动词后的主语");
        Require(BlockText(blocks, inverted).Contains("la sagesse, les habitudes, toute une vie secrète", StringComparison.Ordinal),
            "The expanded parent lost the original words between the two quotation anchors.");
        var compactBlocks = await ExportSvg(view);
        watch.Restart();
        Click(Named<Button>(view, "TreeTab"));
        view.UpdateLayout();
        Console.WriteLine($"Odours reference: {items.Count} cards; expanded WPF blocks {blockCost:F1} ms, tree {watch.Elapsed.TotalMilliseconds:F1} ms.");
        var compactTree = await ExportSvg(view);
        var cancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Response = new ScriptedAnalysis(source, SentenceAnalysisService.LongTaskName,
            [(Task.CompletedTask, compact[..split]), (cancelGate.Task, compact[split..])]);
        Click(Named<Button>(studio, "AnalyzeButton"));
        try
        {
            await Until(() => preview.IsVisible, "A retry did not show its preview.");
            Require(Named<ContentControl>(view, "GraphHost").IsVisible, "The preview replaced a previously verified tree.");
            Click(stop);
            await Until(() => stop.Visibility == Visibility.Collapsed, "The retry did not stop.");
            Require(!preview.IsVisible && preview.DataContext is null && HighlightedText(original) == "qui la traverse sans y avoir vécu",
                "Cancelling left a stale preview or changed the reader's selection.");
        }
        finally { cancelGate.TrySetResult(); }
        var full = SentenceAnalysisBalance.Prepare(LegacyAnalysisAdapter.Convert(source, outline).Analysis);
        view.ShowAnalysis(full, preserveState: true);
        Require(System.Xml.Linq.XNode.DeepEquals(compactTree, await ExportSvg(view)), "Tree export differs between compact and full quotations.");
        Click(Named<Button>(view, "BlocksTab"));
        Require(System.Xml.Linq.XNode.DeepEquals(compactBlocks, await ExportSvg(view)), "Semantic block export differs between compact and full quotations.");
        LoadFixture(studio, "Proust-short");
        editor.Text = passage;
        watch.Restart();
        await (Task)studio.GetType().GetMethod("AnalyzeAsync", Hidden)!.Invoke(studio, null)!;
        view.UpdateLayout();
        Console.WriteLine($"Odours reference: matching local history to displayed first level {watch.Elapsed.TotalMilliseconds:F1} ms.");
        SetAllBranches(view, expanded: true);
        Require(provider.Requests == requests + 2 && BlockText(blocks, Id(rootLabel)).Trim(' ', '…', '.') == "C’étaient de ces chambres de province",
            "Reopening a saved outline lost its main head or requested it again.");
    }
}
