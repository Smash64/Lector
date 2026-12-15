using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Lector.App;
using Lector.App.SentenceStudio;
using Lector.Core;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static int exitCode;
    private static string root = "";
    private static bool captureImages;
    private static bool aiSettingsOnly;

    [STAThread]
    private static int Main(string[] args)
    {
        root = FindRepository();
        captureImages = args.Contains("--screenshots", StringComparer.Ordinal);
        aiSettingsOnly = args.Contains("--ai-settings", StringComparer.Ordinal);
        using var deadline = new System.Threading.Timer(_ => Environment.Exit(125), null, TimeSpan.FromSeconds(55), Timeout.InfiniteTimeSpan);
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try { await Run(); }
            catch (Exception error) { Console.Error.WriteLine(error); exitCode = 1; }
            finally { Environment.Exit(exitCode); }
        }));
        Dispatcher.Run();
        return exitCode;
    }

    private static async Task Run()
    {
        // Load the published controls without starting a tray icon or opening the user's data directory.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/LECTOR;component/Themes/Controls.xaml", UriKind.Relative) });
        var assembly = typeof(App).Assembly;
        var locales = assembly.GetType("Lector.App.Localizer", true)!;
        foreach (var path in new[] { "Localization/Chat", "Localization/SentenceStudio", "Localization/SentenceWorkspace" })
            locales.GetMethod("RegisterDictionaries", Static)!.Invoke(null, [path]);
        var language = locales.GetMethod("SetLanguage", Static)!;
        language.Invoke(null, ["zh-Hans"]);
        var theme = assembly.GetType("Lector.App.ThemeManager", true)!.GetMethod("SetTheme", Static, [typeof(string)])!;
        theme.Invoke(null, ["light"]);
        app.Resources.MergedDictionaries.Add((ResourceDictionary)locales.GetMethod("Load", Static)!.Invoke(null, ["ChatStyles"])!);
        app.Resources["ChatContentFontSize"] = 16.0;
        if (aiSettingsOnly)
        {
            await VerifyAiSettings();
            return;
        }
        var settingsType = assembly.GetType("Lector.App.SettingsStore", true)!;
        var settingsPath = Path.Combine(Path.GetTempPath(), $"LECTOR-StudioProbe-{Guid.NewGuid():N}");
        var settingsStore = Activator.CreateInstance(settingsType, settingsPath)!;
        var read = settingsType.GetMethod("Read")!;
        var reader = read.CreateDelegate(typeof(Func<>).MakeGenericType(read.ReturnType), settingsStore);
        var managerType = assembly.GetType("Lector.App.ConversationManager", true)!;
        var fake = new FakeProvider(Sample("Proust-short"));
        var manager = Activator.CreateInstance(managerType,
            [DispatchProxy.Create<IConversationRepository, NoRepository>(), fake, reader, (Action<Exception>)(error => throw error)])!;
        var sessionsType = assembly.GetType("Lector.App.SentenceStudio.SentenceStudioSessions", true)!;
        object CreateSessions() => Activator.CreateInstance(sessionsType, [settingsPath])!;
        var sessions = CreateSessions();
        var window = CreateWindow<MainWindow>(manager, settingsStore, false, sessions);
        var mainStyle = window.WindowStyle;
        var floating = CreateWindow<FloatingChatWindow>(manager, settingsPath, sessions);
        window.Show();
        try
        {
            VerifyExportDefaults();
            await VerifyOcrReview(window);
            await Pump();
            window.GetType().GetMethod("ShowHome", Hidden)!.Invoke(window, null);
            await VerifyGalleryPalette(window);
            var entry = Named<Button>(window, "SentenceStudioButton");
            var studioLabel = Named<TextBlock>(window, "SentenceStudioLabel");
            var syntaxIcon = ((StackPanel)entry.Content).Children.OfType<System.Windows.Shapes.Path>().Single();
            var chats = Named<ToggleButton>(window, "ChatsTab");
            var chatIcon = ((StackPanel)chats.Content).Children.OfType<System.Windows.Shapes.Path>().Single();
            Require(entry.Height == chats.Height && studioLabel.FontSize == chats.FontSize &&
                syntaxIcon.Width == chatIcon.Width && syntaxIcon.Height == chatIcon.Height &&
                studioLabel.IsVisible && studioLabel.Text == "句法", "The workspace syntax entry should display an icon and its short label.");
            window.GetType().GetMethod("ShowChats", Hidden)!.Invoke(window, null);
            await Pump();
            Require(studioLabel.IsVisible && studioLabel.Text == "句法" && entry.MinWidth == 66,
                "The conversation page did not keep the workspace syntax icon and label.");
            window.GetType().GetMethod("ShowHome", Hidden)!.Invoke(window, null);
            var mainSize = new Size(window.ActualWidth, window.ActualHeight);
            Click(entry);
            await Pump();
            var host = Named<ContentControl>(window, "SentenceStudioHost");
            var studio = (SentenceStudioWorkspace)host.Content;
            var navigation = Named<DockPanel>(window, "MainNavigation");
            var header = (FrameworkElement)navigation.Children[0];
            Require(window.WindowState == WindowState.Normal && window.WindowStyle == mainStyle &&
                HasSize(window, mainSize) && header.IsVisible &&
                HasSize(host, new Size(navigation.ActualWidth, navigation.ActualHeight - header.ActualHeight)) &&
                Named<FrameworkElement>(window, "ChatGallery").IsVisible == false,
                "The Studio changed the window size or failed to fill the area below the shared navigation.");
            var view = Named<SentenceStudioView>(studio, "AnalysisView");
            var original = Named<RichTextBox>(view, "OriginalText");
            var blocks = Named<ListBox>(view, "BlocksList");
            var shortExample = Sample("Proust-short");
            var shortSource = SourceOf(shortExample);
            Require(!Named<Button>(view, "ExportImageButton").IsEnabled && !Directory.Exists(HistoryFolder(settingsPath)),
                "An empty workspace had an export or created a history directory prematurely.");
            var editor = Named<TextBox>(studio, "SourceEditor");
            const string wrappedSource = "des chambres5\r\n que j’avais habitées\nen 1900.\r\n \r\nDeuxième\rparagraphe.";
            var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, wrappedSource), false,
                DataFormats.UnicodeText) { RoutedEvent = DataObject.PastingEvent };
            editor.RaiseEvent(paste);
            Require(!paste.CommandCancelled && (string)paste.DataObject.GetData(paste.FormatToApply) ==
                "des chambres5 que j’avais habitées en 1900.\n\nDeuxième paragraphe.",
                "The Studio paste handler did not join wrapped lines and preserve the paragraph.");
            editor.Text = wrappedSource;
            Click(Named<Button>(studio, "SourceButton"));
            await Pump();
            Require(!editor.IsVisible &&
                new TextRange(original.Document.ContentStart, original.Document.ContentEnd).Text.ReplaceLineEndings("\n").TrimEnd('\n') ==
                "des chambres que j’avais habitées en 1900.\n\nDeuxième paragraphe.",
                "Closing the editor did not preview the joined source with footnote cleanup and the paragraph preserved.");
            LoadFixture(studio, "Proust-short");
            await Pump();
            Require(blocks.Visibility == Visibility.Visible,
                "The Studio did not open on the main semantic blocks.");
            Require(new[] { "ReadingTab", "DependenciesTab", "RawTab", "DetailCard", "DetailRows", "LayerChoice", "ProgressiveExpandToggle" }
                .All(name => view.FindName(name) is null) && view.FindName("OptionsButton") is null &&
                studio.FindName("DetailedButton") is null && studio.FindName("ExamplesButton") is null,
                "Removed Studio panels are still present.");
            VerifyStructureTools(view);
            Require(new TextRange(original.Document.ContentStart, original.Document.ContentEnd).Text.TrimEnd('\r', '\n') == shortSource,
                "Source changed in WPF view.");
            Require(blocks.Items.Count >= 6, "First structural level has no main constituents.");
            var originalDocument = original.Document;
            SelectBlock(blocks, "verb");
            await Pump();
            Require(original.Selection.Text == "passais", "Selecting a structural block did not highlight passais.");
            Require(ReferenceEquals(original.Document, originalDocument) && HighlightedText(original) == "passais",
                "The semantic block did not paint an exact, persistent highlight in the existing document.");
            await VerifyThemes(window, floating, original);
            await VerifyOriginalDrag(view, original, shortSource);
            SelectBlock(blocks, "verb");
            Click(Named<Button>(view, "TreeTab"));
            Require(original.Selection.Text == "passais", "Selection was lost when switching views.");
            await Pump();
            Require(Named<ContentControl>(view, "GraphHost").Visibility == Visibility.Visible && blocks.Visibility == Visibility.Collapsed,
                "The syntax tree did not replace the semantic blocks.");
            var graph = Named<ContentControl>(view, "GraphHost").Content;
            var graphTools = (WrapPanel)((DockPanel)((UserControl)graph).Content).Children[0];
            Require(graphTools.Children.OfType<Button>().Count() == 3,
                "The graph toolbar still shows an action beyond zoom out, zoom in and fit.");
            VerifyTreeDirection(graph);
            await VerifyHorizontalWheel(window, graph);
            var parsedTree = LegacyAnalysisAdapter.Convert(shortSource, shortExample).Analysis;
            SetAllBranches(view, expanded: false);
            await Pump();
            var roots = parsedTree.Nodes.Where(node => node.ParentId is null).ToArray();
            await VerifyGraphExport(view, graph, roots, shortSource);
            await VerifyEmfExport(view, roots, tree: true);
            SetAllBranches(view, expanded: true);
            await Pump();
            await VerifyGraphExport(view, graph, parsedTree.Nodes);
            await VerifyEmfExport(view, parsedTree.Nodes, tree: true);
            await VerifyPdfExport(view);
            VerifyTreeDirection(graph);
            Require(original.Selection.Text == "passais" && HighlightedText(original) == "passais",
                "Collapsing and exporting the tree lost the selected node's highlight.");
            Click(GraphNodeButton(graph, "object"));
            Require(original.Selection.Text == "la" && HighlightedText(original) == "la",
                "Selecting the direct object did not paint the new span and clear the previous highlight.");
            var currentOffset = (int)view.GetType().GetMethod("OffsetAt", Hidden)!.Invoke(view, [original.Selection.Start])!;
            Require(currentOffset == shortSource.LastIndexOf("la", StringComparison.Ordinal), "The repeated word highlighted the wrong offset.");
            await VerifyFullPane(studio, view, Named<ContentControl>(view, "GraphHost"));
            Save(studio, "syntax-tree");
            Click(Named<Button>(view, "BlocksTab"));
            await VerifyEmfExport(view, parsedTree.Nodes, tree: false);
            await VerifyFullPane(studio, view, blocks);
            var firstArticle = (TextPointer)view.GetType().GetMethod("PointerAt", Hidden)!
                .Invoke(view, [shortSource.IndexOf("la", StringComparison.Ordinal)])!;
            original.Selection.Select(firstArticle, firstArticle);
            view.GetType().GetMethod("SelectOriginalAt", Hidden)!.Invoke(view, [firstArticle]);
            Require((string?)blocks.SelectedItem?.GetType().GetProperty("Id")?.GetValue(blocks.SelectedItem) == "time",
                "Selecting the first occurrence did not select its containing semantic block.");
            Click(Named<Button>(view, "TreeTab"));
            await Pump();
            VerifyTreeDirection(graph);
            Click(Named<Button>(view, "FocusButton"));
            Require(view.ClearFocusMode(), "Focus mode did not activate or return.");

            theme.Invoke(null, ["dark"]);
            LoadFixture(studio, "Proust-long");
            Click(Named<Button>(view, "BlocksTab"));
            SetAllBranches(view, expanded: true);
            await Pump();
            SelectBlock(blocks, "tapestry");
            await Pump();
            Require(original.Selection.Text.StartsWith("où, sur la tenture", StringComparison.Ordinal), "The long subordinate clause was not selected.");
            await VerifyBlocksExport(view, blocks);
            Save(studio, "semantic-blocks");
            await VerifyNestedExcerpts(view, blocks, original);
            await VerifyLevelNavigation(view, blocks);
            await VerifyProustRooms(studio, view, blocks, original);
            view.Width = 470;
            await Pump();
            Require(Grid.GetRow(Named<Border>(view, "AnalysisPane")) == 2, "Narrow Studio did not stack vertically.");
            language.Invoke(null, ["fr"]);
            await Pump();
            Require((Named<Button>(view, "BlocksTab").ToolTip as string)?.Contains("sémantique",
                StringComparison.OrdinalIgnoreCase) == true &&
                (Named<Button>(view, "TreeTab").ToolTip as string)?.Contains("syntaxique",
                    StringComparison.OrdinalIgnoreCase) == true,
                "French resources did not apply.");
            language.Invoke(null, ["zh-Hans"]);
            view.ClearValue(FrameworkElement.WidthProperty);
            LoadFixture(studio, "Proust-short");
            Require(!Directory.Exists(HistoryFolder(settingsPath)), "Rendering test structures created saved analysis records.");
            editor.Text = shortSource.Replace(" passais ", "\r\npassais\n", StringComparison.Ordinal);
            Click(Named<Button>(studio, "AnalyzeButton"));
            for (var i = 0; i < 100 && fake.Requests == 0; i++) await Task.Delay(40);
            for (var i = 0; i < 100 && Named<Button>(studio, "StopButton").Visibility == Visibility.Visible; i++) await Task.Delay(40);
            Require(fake.Requests == 1 && Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed &&
                Named<TextBlock>(studio, "Status").Visibility == Visibility.Collapsed, "The simulated AI analysis did not reach the view.");
            SetAllBranches(view, expanded: true);
            SelectBlock(blocks, "verb");
            var expandedBlocks = BlockIds(blocks);
            EscapeStudio(studio);
            Require(!host.IsVisible && window.WindowState == WindowState.Normal && window.WindowStyle == mainStyle &&
                Named<FrameworkElement>(window, "ChatGallery").IsVisible,
                "Backing out did not restore the original workspace page and window state.");
            Click(entry);
            await Pump();
            Require(ReferenceEquals(host.Content, studio) && BlockIds(blocks).SetEquals(expandedBlocks) && original.Selection.Text == "passais",
                "Reopening lost the workspace, analysis, level, or selection.");

            var numericReply = WithNumericIds(Sample("Proust-short"), out var ids);
            var remoteBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tokenBoundary = numericReply.IndexOf("\"tokens\"", StringComparison.Ordinal);
            var numericScript = new ScriptedAnalysis(shortSource, SentenceAnalysisService.TaskName,
                [(Task.CompletedTask, numericReply[..tokenBoundary]), (remoteBody.Task, numericReply[tokenBoundary..])]);
            fake.Response = numericScript;
            Click(Named<Button>(studio, "AnalyzeButton"));
            try
            {
                await Until(() => Volatile.Read(ref numericScript.ConsumedChunks) == 1,
                    "The mock provider did not reach the pause in the retry.");
                Require(fake.Requests == 2 && Named<Button>(studio, "StopButton").IsVisible &&
                    BlockIds(blocks).SetEquals(expandedBlocks) && original.Selection.Text == "passais",
                    "The retry changed the previous structure or its selection before the full reply arrived.");
                EscapeStudio(studio);
                Require(!host.IsVisible, "The Studio did not leave the page during analysis.");
            }
            finally { remoteBody.TrySetResult(); }
            await Until(() => Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed,
                "The pending analysis did not finish while the Studio was closed.");
            Click(entry);
            await Pump();
            Require(ReferenceEquals(host.Content, studio) && BlockIds(blocks).Contains(ids["verb"].ToString(CultureInfo.InvariantCulture)) &&
                original.Selection.Text == "passais" && HighlightedText(original) == "passais",
                "The completed numeric analysis and its selection did not survive reopening.");
            Click(Named<Button>(view, "TreeTab"));
            await Pump();
            view.GetType().GetMethod("SelectGraphItem", Hidden)!.Invoke(view,
                [ids["object"].ToString(CultureInfo.InvariantCulture)]);
            Require(original.Selection.Text == "la" &&
                (int)view.GetType().GetMethod("OffsetAt", Hidden)!.Invoke(view, [original.Selection.Start])! ==
                shortSource.LastIndexOf("la", StringComparison.Ordinal),
                "The numeric tree node did not highlight the exact repeated occurrence.");
            EscapeStudio(studio);
            floating.Show();
            await Pump();
            SaveThemePreview(floating, "chat-dark");
            var floatingSize = new Size(floating.ActualWidth, floating.ActualHeight);
            var floatingSizeMode = floating.SizeToContent;
            var floatingEntry = Named<Button>(floating, "SentenceStudioButton");
            Require(floatingEntry.Content is System.Windows.Shapes.Path && AutomationProperties.GetName(floatingEntry).Length > 0,
                "The floating syntax entry should use an accessible icon by itself.");
            Click(floatingEntry);
            await Pump();
            var floatingHost = Named<ContentControl>(floating, "SentenceStudioHost");
            Require(ReferenceEquals(floatingHost.Content, studio) && floating.WindowState == WindowState.Normal &&
                HasSize(floating, floatingSize) && original.Selection.Text == "la",
                "The floating title entry lost the shared analysis or resized the window.");
            await VerifyFullPane(studio, view, Named<ContentControl>(view, "GraphHost"));
            EscapeStudio(studio);
            Require(!floatingHost.IsVisible && floating.WindowState == WindowState.Normal && floating.SizeToContent == floatingSizeMode,
                "Backing out did not restore the floating window.");
            window.WindowState = WindowState.Maximized;
            await Pump();
            var maximizedSize = new Size(window.ActualWidth, window.ActualHeight);
            Click(entry);
            await Pump();
            Require(window.WindowState == WindowState.Maximized && window.WindowStyle == mainStyle && HasSize(window, maximizedSize),
                "Opening the Studio changed an already maximized workspace.");
            await VerifyFullPane(studio, view, Named<ContentControl>(view, "GraphHost"));
            EscapeStudio(studio);
            Require(window.WindowState == WindowState.Maximized, "Returning changed an already maximized workspace.");
            await VerifyHistory(manager, settingsStore, CreateSessions(), settingsPath, shortSource, fake);
            Click(entry);
            await VerifyHistoryReuse(studio, view, settingsPath, shortSource, fake);
            await VerifyCompleteAnalysis(studio, view, blocks, original, settingsPath, fake);
            await VerifyBalancedCards(studio, view, blocks, original, fake);
            await VerifyOdoursOutline(studio, view, blocks, original, fake);
            await VerifyHtmlExport(view);
            theme.Invoke(null, ["light"]);
            await VerifyJunctionNumbers(view, blocks, original);
            await VerifyFronted(studio, view, original, fake);
            await VerifyArchiveUi(window, studio, original);
            await VerifyMultipleRoots(studio, view, blocks, shortSource, fake);
            await VerifyArchiveStorage();
            await VerifyModernMenus(window, theme);
            await VerifyConversationArchiveUi();
            await VerifyAiSettings();
            Console.WriteLine("Runtime WPF: atomic completed analysis, interrupted retry preservation, balanced cards and exports, native monitor fullscreen and restoration, filled view icons, horizontal tree, visible vector and PNG exports, compact lazy history and single-row deletion, mixed-depth alignment and Ctrl+arrow shortcuts, footnotes and exact highlights passed.");
        }
        finally
        {
            typeof(FloatingChatWindow).GetMethod("CloseForExit", Hidden)!.Invoke(floating, null);
            window.Close();
            ((IDisposable)sessions).Dispose();
            var historyFolder = HistoryFolder(settingsPath);
            if (Directory.Exists(historyFolder))
            {
                foreach (var file in Directory.EnumerateFiles(historyFolder, "*.jsonl"))
                    File.Delete(file);
                File.Delete(Path.Combine(historyFolder, "archive.json"));
                Directory.Delete(historyFolder);
            }
            if (Directory.Exists(settingsPath))
            {
                File.Delete(Path.Combine(settingsPath, "floating-window.json"));
                Directory.Delete(settingsPath);
            }
        }
    }

    private static string HistoryFolder(string profile) => Path.Combine(profile, "SentenceStudioHistory");

    private static async Task VerifyCompleteAnalysis(SentenceStudioWorkspace studio, SentenceStudioView view,
        ListBox blocks, RichTextBox original, string profile, FakeProvider provider)
    {
        var fixture = Sample("Proust-rooms");
        var source = SourceOf(fixture);
        var analysis = LegacyAnalysisAdapter.Convert(source, fixture).Analysis;
        var expectedCards = SentenceAnalysisBalance.Prepare(analysis with { Tokens = [], Annotations = [] }).Nodes;
        var nodes = analysis.Nodes.OrderBy(node => node.Depth).ThenBy(node => node.StartOffset).ToArray();
        var ids = nodes.Select((node, index) => (node.Id, Number: index + 1))
            .ToDictionary(item => item.Id, item => item.Number, StringComparer.Ordinal);
        var firstLayer = nodes.Where(node => node.Depth <= 1).ToArray();
        var details = nodes.Where(node => node.Depth is 2 or 3).ToArray();
        var tail = nodes.Where(node => node.Depth > 3).ToArray();
        var resumeDetails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousPath = Directory.GetFiles(HistoryFolder(profile), "*.jsonl").Single();
        var previousRecord = File.ReadAllText(previousPath);
        var requestCount = provider.Requests;
        var prefix = "{\"language\":\"fr\",\"nodes\":[" + Rows(firstLayer);
        var script = new ScriptedAnalysis(source, SentenceAnalysisService.LongTaskName,
            [
                (Task.CompletedTask, prefix),
                (resumeDetails.Task, "," + Rows(details)),
                (finish.Task, "," + Rows(tail) + "]}")
            ]);
        provider.Response = script;
        var stop = Named<Button>(studio, "StopButton");
        var next = Named<Button>(view, "NextLevelButton");
        var selected = analysis.Nodes.Single(node => node.Id == "revisit");
        Named<TextBox>(studio, "SourceEditor").Text = source;
        Click(Named<Button>(studio, "AnalyzeButton"));
        try
        {
            await Until(() => Volatile.Read(ref script.ConsumedChunks) == 1, "The long response did not reach its first pause.");
            await Pump();
            Require(stop.IsVisible && !blocks.IsVisible && !next.IsEnabled,
                "The incomplete main layer was published or offered an expansion before the complete structure arrived.");
            resumeDetails.TrySetResult();
            await Until(() => Volatile.Read(ref script.ConsumedChunks) == 2, "The long response did not reach its second pause.");
            await Pump();
            Require(stop.IsVisible && !blocks.IsVisible && !next.IsEnabled &&
                Directory.GetFiles(HistoryFolder(profile), "*.jsonl").Length == 1,
                "Incomplete detail appeared or was saved in history before the reply finished.");
            finish.TrySetResult();
            await Until(() => stop.Visibility == Visibility.Collapsed, "The long analysis did not complete.");
            Require(blocks.IsVisible && BlockIds(blocks).Contains(Id(selected.Id)) && next.IsEnabled,
                "The initial reading view did not arrive with the completed long analysis.");
            SetAllBranches(view, expanded: true);
            var allIds = expectedCards.Select(node => Id(node.Id)).ToHashSet(StringComparer.Ordinal);
            Require(BlockIds(blocks).SetEquals(allIds) && provider.Requests == requestCount + 1,
                "Expanding the complete analysis omitted model nodes or sent another request.");
            SelectBlock(blocks, Id(selected.Id));
            Require(original.Selection.Text == selected.Text && HighlightedText(original) == selected.Text,
                "The completed structural analysis lost its exact selected source span.");

            var stored = Directory.GetFiles(HistoryFolder(profile), "*.jsonl");
            Require(stored.Length == 2 && File.ReadAllText(previousPath) == previousRecord,
                "A completed analysis should add one entry and preserve the previous history.");
            var completedPath = stored.Single(path => path != previousPath);
            var completeRecord = File.ReadAllText(completedPath);
            var lines = File.ReadAllLines(completedPath);
            using var saved = JsonDocument.Parse(lines[1]);
            Require(JsonSerializer.Deserialize<string>(lines[0]) == source &&
                saved.RootElement.GetProperty("nodes").GetArrayLength() == expectedCards.Count,
                "The saved record omitted part of the completed analysis.");

            provider.Response = new(source, SentenceAnalysisService.LongTaskName, [(Task.CompletedTask, prefix)]);
            Click(Named<Button>(studio, "AnalyzeButton"));
            await Until(() => provider.Requests == requestCount + 2 && stop.Visibility == Visibility.Collapsed,
                "The truncated retry did not terminate.");
            Require(BlockIds(blocks).SetEquals(allIds) && original.Selection.Text == selected.Text &&
                HighlightedText(original) == selected.Text && Named<TextBlock>(studio, "Status").IsVisible &&
                File.ReadAllText(completedPath) == completeRecord &&
                File.ReadAllText(previousPath) == previousRecord && Directory.GetFiles(HistoryFolder(profile), "*.jsonl").Length == 2,
                "A truncated retry changed the complete tree, its selection, or its saved history.");
        }
        finally
        {
            resumeDetails.TrySetResult();
            finish.TrySetResult();
        }

        string Id(string id) => ids[id].ToString(CultureInfo.InvariantCulture);
        string Rows(IEnumerable<SyntaxNode> layer) => string.Join(',', layer.Select(node =>
            JsonSerializer.Serialize<object?[]>(
                [ids[node.Id], node.ParentId is { } parent ? (int?)ids[parent] : null, node.NodeType.ToString(),
                    node.StartOffset, node.Span.EndOffset, node.Label])));
    }

    private static async Task VerifyBalancedCards(SentenceStudioWorkspace studio, SentenceStudioView view,
        ListBox blocks, RichTextBox original, FakeProvider provider)
    {
        const string source = "C’étaient des chambres que j’avais autrefois habitées dans cette maison.";
        const int cliticLength = 2;
        var span = new TextSpan(0, source.Length);
        SyntaxNode[] nodes =
        [
            new("sentence", span, SyntaxNodeType.Sentence) { Label = "Phrase" },
            new("main", span, SyntaxNodeType.MainClause) { ParentId = "sentence", Label = "Description" },
            new("clitic", new TextSpan(0, cliticLength), SyntaxNodeType.Subject) { ParentId = "main", Label = "Sujet" },
            new("predicate", new TextSpan(cliticLength, source.Length - cliticLength), SyntaxNodeType.Predicate)
                { ParentId = "main", Label = "Prédicat" }
        ];
        var legacy = SentenceAnalysisValidator.Validate(new SentenceAnalysis(source) { Language = "fr", Nodes = nodes });
        Require(legacy.Issues.Count == 0, "The balanced card fixture has invalid source ranges.");
        view.ShowAnalysis(legacy.Analysis);
        SetAllBranches(view, expanded: false);
        Require(BlockIds(blocks).SetEquals(["sentence"]) && BlockText(blocks, "sentence") == source,
            "The collapsed parent did not retain its complete source.");

        SetAllBranches(view, expanded: true);
        const string legacyHead = "C’étaient des chambres …";
        Require(BlockText(blocks, "sentence") == legacyHead && BlockText(blocks, "main") == legacyHead &&
            BlockText(blocks, "clitic") == source[..cliticLength],
            "An expanded legacy parent retained only its ellipsis or its French clitic.");

        Click(Named<Button>(view, "TreeTab"));
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        await Until(() => GraphElements(graph).Contains("clitic"), "The expanded legacy tree did not render.");
        Require(OriginalGraphText(graph, "sentence") == legacyHead && OriginalGraphText(graph, "main") == legacyHead,
            "The expanded graph cards did not retain meaningful parent text.");
        var svg = await ExportSvg(view);
        VerifySvgCards(svg, nodes.Length);
        Require(SvgTexts(svg).Count(text => text == legacyHead) == 2,
            "The exported expanded tree did not reuse the concise source phrase.");

        var reply = JsonSerializer.Serialize(new
        {
            language = "fr",
            nodes = new object?[][]
            {
                [1, null, "Sentence", 0, source.Length, "Phrase"],
                [2, 1, "MainClause", 0, source.Length, "Description"],
                [3, 2, "Subject", 0, cliticLength, "Sujet"],
                [4, 2, "Predicate", cliticLength, source.Length, "Prédicat"]
            }
        });
        var requestCount = provider.Requests;
        provider.Response = new(source, SentenceAnalysisService.TaskName, [(Task.CompletedTask, reply)]);
        Named<TextBox>(studio, "SourceEditor").Text = source;
        Click(Named<Button>(studio, "AnalyzeButton"));
        await Until(() => provider.Requests == requestCount + 1 && Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed,
            "The balanced French reply did not complete.");
        SetAllBranches(view, expanded: true);
        Require(BlockIds(blocks).SetEquals(["1", "2", "4"]) && BlockText(blocks, "4") == source,
            "The completed analysis failed to absorb the standalone C’ into its predicate.");
        SelectBlock(blocks, "4");
        Require(original.Selection.Text == source && HighlightedText(original) == source,
            "The balanced predicate did not highlight its complete French source span.");

        const string simple = "Elle sourit.";
        const string simpleReply = "@fr\n0 S|主干|Elle sourit\n1 N|主语|Elle\n@end";
        provider.Response = new(simple, SentenceAnalysisService.TaskName, [(Task.CompletedTask, simpleReply)]);
        Named<TextBox>(studio, "SourceEditor").Text = simple;
        Click(Named<Button>(studio, "AnalyzeButton"));
        await Until(() => provider.Requests == requestCount + 2 && Named<Button>(studio, "StopButton").Visibility == Visibility.Collapsed,
            "The sentence with a standalone subject did not finish.");
        Require(BlockIds(blocks).SetEquals(["1"]) && BlockText(blocks, "1") == simple,
            "A sentence reduced to its main card should stay visible with its entire original text.");
        await VerifyLegacyOdeursSpines(view, blocks, original);
    }

    private static async Task VerifyLegacyOdeursSpines(SentenceStudioView view, ListBox blocks, RichTextBox original)
    {
        var source = File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", "Proust-odeurs.txt")).Trim();
        var relative = source.IndexOf("qui –", StringComparison.Ordinal);
        var interruption = source.IndexOf('–', relative);
        var verb = source.IndexOf("nous enchantent", interruption, StringComparison.Ordinal);
        var wholeSpan = new TextSpan(0, source.Length);
        SyntaxNode[] nodes =
        [
            new("root", wholeSpan, SyntaxNodeType.Sentence),
            new("wrapper", wholeSpan, SyntaxNodeType.MainClause) { ParentId = "root" },
            new("relative", new(relative, source.Length - relative), SyntaxNodeType.SubordinateClause) { ParentId = "wrapper" },
            new("aside", new(interruption, verb - interruption), SyntaxNodeType.Parenthetical) { ParentId = "relative" },
            new("predicate", new(verb, source.Length - verb), SyntaxNodeType.Predicate) { ParentId = "relative" }
        ];
        var old = SentenceAnalysisValidator.Validate(new SentenceAnalysis(source) { Language = "fr", Nodes = nodes });
        Require(old.Issues.Count == 0, "The overlapping source spans in the Proust regression are invalid.");
        view.ShowAnalysis(old.Analysis);
        SetAllBranches(view, expanded: true);
        Require(BlockText(blocks, "root") == "C’étaient de ces chambres de province …" &&
            BlockText(blocks, "wrapper").Length < 80 && BlockText(blocks, "relative") == "qui … nous enchantent des mille odeurs …",
            "A legacy wrapping clause repeated the long quote or lost its verb after the insertion.");
        SelectBlock(blocks, "relative");
        Require(HighlightedText(original) == source[relative..], "A concise legacy excerpt shortened its original highlight.");

        const string head = "qui … nous enchantent des mille odeurs";
        var updated = old.Analysis with { Nodes = old.Analysis.Nodes.Select(node =>
            node.Id == "relative" ? node with { Head = head } : node).ToArray() };
        view.ShowAnalysis(updated, preserveState: true);
        Require(BlockText(blocks, "relative") == head, "A same-span update retained the obsolete card body.");
        Click(Named<Button>(view, "TreeTab"));
        await Pump();
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        Require(OriginalGraphText(graph, "relative") == head && SvgTexts(await ExportSvg(view)).Contains(head),
            "The graph or vector export used a different spine from the semantic card.");
        SetAllBranches(view, expanded: false);
        Require(GraphText(graph, "root").Text == source, "Collapsing the graph lost its complete source.");
        Click(Named<Button>(view, "BlocksTab"));
    }

    private static async Task VerifyHistory(object manager, object settings, object newSessions, string profile,
        string source, FakeProvider provider)
    {
        var path = Directory.EnumerateFiles(HistoryFolder(profile), "*.jsonl").Single();
        var lines = File.ReadAllLines(path);
        Require(lines.Length == 2 && JsonSerializer.Deserialize<string>(lines[0]) == source,
            "Reanalysis should update the same entry and keep the original source once.");
        using (var json = JsonDocument.Parse(lines[1]))
        {
            var root = json.RootElement;
            Require(root.TryGetProperty("nodes", out var stored) && stored.GetArrayLength() > 1 &&
                !stored[0].TryGetProperty("text", out _) && !root.TryGetProperty("originalText", out _) &&
                !root.TryGetProperty("tokens", out _) && !root.TryGetProperty("legacyText", out _),
                "History kept unnecessary response data or lost the saved structure.");
        }
        var secondSample = Sample("Proust-long");
        var secondAnalysis = LegacyAnalysisAdapter.Convert(SourceOf(secondSample), secondSample).Analysis;
        var historyType = typeof(App).Assembly.GetType("Lector.App.SentenceStudio.SentenceStudioHistory", true)!;
        var historyStore = Activator.CreateInstance(historyType, [profile])!;
        await (Task)historyType.GetMethod("SaveAsync", Hidden)!.Invoke(historyStore, [secondAnalysis, null])!;
        var otherPath = Directory.EnumerateFiles(HistoryFolder(profile), "*.jsonl").Single(file => file != path);

        using var release = (IDisposable)newSessions;
        var window = CreateWindow<MainWindow>(manager, settings, false, newSessions);
        window.Show();
        try
        {
            await Pump();
            Click(Named<Button>(window, "SentenceStudioButton"));
            await Pump();
            var studio = (SentenceStudioWorkspace)Named<ContentControl>(window, "SentenceStudioHost").Content;
            var view = Named<SentenceStudioView>(studio, "AnalysisView");
            var blocks = Named<ListBox>(view, "BlocksList");
            var historyButton = Named<Button>(studio, "HistoryButton");
            var popup = Named<Popup>(studio, "HistoryPopup");
            var rows = Named<ItemsControl>(studio, "HistoryEntries");
            Require(blocks.Items.Count == 0 && !popup.IsOpen && rows.Items.Count == 0, "A fresh session eagerly opened its history.");
            Click(historyButton);
            await Until(() => popup.IsOpen && rows.Items.Count == 2,
                "Opening the history list did not show saved previews.");
            var panel = (DockPanel)((Border)popup.Child).Child;
            Require(panel.Children.OfType<TextBlock>().All(text => text.Text != "历史"),
                "The history popup still displays a redundant heading.");
            Require(blocks.Items.Count == 0, "Listing history rendered a structure before a record was selected.");
            var otherEntry = rows.Items.Cast<object>().Single(item => Equals(item.GetType().GetProperty("Path")!.GetValue(item), otherPath));
            await Until(() => rows.ItemContainerGenerator.ContainerFromItem(otherEntry) is not null,
                "The history record controls were not realized.");
            var row = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(otherEntry)!;
            var delete = DescendantButton(row, "DeleteHistoryButton");
            var open = DescendantButton(row, "OpenHistoryButton");
            Require(delete.TranslatePoint(new Point(), open).X < 0 && AutomationProperties.GetName(delete).Length > 0,
                "The history delete action is not the labeled leftmost control.");
            Click(delete);
            await Until(() => rows.Items.Count == 1 && !File.Exists(otherPath), "Deleting a history row did not remove its record.");
            Require(File.Exists(path) && popup.IsOpen && blocks.Items.Count == 0,
                "Deleting one history row removed another record, opened it, or dismissed the panel.");

            var remaining = rows.Items[0]!;
            await Until(() => rows.ItemContainerGenerator.ContainerFromItem(remaining) is not null,
                "The remaining history record controls were not realized.");
            Click(DescendantButton((DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(remaining)!, "OpenHistoryButton"));
            await Until(() => !popup.IsOpen && blocks.Items.Count > 0, "Selecting a history record did not render its saved analysis.");
            var original = Named<RichTextBox>(view, "OriginalText");
            Require(new TextRange(original.Document.ContentStart, original.Document.ContentEnd).Text.TrimEnd('\r', '\n') == source &&
                provider.Requests == 2, "Restoring history changed the source or called GPT again.");
        }
        finally { window.Close(); }
    }

    private static Button DescendantButton(DependencyObject parent, string name)
    {
        return Find(parent) ?? throw new InvalidOperationException($"Missing {name}");

        Button? Find(DependencyObject current)
        {
            if (current is Button { Name: var currentName } button && currentName == name)
                return button;

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++)
                if (Find(VisualTreeHelper.GetChild(current, i)) is { } found)
                    return found;
            return null;
        }
    }

    private static Task<BitmapSource> ExportPng(SentenceStudioView view) => ExportTemporaryImage<BitmapSource>(view, ".png", stream =>
        new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.Single());

    private static Task<XElement> ExportSvg(SentenceStudioView view) => ExportTemporaryImage(view, ".svg", stream =>
        XDocument.Load(stream).Root ?? throw new InvalidDataException("The export has no SVG root."));

    private static async Task<T> ExportTemporaryImage<T>(SentenceStudioView view, string extension, Func<Stream, T> read)
    {
        Require(Named<Button>(view, "ExportImageButton").IsEnabled, "Image export was not enabled for an analysis.");
        var path = Path.Combine(Path.GetTempPath(), $"LECTOR-export-{Guid.NewGuid():N}{extension}");
        try
        {
            File.WriteAllText(path, "previous image");
            await (Task)view.GetType().GetMethod("ExportImageAsync", Hidden)!.Invoke(view, [path])!;
            using var stream = File.OpenRead(path);
            return read(stream);
        }
        finally { File.Delete(path); }
    }

    private static async Task VerifyGraphExport(SentenceStudioView view, object graph, IReadOnlyList<SyntaxNode> visible,
        string? foldedSource = null)
    {
        Require(GraphElements(graph).Keys.Cast<string>().ToHashSet(StringComparer.Ordinal).SetEquals(visible.Select(node => node.Id)),
            "The tree fixture did not reach the expected expansion state before exporting.");
        var svg = await ExportSvg(view);
        VerifySvgCards(svg, visible.Count);
        var edges = svg.Descendants(svg.Name.Namespace + "path").ToArray();
        Require(edges.Length == visible.Count(node => node.ParentId is not null),
            "The SVG did not retain exactly the visible tree connections as vectors.");
        foreach (var edge in edges)
        {
            var curve = (string?)edge.Attribute("d") ?? "";
            var coordinates = curve.Split(['M', 'C', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(SvgNumber).ToArray();
            Require(curve.Contains('C') && coordinates.Length == 8 && coordinates[6] > coordinates[0],
                "An exported connection lost its horizontal cubic shape.");
        }

        var texts = SvgTexts(svg);
        Require(foldedSource is null ? texts.Contains("la") && texts.Contains("Toute la journée") : texts.Contains(foldedSource),
            "The SVG did not preserve the visible French excerpts as selectable text.");
    }

    private static async Task VerifyEmfExport(SentenceStudioView view, IReadOnlyList<SyntaxNode> visible, bool tree)
    {
        var emf = await ExportTemporaryImage(view, ".emf", ReadBytes);
        // MS-EMF defines the EMR_HEADER signature and the little-endian record layout.
        Require(emf.Length >= 88 && ReadEmfField(emf, 0) == 1 && ReadEmfField(emf, 40) == 0x464D4520 &&
            ReadEmfField(emf, 48) == emf.Length && ReadEmfField(emf, 32) > ReadEmfField(emf, 24) &&
            ReadEmfField(emf, 36) > ReadEmfField(emf, 28), "The exported EMF has an invalid header or frame.");

        var cards = 0;
        var curves = 0;
        var transparent = false;
        var containsFrenchText = false;
        var endOfFile = false;
        for (var offset = 0; offset < emf.Length;)
        {
            Require(emf.Length - offset >= 8, "An EMF record was truncated.");
            var type = ReadEmfField(emf, offset);
            var size = ReadEmfField(emf, offset + 4);
            Require(size >= 8 && size % 4 == 0 && size <= emf.Length - offset, "An EMF record length was invalid.");
            Require(type is not (>= 76 and <= 81 or 93 or 94 or 114 or 116), "The EMF includes a raster record.");
            switch (type)
            {
                case 2 or 5 or 85 or 88: // Beziers and 16-bit Beziers.
                    curves++;
                    break;
                case 14: // EMR_EOF
                    endOfFile = offset + size == emf.Length;
                    break;
                case 18: // EMR_SETBKMODE, TRANSPARENT = 1
                    transparent |= size >= 12 && ReadEmfField(emf, offset + 8) == 1;
                    break;
                case 44: // EMR_ROUNDRECT
                    cards++;
                    break;
                case 84: // EMR_EXTTEXTOUTW
                    Require(size >= 76, "The EMF text record was truncated.");
                    var length = ReadEmfField(emf, offset + 44);
                    var stringOffset = ReadEmfField(emf, offset + 48);
                    var flags = ReadEmfField(emf, offset + 52);
                    Require(length >= 0 && (length == 0 || (stringOffset >= 76 && stringOffset <= size &&
                        length <= (size - stringOffset) / 2)) && (flags & 0x10) == 0,
                        "The EMF text is invalid or consists of glyph indices instead of Unicode.");
                    if (length > 0)
                        containsFrenchText |= Encoding.Unicode.GetString(emf, offset + stringOffset, length * 2)
                            .Contains("Toute la journée", StringComparison.Ordinal);
                    break;
            }
            offset += size;
        }

        var expectedCurves = tree ? visible.Count(node => node.ParentId is not null) : 0;
        Require(endOfFile && transparent && cards == visible.Count && curves == expectedCurves && containsFrenchText,
            "The EMF did not match the visible analysis, transparent background, and Unicode text.");
    }

    private static int ReadEmfField(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));

    private static async Task VerifyPdfExport(SentenceStudioView view)
    {
        var pdfType = typeof(SentenceStudioView).Assembly.GetType("Lector.App.SentenceStudio.SentenceStudioPdf", throwOnError: true)!;
        if (pdfType.GetMethod("IsAvailable", Static)!.Invoke(null, null) is not true)
        {
            Console.WriteLine("PDF probe skipped: no supported local PDF renderer.");
            return;
        }

        var document = Encoding.Latin1.GetString(await ExportTemporaryImage(view, ".pdf", ReadBytes));
        Require(document.StartsWith("%PDF-", StringComparison.Ordinal) && document.Contains("/Type /Font", StringComparison.Ordinal) &&
            document.Contains("/ToUnicode", StringComparison.Ordinal) && !document.Contains("/Subtype /Image", StringComparison.Ordinal),
            "The PDF lost embedded font mappings or contained a raster image.");
        Console.WriteLine("PDF probe passed: the local renderer exported embedded text mappings and no raster images.");
    }

    private static byte[] ReadBytes(Stream stream)
    {
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private static Rect[] VerifySvgCards(XElement svg, int numberOfNodes)
    {
        XNamespace ns = "http://www.w3.org/2000/svg";
        Require(svg.Name == ns + "svg" && !svg.Descendants(ns + "image").Any() && !svg.Descendants(ns + "foreignObject").Any(),
            "The export is not a standalone vector SVG.");

        var cards = svg.Descendants(ns + "rect").ToArray();
        Require(cards.Length == numberOfNodes, "The SVG contains a page background or does not include every node card.");
        foreach (var card in cards)
        {
            var text = card.Parent!.Elements(ns + "text").ToArray();
            Require((string?)card.Attribute("fill") == "#F8FAFC" && card.AncestorsAndSelf().All(element =>
                    (string?)element.Attribute("fill-opacity") is null or "1" && (string?)element.Attribute("opacity") is null or "1") &&
                text.Length > 0 && text.All(line => (string?)line.Attribute("fill") is "#334155" or "#0F172A"),
                "SVG node cards must have an opaque light fill behind their dark selectable text.");
        }

        var extent = Rect.Empty;
        var rectangles = cards.Select(card => new Rect(Coordinate(card, "x"), Coordinate(card, "y"),
            Coordinate(card, "width"), Coordinate(card, "height"))).ToArray();
        foreach (var rectangle in rectangles)
            extent.Union(rectangle);
        var coordinatesInViewBox = ((string?)svg.Attribute("viewBox") ?? "")
            .Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(SvgNumber).ToArray();
        Require(coordinatesInViewBox.Length == 4, "The SVG does not define a viewBox.");
        var viewBox = new Rect(coordinatesInViewBox[0], coordinatesInViewBox[1], coordinatesInViewBox[2], coordinatesInViewBox[3]);
        var margins = new[] { extent.Left - viewBox.Left, extent.Top - viewBox.Top,
            viewBox.Right - extent.Right, viewBox.Bottom - extent.Bottom };
        Require(margins.All(margin => margin is > 0 and <= 8), "The SVG was not cropped closely around the analysis.");
        return rectangles;

        static double Coordinate(XElement element, string name) => SvgNumber((string?)element.Attribute(name) ??
            throw new InvalidDataException($"The SVG card has no {name} attribute."));
    }

    private static double SvgNumber(string value) => double.Parse(value, CultureInfo.InvariantCulture);

    private static string[] SvgTexts(XElement svg) =>
        svg.Descendants(svg.Name.Namespace + "text").Select(element => string.Concat(
            element.Elements().Where(line => (string?)line.Attribute("fill") != "#397D68").Select(line => line.Value)).Trim()).ToArray();

    private static async Task VerifyBlocksExport(SentenceStudioView view, ListBox blocks)
    {
        var bitmap = await ExportPng(view);
        Require(bitmap.Height > blocks.ActualHeight && HasDetail(bitmap, new Rect(32, bitmap.Height * 0.8, bitmap.Width - 64, bitmap.Height * 0.18)),
            "The semantic blocks image omitted rows outside the scroll viewport.");

        var allCount = blocks.Items.Count;
        var fullSvg = await ExportSvg(view);
        var rectangles = VerifySvgCards(fullSvg, allCount);
        Require(rectangles.Select(rectangle => rectangle.Left).Distinct().Count() > 2 &&
            !fullSvg.Descendants(fullSvg.Name.Namespace + "path").Any() && SvgTexts(fullSvg).Contains("pendant l'averse"),
            "The fully expanded semantic SVG lost its indented row hierarchy or selectable original text.");
        Click(Named<Button>(view, "FocusButton"));
        await Pump();
        Require(blocks.Items.Count > 0 && blocks.Items.Count < allCount, "The semantic fixture did not narrow before exporting.");
        var svg = await ExportSvg(view);
        VerifySvgCards(svg, blocks.Items.Count);
        Require(view.ClearFocusMode(), "The semantic fixture could not leave focus after exporting.");
    }

    private static bool HasDetail(BitmapSource image, Rect rectangle)
    {
        var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var x = (int)(rectangle.X * bitmap.DpiX / 96);
        var y = (int)(rectangle.Y * bitmap.DpiY / 96);
        var width = Math.Min(bitmap.PixelWidth - x, (int)(rectangle.Width * bitmap.DpiX / 96));
        var height = Math.Min(bitmap.PixelHeight - y, (int)(rectangle.Height * bitmap.DpiY / 96));
        var pixels = new int[width * height];
        bitmap.CopyPixels(new Int32Rect(x, y, width, height), pixels, width * 4, 0);
        return pixels.Distinct().Take(12).Count() == 12;
    }

    private static T Named<T>(FrameworkElement owner, string name) where T : class =>
        owner.FindName(name) as T ?? throw new InvalidOperationException($"Missing {name}");

    private static bool HasSize(FrameworkElement element, Size size) =>
        Math.Abs(element.ActualWidth - size.Width) < 2 && Math.Abs(element.ActualHeight - size.Height) < 2;

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static void VerifyStructureTools(SentenceStudioView view)
    {
        foreach (var name in new[] { "BlocksTab", "TreeTab", "PreviousLevelButton", "NextLevelButton", "ToggleAllButton", "FocusButton",
            "FullStructureButton", "ExportImageButton" })
        {
            var button = Named<Button>(view, name);
            var hasIcon = button.Content is System.Windows.Shapes.Path ||
                button.Content is Panel icons && icons.Children.OfType<System.Windows.Shapes.Path>().Any();
            Require(hasIcon && button.ToolTip is string { Length: > 0 } && AutomationProperties.GetName(button).Length > 0,
                $"The {name} toolbar action lacks a visible symbol or accessible label.");
        }

        var blocksIcon = Named<Button>(view, "BlocksTab").Content as System.Windows.Shapes.Path;
        var treeIcon = Named<Button>(view, "TreeTab").Content as System.Windows.Shapes.Path;
        Require(blocksIcon?.Fill is not null && treeIcon?.Fill is not null &&
            blocksIcon.Data?.ToString() != treeIcon.Data?.ToString(),
            "The view-switching buttons lack distinct filled icons.");
        var expand = Named<System.Windows.Shapes.Path>(view, "ExpandAllIcon").Data.GetFlattenedPathGeometry().Figures[0];
        var fold = Named<System.Windows.Shapes.Path>(view, "CollapseAllIcon").Data.GetFlattenedPathGeometry().Figures[0];
        Require(((PolyLineSegment)expand.Segments[0]).Points[0].X > expand.StartPoint.X &&
                ((PolyLineSegment)fold.Segments[0]).Points[0].X < fold.StartPoint.X,
            "The expand-all and fold-all chevrons do not point right and left.");
    }

    private static void SetAllBranches(SentenceStudioView view, bool expanded)
    {
        if (!Named<Button>(view, expanded ? "NextLevelButton" : "PreviousLevelButton").IsEnabled)
            return;

        var toggle = Named<Button>(view, "ToggleAllButton");
        if (expanded)
            Click(toggle);
        else
        {
            if (Named<Button>(view, "NextLevelButton").IsEnabled)
                Click(toggle);
            Click(toggle);
        }
    }

    private static async Task VerifyOcrReview(MainWindow owner)
    {
        Require(owner.FindName("CapsulesTab") is null, "The retired collection is still in the navigation.");
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
        var recognized = new OcrDocument("original", "fr", [], "Windows OCR", TimeSpan.Zero);
        foreach (var newChat in new[] { false, true })
        {
            (bool NewChat, bool KeepImage, string Text)? result = null;
            var review = CreateWindow<ReviewWindow>(image, new CaptureSource("Reader", "Test"), false, recognized.Engine,
                (Func<CancellationToken, Task<OcrDocument>>)(_ => Task.FromResult(recognized)),
                (Func<bool, bool, string, Task<bool>>)((fresh, keep, text) =>
                {
                    result = (fresh, keep, text);
                    return Task.FromResult(true);
                }));
            await (Task)review.GetType().GetMethod("RecognizeAsync", Hidden)!.Invoke(review, null)!;
            var text = Named<TextBox>(review, "ExtractedInput");
            Require(text.Text == "original" && review.FindName("SaveButton") is null,
                "Reviewed OCR should be available without a collection save action.");
            _ = review.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                text.Text = "corrected";
                Named<CheckBox>(review, "KeepImage").IsChecked = newChat;
                var menu = Named<Button>(review, "AttachButton").ContextMenu!;
                ((MenuItem)menu.Items[newChat ? 1 : 0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (review.IsVisible) review.Close();
            }));
            var accepted = review.ShowDialog();
            Require(accepted == true && result == (newChat, newChat, "corrected"),
                $"OCR review destination {newChat}: accepted={accepted}, attachment={result}.");
        }
        Console.WriteLine("OCR review: corrected text, optional screenshot and both chat destinations passed.");
    }

    private static T CreateWindow<T>(params object[] args) where T : Window
    {
        var window = (T)Activator.CreateInstance(typeof(T), Hidden, null, args, CultureInfo.InvariantCulture)!;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Opacity = 0;
        return window;
    }

    private static void EscapeStudio(SentenceStudioWorkspace studio) => studio.GetType().GetMethod("Escape", Hidden)!.Invoke(studio, null);

    private static async Task VerifyFullPane(SentenceStudioWorkspace studio, SentenceStudioView view, FrameworkElement active)
    {
        var owner = Window.GetWindow(studio) ?? throw new InvalidOperationException("The Studio has no owner.");
        var ownerSize = new Size(owner.ActualWidth, owner.ActualHeight);
        var ownerState = owner.WindowState;
        var ownerStyle = owner.WindowStyle;
        var host = Named<ContentControl>(owner, "SentenceStudioHost");
        Click(Named<Button>(view, "FullStructureButton"));
        await Pump();
        var fullscreen = Window.GetWindow(view);
        Require(fullscreen is { IsVisible: true, WindowStyle: WindowStyle.None } && !ReferenceEquals(owner, fullscreen),
            "The analysis did not enter a borderless monitor window.");
        var handle = new WindowInteropHelper(fullscreen!).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var area = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        Require(GetMonitorInfo(monitor, ref area) && GetWindowRect(handle, out var bounds) &&
            Math.Abs(bounds.Left - area.Monitor.Left) < 2 && Math.Abs(bounds.Top - area.Monitor.Top) < 2 &&
            Math.Abs(bounds.Right - area.Monitor.Right) < 2 && Math.Abs(bounds.Bottom - area.Monitor.Bottom) < 2,
            "The fullscreen window did not match the full monitor bounds in screen pixels.");
        var pane = Named<Border>(view, "AnalysisPane");
        Require(active.IsVisible && !Named<Border>(view, "OriginalPane").IsVisible &&
            Math.Abs(pane.ActualWidth - Named<Grid>(view, "Panes").ActualWidth) < 3,
            "The current analysis pane did not fill the Studio.");
        EscapeStudio(studio);
        await Pump();
        Require(!fullscreen!.IsVisible && ReferenceEquals(Window.GetWindow(view), owner) &&
            ReferenceEquals(host.Content, studio) && owner.WindowState == ownerState && owner.WindowStyle == ownerStyle &&
            HasSize(owner, ownerSize) && Named<Border>(view, "OriginalPane").IsVisible && active.IsVisible,
            "Escape did not restore the previous window, its size and the side-by-side reading layout.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    private static async Task VerifyHorizontalWheel(Window window, object graph)
    {
        var viewport = (ScrollViewer)graph.GetType().GetField("viewport", Hidden)!.GetValue(graph)!;
        var zoom = (Button)graph.GetType().GetField("zoomIn", Hidden)!.GetValue(graph)!;
        for (var i = 0; i < 7 && viewport.ScrollableWidth < 60; i++)
        {
            Click(zoom);
            await Pump();
        }
        Require(viewport.ScrollableWidth >= 60, "The test graph has no horizontal overflow.");
        viewport.ScrollToHorizontalOffset(0);
        await Pump();
        var y = viewport.VerticalOffset;
        SendHorizontalWheel(+60);
        SendHorizontalWheel(+60);
        await Until(() => Math.Abs(viewport.HorizontalOffset - 48) < 2, "The two half-notch gestures did not smoothly scroll the graph right.");
        SendHorizontalWheel(-120);
        await Until(() => viewport.HorizontalOffset < 1, "The gesture did not scroll back left.");
        Require(Math.Abs(viewport.VerticalOffset - y) < 1, "A horizontal gesture moved the vertical axis.");

        void SendHorizontalWheel(short delta)
        {
            var position = viewport.PointToScreen(new Point(15, 15));
            var coordinates = unchecked((ushort)(short)position.X) | unchecked((ushort)(short)position.Y) << 16;
            SendMessage(new WindowInteropHelper(window).Handle, 0x020E, (nint)(delta << 16), (nint)coordinates);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private static async Task VerifyNestedExcerpts(SentenceStudioView view, ListBox blocks, RichTextBox original)
    {
        var relative = """
            où dès la première seconde
            j’avais été intoxiqué moralement par l’odeur inconnue du vétiver, convaincu de
            l’hostilité des rideaux violets et de l’insolente indifférence de la pendule qui jacassait
            tout haut comme si je n’eusse pas été là
            """.ReplaceLineEndings("\r\n");
        const string introduction = "parfois au\r\ncontraire celle, petite et si élevée de plafond, ";
        const string ending = ", et où ma pensée avait souffert bien de dures nuits";
        var source = introduction + relative + ending;
        var nestedOffset = source.IndexOf("qui jacassait", StringComparison.Ordinal);
        var group = new SyntaxNode("room", new TextSpan(0, source.Length), SyntaxNodeType.Apposition);
        var clause = new SyntaxNode("relative", new TextSpan(introduction.Length, relative.Length), SyntaxNodeType.SubordinateClause)
            { ParentId = group.Id };
        var nested = new SyntaxNode("clock", new TextSpan(nestedOffset, introduction.Length + relative.Length - nestedOffset),
            SyntaxNodeType.SubordinateClause) { ParentId = clause.Id };
        var checkedAnalysis = SentenceAnalysisValidator.Validate(new SentenceAnalysis(source)
            { Language = "fr", Nodes = [group, clause, nested] });
        Require(checkedAnalysis.Issues.Count == 0, "The nested French fixture has invalid source ranges.");

        view.ShowAnalysis(checkedAnalysis.Analysis);
        SetAllBranches(view, expanded: true);
        var roomText = BlockText(blocks, group.Id);
        var clauseText = BlockText(blocks, clause.Id);
        var nestedText = BlockText(blocks, nested.Id);
        Require(roomText.StartsWith("parfois au contraire celle", StringComparison.Ordinal) &&
            roomText.Contains("où …", StringComparison.Ordinal) && roomText.EndsWith(ending, StringComparison.Ordinal) &&
            !roomText.Contains("intoxiqué", StringComparison.Ordinal), "The parent preview duplicated or lost the nested clause.");
        Require(clauseText.Contains("intoxiqué moralement", StringComparison.Ordinal) &&
            clauseText.EndsWith("qui …", StringComparison.Ordinal) && !clauseText.Contains("tout haut", StringComparison.Ordinal) &&
            nestedText.Contains("tout haut", StringComparison.Ordinal), "A grandchild did not keep its detail at its own level.");

        SelectBlock(blocks, clause.Id);
        Require(original.Selection.Text.ReplaceLineEndings("\r\n") == relative,
            "Condensing a preview changed its full original selection.");
        Require(HighlightedText(original).ReplaceLineEndings("\r\n") == relative,
            "The multiline clause did not paint the entire source span.");
        var offset = (int)view.GetType().GetMethod("OffsetAt", Hidden)!.Invoke(view, [original.Selection.Start])!;
        Require(offset == introduction.Length, "The multiline clause highlight starts at the wrong source offset.");
        Click(Named<Button>(view, "TreeTab"));
        await Pump();
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        var graphRoom = GraphNodeButton(graph, group.Id);
        var graphText = OriginalGraphText(graph, group.Id);
        Require(graphText == roomText, "The syntax tree did not reuse the compact parent excerpt.");
        Click(graphRoom);
        Require(HighlightedText(original).ReplaceLineEndings("\r\n") == source,
            "The condensed parent tree node did not highlight its full source span.");

        Click(Named<Button>(view, "BlocksTab"));
        var toggleAll = Named<Button>(view, "ToggleAllButton");
        var expandedLabel = AutomationProperties.GetName(toggleAll);
        Click(toggleAll);
        Require(blocks.Items.Count == 1 && expandedLabel != AutomationProperties.GetName(toggleAll) &&
            Named<System.Windows.Shapes.Path>(view, "ExpandAllIcon").IsVisible &&
            !Named<System.Windows.Shapes.Path>(view, "CollapseAllIcon").IsVisible,
            "The common expansion button did not collapse the tree or change its label.");
        Require(BlockText(blocks, group.Id) == source,
            "A collapsed semantic block did not restore the entire original text.");
        var foldedSvg = await ExportSvg(view);
        VerifySvgCards(foldedSvg, 1);
        Require(SvgTexts(foldedSvg).Contains(source.ReplaceLineEndings(" ")),
            "The folded semantic SVG did not retain the complete visible parent or included hidden cards.");
        Click(Named<Button>(view, "TreeTab"));
        await Pump();
        Require(GraphText(graph, group.Id).Text == source,
            "A collapsed tree node did not restore the entire original text.");
        Click(Named<Button>(view, "BlocksTab"));
        view.GetType().GetMethod("ToggleBranch_Click", Hidden)!.Invoke(view,
            [new Button { DataContext = Block(blocks, group.Id) }, new RoutedEventArgs(ButtonBase.ClickEvent)]);
        Require(blocks.Items.Count == 2 && BlockText(blocks, group.Id) == roomText &&
            BlockText(blocks, clause.Id) == relative,
            "Progressive expansion did not condense only the newly revealed branch.");
        Click(Named<Button>(view, "TreeTab"));
        await Pump();
        DoubleClickGraph(graph, clause.Id);
        Click(Named<Button>(view, "BlocksTab"));
        Require(blocks.Items.Count == 3 && BlockText(blocks, clause.Id) == clauseText &&
            BlockText(blocks, nested.Id) == nestedText && !Named<TextBlock>(view, "FocusCaption").IsVisible,
            "Double-clicking a tree node did not expand it by one level.");
        await DoubleClickBlock(view, blocks, clause.Id);
        Require(blocks.Items.Count == 2 && BlockText(blocks, clause.Id) == relative &&
            !Named<TextBlock>(view, "FocusCaption").IsVisible,
            "Double-clicking a semantic block did not collapse its children.");
        Click(toggleAll);
        Require(blocks.Items.Count == 3, "The common expansion button did not expand all levels again.");

        const string phrase = "Alors, c’était à la fois « la chambre <ancienne> » & son reflet. ";
        var longSource = string.Concat(Enumerable.Repeat(phrase, 8)) + "Voici le dernier détail.";
        var longLeaf = new SyntaxNode("long-leaf", new TextSpan(0, longSource.Length), SyntaxNodeType.MainClause);
        var validated = SentenceAnalysisValidator.Validate(new SentenceAnalysis(longSource) { Language = "fr", Nodes = [longLeaf] });
        Require(validated.Issues.Count == 0, "The long SVG fixture has invalid source ranges.");
        view.ShowAnalysis(validated.Analysis);
        Require(BlockText(blocks, longLeaf.Id) == longSource, "A long semantic block lost its final lines.");
        var blocksSvg = await ExportSvg(view);
        Require(SvgTexts(blocksSvg).Contains(longSource), "The semantic SVG truncated or altered a long selectable excerpt.");
        Click(Named<Button>(view, "TreeTab"));
        await Pump();
        var longGraphText = GraphText(graph, longLeaf.Id);
        Require(longGraphText.Text == longSource && longGraphText.TextTrimming == TextTrimming.None &&
            longGraphText.ActualHeight > longGraphText.FontSize * 5, "A long tree node clipped its wrapped text.");
        var treeSvg = await ExportSvg(view);
        Require(SvgTexts(treeSvg).Contains(longSource), "The tree SVG truncated or altered a long selectable excerpt.");
        Click(Named<Button>(view, "BlocksTab"));
    }

    private static async Task VerifyLevelNavigation(SentenceStudioView view, ListBox blocks)
    {
        const string source = "Alpha a1 a2 a3. Beta b1 b2 b3. Gamma.";
        SyntaxNode[] nodes =
        [
            Node("root", source),
            Node("left", "Alpha a1 a2 a3.", "root"),
            Node("left-2", "a1 a2 a3", "left"),
            Node("left-3", "a2 a3", "left-2"),
            Node("left-4", "a3", "left-3"),
            Node("right", "Beta b1 b2 b3.", "root"),
            Node("right-2", "b1 b2 b3", "right"),
            Node("right-3", "b2 b3", "right-2"),
            Node("right-4", "b3", "right-3"),
            Node("short", "Gamma.", "root")
        ];
        var analysis = SentenceAnalysisValidator.Validate(new SentenceAnalysis(source) { Language = "en", Nodes = nodes });
        Require(analysis.Issues.Count == 0, "The navigation fixture has invalid source ranges.");
        view.ShowAnalysis(analysis.Analysis);
        SetAllBranches(view, expanded: false);
        var previous = Named<Button>(view, "PreviousLevelButton");
        var next = Named<Button>(view, "NextLevelButton");
        Require(!previous.IsEnabled && next.IsEnabled && BlockIds(blocks).SetEquals(["root"]),
            "The level buttons did not reflect the first available structural level.");
        Click(previous);
        Require(BlockIds(blocks).SetEquals(["root"]), "Moving back from the first level changed the result.");

        string[] first = ["root", "left", "right", "short"];
        string[] second = [.. first, "left-2", "right-2"];
        string[] mixed = [.. second, "left-3"];
        string[] third = [.. mixed, "right-3"];
        Click(next);
        Require(BlockIds(blocks).SetEquals(first), "Moving forward did not reveal exactly one complete level.");
        Click(next);
        Require(BlockIds(blocks).SetEquals(second), "Moving forward did not skip the short completed branch.");
        await DoubleClickBlock(view, blocks, "left-2");
        Require(BlockIds(blocks).SetEquals(mixed), "A semantic double-click opened more than the immediate next level.");
        Click(previous);
        Require(BlockIds(blocks).SetEquals(second), "Moving back from mixed depths did not stop at the shallowest open level.");
        Require(StudioLevelShortcut(view, Key.Left, ModifierKeys.Control) && BlockIds(blocks).SetEquals(first),
            "Ctrl+Left did not collapse by one after alignment.");
        Require(!StudioLevelShortcut(view, Key.Right, ModifierKeys.None) && BlockIds(blocks).SetEquals(first),
            "An unmodified arrow unexpectedly changed the structure.");
        Require(StudioLevelShortcut(view, Key.Right, ModifierKeys.Control) && BlockIds(blocks).SetEquals(second),
            "Ctrl+Right did not restore the next level.");

        var treeTab = Named<Button>(view, "TreeTab");
        var blocksTab = Named<Button>(view, "BlocksTab");
        Click(treeTab);
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        await ExpectGraph(second);
        DoubleClickGraph(graph, "left-2");
        await ExpectGraph(mixed);
        Click(blocksTab);
        Require(BlockIds(blocks).SetEquals(mixed), "A tree double-click did not update the same levels in semantic blocks.");
        Click(treeTab);
        Require(StudioLevelShortcut(view, Key.Right, ModifierKeys.Control), "Ctrl+Right did not handle a mixed graph.");
        await ExpectGraph(third);
        Require(next.IsEnabled, "The first forward step skipped the deepest currently open layer.");
        Click(next);
        var all = nodes.Select(node => node.Id).ToArray();
        await ExpectGraph(all);
        Require(!next.IsEnabled, "The forward level button was still enabled after the deepest branch.");
        Click(next);
        await ExpectGraph(all);
        Click(blocksTab);
        Require(BlockIds(blocks).SetEquals(all), "The arrow and shortcut did not share the same level state across views.");
        Click(previous);
        Require(BlockIds(blocks).SetEquals(third),
            "Moving back with fully expanded branches was affected by a completed shallow branch.");

        SyntaxNode Node(string id, string text, string? parent = null) =>
            new(id, new TextSpan(source.IndexOf(text, StringComparison.Ordinal), text.Length),
                parent is null ? SyntaxNodeType.Sentence : SyntaxNodeType.SubordinateClause) { ParentId = parent, Label = id };

        Task ExpectGraph(IReadOnlyCollection<string> expected) =>
            Until(() => GraphElements(graph).Keys.Cast<string>().ToHashSet(StringComparer.Ordinal).SetEquals(expected),
                "The tree did not display the expected structural generation.");
    }

    private static bool StudioLevelShortcut(SentenceStudioView view, Key key, ModifierKeys modifiers) =>
        (bool)view.GetType().GetMethod("TryMoveLevelShortcut", Hidden)!.Invoke(view, [key, modifiers])!;

    private static async Task DoubleClickBlock(SentenceStudioView view, ListBox blocks, string id)
    {
        var row = Block(blocks, id);
        blocks.ScrollIntoView(row);
        await Pump();
        var container = (ListBoxItem)blocks.ItemContainerGenerator.ContainerFromItem(row)!;
        view.GetType().GetMethod("Block_DoubleClick", Hidden)!.Invoke(view,
            [blocks, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent, Source = container }]);
    }

    private static void DoubleClickGraph(object graph, string id) => GraphNodeButton(graph, id)
        .RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });

    private static async Task VerifyProustRooms(SentenceStudioWorkspace studio, SentenceStudioView view, ListBox blocks, RichTextBox original)
    {
        var json = Sample("Proust-rooms");
        var source = SourceOf(json);
        var validation = LegacyAnalysisAdapter.Convert(source, json);
        var nodes = validation.Analysis.Nodes;
        Require(validation.Issues.Count == 0 && nodes.Count >= 55 && nodes.Max(node => node.Depth) >= 5,
            "The complete Proust example did not preserve a deep validated structure.");
        var lookup = nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Require(lookup["room-series"].ChildIds.SequenceEqual(new[] { "winter", "summer", "louis-xvi", "other-room" }) &&
            lookup["pendule-relative"].ChildIds.Contains("comme-si") && lookup["mirror-clause"].ChildIds.Contains("mirror-blocking") &&
            lookup["mirror-location"].ChildIds.Contains("mirror-relative") &&
            new[] { "thought-striving", "while-in-bed", "until-habit" }.All(lookup["thought-clause"].ChildIds.Contains),
            "The example flattened one of the nested rooms, relative clauses, or insertions.");

        string[] actions = ["habit-curtains", "habit-clock", "habit-mirror", "habit-smell", "habit-ceiling"];
        Require(lookup["until-habit"].ChildIds.SequenceEqual(actions) && actions.All(id => lookup[id].NodeType == SyntaxNodeType.CoordinateClause) &&
            lookup["habit-smell"].ChildIds.Contains("habit-chase"), "The shared auxiliary did not preserve five distinct sibling actions.");

        LoadFixture(studio, "Proust-rooms");
        Click(Named<Button>(view, "BlocksTab"));
        SetAllBranches(view, expanded: true);
        await Pump();
        var synopsis = BlockText(blocks, "until-habit");
        Require(synopsis.StartsWith("jusqu’à ce que l’habitude eût", StringComparison.Ordinal) &&
            synopsis.Count(character => character == '…') == 1 && actions.All(id => BlockText(blocks, id).Length > 0),
            "The parent synopsis did not retain the auxiliary while leaving the detail in the five actions.");

        Click(Named<Button>(view, "TreeTab"));
        var graph = Named<ContentControl>(view, "GraphHost").Content;
        var elements = GraphElements(graph);
        await Until(() => elements.Contains("habit-ceiling"), "The tree omitted a deep coordinated action.");
        Click(GraphNodeButton(graph, "habit-ceiling"));
        Require(original.Selection.Text == lookup["habit-ceiling"].Text && HighlightedText(original) == original.Selection.Text,
            "A deep tree node did not highlight its exact original French span.");
        var svg = await ExportSvg(view);
        VerifySvgCards(svg, nodes.Count);
        var exported = SvgTexts(svg);
        Require(exported.Any(text => text.StartsWith("comme si je n’eusse pas été là", StringComparison.Ordinal)) &&
            exported.Any(text => text.StartsWith("fait taire la pendule", StringComparison.Ordinal)) &&
            exported.Any(text => text.Contains("diminué la hauteur apparente du plafond", StringComparison.Ordinal)),
            "The exported Proust tree flattened the newly detailed clauses or actions.");
    }

    private static string HighlightedText(RichTextBox original) => string.Concat(original.Document.Blocks.OfType<Paragraph>()
        .SelectMany(paragraph => paragraph.Inlines.OfType<Run>()).Where(run => run.Background is not null).Select(run => run.Text));

    private static async Task VerifyOriginalDrag(SentenceStudioView view, RichTextBox original, string source)
    {
        var document = original.Document;
        var type = view.GetType();
        var begin = type.GetMethod("BeginOriginalMouseSelection", Hidden)!;
        var commit = type.GetMethod("SelectOriginalAt", Hidden)!;
        var pointer = type.GetMethod("PointerAt", Hidden)!;
        TextPointer At(int offset) => (TextPointer)pointer.Invoke(view, [offset])!;
        var start = source.IndexOf("journée", StringComparison.Ordinal);
        Require(original.SelectionOpacity == 0, "A persistent link still paints the native selection layer.");

        begin.Invoke(view, [At(start), false]);
        original.Selection.Select(At(start), At(start + "journée".Length));
        Require(HighlightedText(original).Length == 0 && original.Selection.Text == "journée" && original.SelectionOpacity > 0,
            "Dragging a new range left the previous green mark under the pointer selection.");

        commit.Invoke(view, [null]);
        Require(ReferenceEquals(document, original.Document) && original.Selection.Text == "journée" &&
                HighlightedText(original) == "journée" && original.SelectionOpacity == 0,
            "Releasing the drag left an old mark or a second native highlight.");

        begin.Invoke(view, [At(start + 1), false]);
        Require(original.Selection.IsEmpty && HighlightedText(original).Length == 0,
            "Dragging from the highlighted text would start a native text drag instead of a new selection.");
        var lost = type.GetMethod("Original_LostMouseCapture", Hidden)!;
        lost.Invoke(view, [original, new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)]);
        await Pump();
        Require(HighlightedText(original) == "journée" && original.Selection.Text == "journée" && original.SelectionOpacity == 0,
            "Interrupting a drag did not restore the last committed highlight.");
    }

    private static Button GraphNodeButton(object graph, string id)
    {
        var item = GraphElements(graph)[id]!;
        return (Button)item.GetType().GetField("Item1")!.GetValue(item)!;
    }

    private static System.Collections.IDictionary GraphElements(object graph) =>
        (System.Collections.IDictionary)graph.GetType().GetField("elements", Hidden)!.GetValue(graph)!;

    private static TextBlock GraphText(object graph, string id) =>
        ((StackPanel)GraphNodeButton(graph, id).Content).Children.OfType<TextBlock>().Last();

    private static string OriginalGraphText(object graph, string id) => string.Concat(GraphText(graph, id)
        .Inlines.OfType<Run>().Where(run => !System.Text.RegularExpressions.Regex.IsMatch(run.Text, @"^ \[\d+\] $"))
        .Select(run => run.Text));

    private static void VerifyTreeDirection(object graph)
    {
        var layout = graph.GetType().GetField("layout", Hidden)!.GetValue(graph)!;
        var nodes = ((System.Collections.IEnumerable)Read(layout, "Nodes")).Cast<object>().ToArray();
        var parent = (Rect)Read(nodes.Single(item => (string)Read(Read(item, "Node"), "Id") == "main"), "Bounds");
        var child = (Rect)Read(nodes.Single(item => (string)Read(Read(item, "Node"), "Id") == "object"), "Bounds");
        var edge = ((System.Collections.IEnumerable)Read(layout, "Edges")).Cast<object>()
            .Single(item => (string)Read(item, "From") == "main" && (string)Read(item, "To") == "object");
        var start = (Point)Read(edge, "Start");
        var end = (Point)Read(edge, "End");
        Require(child.Left > parent.Right && start.X == parent.Right && end.X == child.Left,
            "The tree did not use horizontal node placement and edge ports.");

        static object Read(object value, string property) => value.GetType().GetProperty(property)!.GetValue(value)!;
    }

    private static object Block(ListBox blocks, string id) => blocks.Items.Cast<object>().First(item =>
        (string?)item.GetType().GetProperty("Id")!.GetValue(item) == id);

    private static HashSet<string> BlockIds(ListBox blocks) => blocks.Items.Cast<object>()
        .Select(item => (string)item.GetType().GetProperty("Id")!.GetValue(item)!).ToHashSet(StringComparer.Ordinal);

    private static string BlockText(ListBox blocks, string id)
    {
        var item = Block(blocks, id);
        return (string)item.GetType().GetProperty("Text")!.GetValue(item)!;
    }

    private static void SelectBlock(ListBox blocks, string id) => blocks.SelectedItem = Block(blocks, id);

    private static void LoadFixture(SentenceStudioWorkspace studio, string file)
    {
        var json = Sample(file);
        var source = SourceOf(json);
        var analysis = LegacyAnalysisAdapter.Convert(source, json).Analysis;
        Named<TextBox>(studio, "SourceEditor").Text = source;
        studio.GetType().GetMethod("SetSourceEditorVisible", Hidden)!.Invoke(studio, [false]);
        studio.GetType().GetMethod("ApplyAnalysis", Hidden)!.Invoke(studio, [analysis, true]);
    }

    private static Task Pump() => Task.Delay(160);

    private static async Task Until(Func<bool> condition, string message)
    {
        for (var attempt = 0; attempt < 60 && !condition(); attempt++)
            await Task.Delay(40);
        Require(condition(), message);
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "LECTOR.sln")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate LECTOR.sln.");
    }

    private static string Sample(string file) => File.ReadAllText(Path.Combine(root, "tests", "Fixtures", "SentenceStudio", file + ".json"));

    private static string SourceOf(string sample)
    {
        using var parsed = JsonDocument.Parse(sample);
        return parsed.RootElement.GetProperty("originalText").GetString()!;
    }

    private static string WithNumericIds(string sample, out IReadOnlyDictionary<string, int> ids)
    {
        var response = JsonNode.Parse(sample)!;
        string[] layers = ["segments", "nodes", "tokens", "dependencies", "annotations"];
        string[] fields = ["id", "parentId", "sentenceId", "syntaxNodeId", "headTokenId", "dependentTokenId", "targetNodeId", "targetTokenId"];
        var items = layers.SelectMany(layer => response[layer]!.AsArray()).OfType<JsonObject>().ToArray();
        ids = items.Select((item, index) => (Key: item["id"]!.GetValue<string>(), Number: index + 1))
            .ToDictionary(entry => entry.Key, entry => entry.Number, StringComparer.Ordinal);

        foreach (var item in items)
            foreach (var field in fields)
                if (item[field] is JsonValue value && value.TryGetValue<string>(out var id))
                    item[field] = ids[id];

        return response.ToJsonString();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Save(FrameworkElement surface, string name)
    {
        if (!captureImages)
            return;
        var size = new Size(surface.ActualWidth, surface.ActualHeight);
        var raster = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        raster.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(raster));
        var output = Directory.CreateDirectory(Path.Combine(root, "docs", "sentence-studio"));
        using var file = File.Create(Path.Combine(output.FullName, name + ".png"));
        encoder.Save(file);
    }

    public class NoRepository : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("The fixture should not access a database.");
    }

    private sealed record ScriptedAnalysis(string Source, string TaskName, IReadOnlyList<(Task Ready, string Text)> Chunks)
    {
        public int ConsumedChunks;
    }

    private sealed class FakeProvider(string sample) : IAiProvider
    {
        public bool SupportsThreeSentenceSections { get; init; } = true;
        public int SectionDelayMs { get; init; }
        public int Requests;
        public ScriptedAnalysis? Response;
        public string[]? Sections;
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AiConnectionStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(AiConnectionStatus.Connected);
        public Task<IReadOnlyList<AiModelInfo>> GetModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AiModelInfo>>([]);
        public Task SignInAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<AiStreamEvent> StreamResponseAsync(AiRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Sections is { } fixture && request.SentenceSection)
            {
                using var section = JsonDocument.Parse(request.Text);
                var part = section.RootElement.GetProperty("source").GetString()!;
                var raw = fixture[part.StartsWith("En visant") ? 1 : part.StartsWith("d’une part") ? 2 : 3];
                Interlocked.Increment(ref Requests);
                await Resume.Task.WaitAsync(ct);
                if (SectionDelayMs != 0) await Task.Delay(SectionDelayMs, ct);
                yield return new AiStreamEvent(raw);
                yield break;
            }
            var response = Interlocked.Exchange(ref Response, null);
            Require(request.Task == (response?.TaskName ?? SentenceAnalysisService.TaskName) && request.History.Count == 0,
                "Incorrect Studio request.");
            using var payload = JsonDocument.Parse(request.Text);
            var source = payload.RootElement.GetProperty("source").GetString()!;
            Require(source == (response?.Source ?? SourceOf(sample)),
                "The Studio sent offsets against a source that still contained copied line breaks.");
            Interlocked.Increment(ref Requests);
            await Task.Delay(30, ct);
            if (response is not null)
            {
                foreach (var chunk in response.Chunks)
                {
                    await chunk.Ready.WaitAsync(ct);
                    yield return new AiStreamEvent(chunk.Text);
                    Interlocked.Increment(ref response.ConsumedChunks);
                }
            }
            else
                yield return new AiStreamEvent(sample);
        }
    }
}
