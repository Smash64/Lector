using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Lector.App.SentenceStudio;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private static async Task VerifyFronted(SentenceStudioWorkspace studio, SentenceStudioView view,
        RichTextBox original, FakeProvider provider)
    {
        var input = File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", "French-fronted.txt"))
            .ReplaceLineEndings("\n").Trim().Split("\n\n");
        provider.Sections = input;
        var before = provider.Requests;
        Named<TextBox>(studio, "SourceEditor").Text = input[0];
        var list = Named<ListBox>(view, "ReadingList");
        var watch = Stopwatch.StartNew();
        Click(Named<Button>(studio, "AnalyzeButton"));
        try
        {
            await Until(() => list.IsVisible && list.Items.Count >= 5 && provider.Requests == before + 3,
                "Local structure missing before the first token.");
            var quickMs = watch.ElapsedMilliseconds;
            var blocks = Named<ListBox>(view, "BlocksList");
            var graph = Named<ContentControl>(view, "GraphHost");
            Click(Named<Button>(view, "BlocksTab"));
            view.UpdateLayout();
            Require(blocks.IsVisible && blocks.Items.Count >= 5 && !list.IsVisible &&
                !Named<Button>(view, "ExportImageButton").IsEnabled, "No local blocks before the first token.");
            var blocksMs = watch.ElapsedMilliseconds;
            var ids = BlockIds(blocks);
            var lastId = ids.Single(id => BlockText(blocks, id).StartsWith("quand on", StringComparison.Ordinal));
            SelectBlock(blocks, lastId);
            Require(HighlightedText(original).StartsWith("quand on", StringComparison.Ordinal), "Draft block lost its source.");
            Click(Named<Button>(view, "TreeTab"));
            view.UpdateLayout();
            await Until(() => graph.IsVisible && GraphElements(graph.Content).Contains(lastId), "No local tree before the first token.");
            Console.WriteLine($"French fronted clause, elapsed from click with all three streams paused: outline {quickMs} ms, blocks {blocksMs} ms, tree {watch.ElapsedMilliseconds} ms ({ids.Count} cards).");
            Click(GraphNodeButton(graph.Content, lastId));
            Require(HighlightedText(original).StartsWith("quand on", StringComparison.Ordinal) &&
                !Named<Button>(view, "ExportImageButton").IsEnabled, "Preview tree exported or lost the source span.");
            SaveThemePreview(Window.GetWindow(view)!, "preview-tree");
            Click(Named<Button>(view, "QuickTab"));
        }
        finally { provider.Resume.TrySetResult(); }
        await Until(() => Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed, "Section merge timed out.");
        await Pump();
        Require(list.IsVisible && list.Items.Count >= 20 && provider.Requests == before + 3, "Missing translated quick tree.");
        SaveThemePreview(Window.GetWindow(view)!, "quick-reading");
        list.SelectedIndex = list.Items.Count - 1;
        await Pump();
        Require(HighlightedText(original) == "quand on s’éloigne des domaines les plus légitimes",
            "Final section offsets drifted in the quick outline.");
        Click(Named<Button>(view, "TreeTab"));
        Require(Named<ContentControl>(view, "GraphHost").IsVisible, "Full tree unavailable after reading.");
        provider.Sections = null;

        // A reproducible scheduling comparison. Only the concurrency limit varies.
        // Real service latency, rate limits and prompt processing are not simulated.
        async Task<(long Time, string Cards)> Replay(bool concurrent)
        {
            var fake = new FakeProvider("") { Sections = input, SupportsThreeSentenceSections = concurrent, SectionDelayMs = 350 };
            fake.Resume.SetResult();
            var service = new SentenceAnalysisService(fake);
            var timer = Stopwatch.StartNew();
            var result = await service.AnalyzeAsync(SentenceSourceCleaner.Prepare(input[0]), "zh", "zh", null, null);
            timer.Stop();
            Require(result?.Result.Issues.Count == 0 && fake.Requests == 3, "Section replay failed.");
            return (timer.ElapsedMilliseconds, System.Text.Json.JsonSerializer.Serialize(result!.Result.Analysis.Nodes));
        }
        var two = await Replay(false);
        var three = await Replay(true);
        Require(two.Cards == three.Cards, "Parallelism changed the validated result.");
        Console.WriteLine($"Three fixed 350 ms mock responses: two slots {two.Time} ms, three slots {three.Time} ms, identical verified nodes.");
    }

    private static async Task VerifyJunctionNumbers(SentenceStudioView view, ListBox blocks, RichTextBox original)
    {
        const string source = "Je lis, elle écrit quand le soir tombe, mais par précaution il marche lentement.";
        const string reply = """
            @fr
            0 S||
            1 M|阅读|Je lis
            1 C|写作|elle écrit
            2 R|时间|quand le soir tombe
            1 C|转折|mais par précaution il marche lentement
            2 G|修饰组|par précaution … lentement
            @end
            """;
        var parsed = LegacyAnalysisAdapter.Convert(source, reply);
        Require(parsed.Issues.Count == 0, "The junction fixture failed to align.");
        view.ShowAnalysis(parsed.Analysis);
        Click(Named<Button>(view, "BlocksTab"));
        Require(BlockIds(blocks).SetEquals(["1"]) && BlockText(blocks, "1") == source,
            "A new coordinated sentence should start as one card containing the entire sentence.");
        SetAllBranches(view, expanded: false);
        Require(BlockIds(blocks).SetEquals(["1"]) && BlockText(blocks, "1") == source,
            "Collapse all did not restore the complete source card.");
        Click(Named<Button>(view, "NextLevelButton"));
        Require(BlockIds(blocks).SetEquals(["1", "2", "3", "5"]) && BlockText(blocks, "1") == "",
            "The first expansion must display the point with exactly three separate matrix cards.");
        Click(Named<Button>(view, "NextLevelButton"));
        Require(BlockIds(blocks).Contains("4"), "The next level did not reveal the time clause.");
        Click(Named<Button>(view, "TreeTab"));
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        await Until(() => GraphElements(graph).Contains("4"), "The expanded junction tree did not render.");
        var parent = GraphText(graph, "3");
        var childTitle = ((StackPanel)GraphNodeButton(graph, "4").Content).Children.OfType<TextBlock>().First();
        static string Runs(TextBlock block) => string.Concat(block.Inlines.OfType<Run>().Select(run => run.Text));
        Require(Runs(parent).Contains("[1]", StringComparison.Ordinal) && Runs(childTitle).Contains("[1]", StringComparison.Ordinal),
            $"The child card and its original position must show matching numbers. Parent '{Runs(parent)}', title '{Runs(childTitle)}'.");
        Require(GraphNodeButton(graph, "1") is { Content: null, Width: 12, Height: 12 },
            "A junction should be an empty point.");
        var combined = Runs(GraphText(graph, "6"));
        var marked = Runs(GraphText(graph, "5"));
        Require(combined == "par précaution … lentement" && !marked.Contains("précaution", StringComparison.Ordinal) &&
            !marked.Contains("lentement", StringComparison.Ordinal) &&
            marked.IndexOf("[1]", StringComparison.Ordinal) < marked.IndexOf("il marche", StringComparison.Ordinal) &&
            marked.LastIndexOf("[1]", StringComparison.Ordinal) > marked.IndexOf("il marche", StringComparison.Ordinal),
            $"The two separated modifiers should share a number without hiding the governing words. Group '{combined}', parent '{marked}'.");
        Click(GraphNodeButton(graph, "4"));
        Require(HighlightedText(original) == "quand le soir tombe", "Numbering changed the child source highlight.");
        Require(original.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines.OfType<Run>())
            .Any(run => run.Text == "quand le soir tombe" && run.Background is SolidColorBrush brush &&
                brush.Color == Color.FromRgb(0xBC, 0xE4, 0xD1)), "The original-text highlight was not pale green.");
        var svg = await ExportSvg(view);
        Require(svg.Descendants(svg.Name.Namespace + "path").Count() == 5 &&
            svg.Descendants(svg.Name.Namespace + "tspan").Any(span =>
                (string?)span.Attribute("fill") == "#397D68" && span.Value.Contains("[1]", StringComparison.Ordinal)),
            "The exported junction tree lost its edges or numbered reference.");
        Click(Named<Button>(view, "PreviousLevelButton"));
        await Until(() => !GraphElements(graph).Contains("4"), "The previous level did not hide the numbered attachment.");
        Require(!GraphText(graph, "3").Text.Contains("[1]", StringComparison.Ordinal),
            "Collapsing an attachment left its reference behind.");

        var savedSize = Application.Current.Resources["ChatContentFontSize"];
        var document = original.Document;
        try
        {
            Application.Current.Resources["ChatContentFontSize"] = 28.0;
            await Pump();
            Require(ReferenceEquals(document, original.Document) && document.FontSize == 36 &&
                GraphText(graph, "3").FontSize == 28, "The shared text size did not scale the original and tree in place.");
            Click(Named<Button>(view, "BlocksTab"));
            await Pump();
            Require(FindCardBody(blocks) is { FontSize: 30 }, "The shared text size did not scale the semantic cards.");
        }
        finally { Application.Current.Resources["ChatContentFontSize"] = savedSize; }

        const string strether = ".But Strether’s sense of these things, and Strether’s only, should avail me for showing them; I should know them but through his more or less groping knowledge of them, since his very gropings would figure among his most interesting motions, and a full observance of the rich rigour I speak of would give me more of the effect I should be most “after” than all other possible observances together.";
        const string stretherReply = """
            @en
            0 S||
            1 M|First matrix clause|But Strether’s sense of these things, and Strether’s only, should avail me for showing them
            1 C|Second matrix clause|I should know them but through his more or less groping knowledge of them
            2 R|Cause|since his very gropings would figure among his most interesting motions
            1 C|Third matrix clause|and a full observance of the rich rigour I speak of would give me more of the effect I should be most “after” than all other possible observances together
            @end
            """;
        var longSentence = LegacyAnalysisAdapter.Convert(strether, stretherReply).Analysis;
        view.ShowAnalysis(longSentence);
        Click(Named<Button>(view, "TreeTab"));
        await Until(() => GraphIds().SetEquals(["1"]), "The long coordinated sentence did not start folded.");
        Require(OriginalGraphText(graph, "1") == strether, "The folded graph card truncated the long sentence.");
        var viewport = (ScrollViewer)graph.GetType().GetField("viewport", Hidden)!.GetValue(graph)!;
        Require(viewport.ToolTip is null, "The graph background still has a hover hint.");
        Click(Named<Button>(view, "NextLevelButton"));
        await Until(() => GraphIds().SetEquals(["1", "2", "3", "5"]), "The long coordinated sentence did not expand into three branches.");
        Click(GraphNodeButton(graph, "1"));
        await Until(() => GraphIds().SetEquals(["1"]), "Clicking the point did not collapse the branches.");
        Require(OriginalGraphText(graph, "1") == strether, "Collapsing the long sentence did not restore its complete card.");
        Console.WriteLine("Junctions: full initial card, three matrix branches, one-level navigation, point collapse and no background hint passed.");

        HashSet<string> GraphIds() => GraphElements(graph).Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);

        static TextBlock? FindCardBody(DependencyObject element)
        {
            if (element is TextBlock text && SentenceCardNumbers.GetBody(text) is not null) return text;
            for (var child = 0; child < VisualTreeHelper.GetChildrenCount(element); child++)
                if (FindCardBody(VisualTreeHelper.GetChild(element, child)) is { } body) return body;
            return null;
        }
    }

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
        const string summary = "引出令人着迷的外省房间";
        const string translation = "那是外省的一类房间……";
        var outline = File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", "Proust-odeurs-outline.txt"))
            .Replace("0 S|引出外省房间|C’étaient de ces chambres de province",
                $"0 S|引出外省房间|C’étaient de ces chambres de province\n=|{summary}|{translation}", StringComparison.Ordinal);
        var compact = outline.Replace("les vertus, la sagesse, les habitudes, toute une vie secrète, invisible, surabondante et morale",
            "les vertus, ~ et morale", StringComparison.Ordinal);
        var split = compact.IndexOf("2 I|", StringComparison.Ordinal);
        var advance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = compact.IndexOf("@end", StringComparison.Ordinal);
        var response = new ScriptedAnalysis(source, SentenceAnalysisService.LongTaskName,
            [(Task.CompletedTask, compact[..split]), (advance.Task, compact[split..end]), (finish.Task, compact[end..])]);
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
            await Until(() => preview.IsVisible && preview.DataContext is SentenceSpinePreview { BranchHead: not null } live && live.Lines.Any(l => l.Translation == translation),
                "No readable spine or attachment appeared during a paused stream.");
            var shown = (SentenceSpinePreview)preview.DataContext;
            Require(shown.Head == "C’étaient de ces chambres de province" && shown.BranchHead == "qui … nous enchantent des mille odeurs" &&
                stop.IsVisible && !blocks.IsVisible && !Named<Button>(view, "ExportImageButton").IsEnabled,
                "An unverified structure became interactive or the preview failed to show its source-aligned heads.");
            var quick = Named<ListBox>(view, "ReadingList");
            Require(quick.IsVisible && shown.Lines.Any(l => l.Translation == translation) && quick.Items.Count >= 2,
                "The quick tree is missing its in-stream translation or branch.");
            Click(Named<Button>(view, "TreeTab"));
            var partialGraph = Named<ContentControl>(view, "GraphHost");
            await Until(() => partialGraph.IsVisible && GraphElements(partialGraph.Content).Contains("preview-1"),
                "Switching to the tree did not show the two source-aligned heads.");
            Require(!preview.IsVisible && !Named<Button>(view, "ExportImageButton").IsEnabled &&
                GraphNodeButton(partialGraph.Content, "preview-0").ToolTip is TextBlock { Text: translation },
                "The preview tree lost its translation or enabled export.");
            Console.WriteLine($"Paused outline replay: readable spine and first relation displayed at {timer.Elapsed.TotalMilliseconds:F0} ms before releasing the remaining rows.");
            advance.TrySetResult();
            await Until(() => GraphElements(partialGraph.Content).Count > 10, "New cards did not stream into the tree.");
            Click(Named<Button>(view, "BlocksTab"));
            Require(blocks.IsVisible && blocks.Items.Count > 10 && !Named<Button>(view, "ExportImageButton").IsEnabled,
                "The two previews did not share their rows.");
            Click(Named<Button>(view, "TreeTab"));
            original.ScrollToVerticalOffset(36);
            await Pump();
            readingOffset = original.VerticalOffset;
        }
        finally { advance.TrySetResult(); finish.TrySetResult(); }
        await Until(() => stop.Visibility == Visibility.Collapsed, "Odours outline never completed.");
        await Pump();
        Require(Math.Abs(original.VerticalOffset - readingOffset) < 2,
            $"Completing the preview moved the source reading position from {readingOffset} to {original.VerticalOffset}.");
        Require(!preview.IsVisible && preview.DataContext is null && provider.Requests == requests + 1 && editor.Text == source && !source.Contains("traverse52"),
            "The odours outline was not requested against the prepared source.");
        Click(Named<Button>(view, "QuickTab"));
        var reading = Named<ListBox>(view, "ReadingList");
        await Pump();
        Require(reading.IsVisible && reading.Items.Count == 26 && !Named<Button>(view, "ExportImageButton").IsEnabled,
            "The full analysis did not project to a local compact tree.");
        reading.SelectedIndex = 0;
        await Pump();
        Require(HighlightedText(original) == "C’étaient de ces chambres de province", "The compact heading did not highlight the original.");
        var watch = Stopwatch.StartNew();
        Click(Named<Button>(view, "BlocksTab"));
        SetAllBranches(view, expanded: true);
        view.UpdateLayout();
        var blockCost = watch.Elapsed.TotalMilliseconds;
        var items = blocks.Items.Cast<object>().ToDictionary(item => (string)item.GetType().GetProperty("Label")!.GetValue(item)!);
        const string rootLabel = "引出外省房间";
        Require(items.Count == 26 && items.ContainsKey(rootLabel),
            "The odours outline lost branches while resolving the French text locally.");
        var rootRow = items[rootLabel];
        blocks.ScrollIntoView(rootRow);
        blocks.UpdateLayout();
        var rootContainer = (ListBoxItem)blocks.ItemContainerGenerator.ContainerFromItem(rootRow)!;
        var card = FindCard(rootContainer) ?? throw new InvalidOperationException("The semantic card was not rendered.");
        var tip = (ToolTip)card.ToolTip;
        tip.PlacementTarget = card;
        tip.IsOpen = true;
        try
        {
            await Pump();
            Require(ToolTipService.GetIsEnabled(card) && tip.Content is TextBlock { Text: translation },
                "Hovering over a semantic card should bind the saved translation.");
        }
        finally { tip.IsOpen = false; }

        static Border? FindCard(DependencyObject element)
        {
            if (element is Border { Name: "BlockCard" } match) return match;
            for (var child = 0; child < VisualTreeHelper.GetChildrenCount(element); child++)
                if (FindCard(VisualTreeHelper.GetChild(element, child)) is { } card) return card;
            return null;
        }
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
        var tree = Named<ContentControl>(view, "GraphHost").Content;
        await Until(() => GraphElements(tree).Contains(Id(rootLabel)), "The root did not appear in the tree.");
        var rootButton = GraphNodeButton(tree, Id(rootLabel));
        Require(rootButton.ToolTip is TextBlock { Text: translation } && rootButton.Content is StackPanel rootPanel &&
            rootPanel.Children.OfType<TextBlock>().Any(text => text.Text == summary),
            "The tree card is missing its summary or hover translation.");
        Console.WriteLine($"Odours reference: {items.Count} cards; expanded WPF blocks {blockCost:F1} ms, tree {watch.Elapsed.TotalMilliseconds:F1} ms.");
        var compactTree = await ExportSvg(view);
        Require(SvgTexts(compactBlocks).Contains(summary) && SvgTexts(compactTree).Contains(summary),
            "The static exports lost the visible long-sentence summary.");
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
        var restored = Block(blocks, Id(rootLabel));
        Require(Read(restored, "Summary") == summary && Read(restored, "HoverText") == translation,
            "Reopening the analysis lost the saved summary or hover translation.");
    }
}
