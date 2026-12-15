using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using Lector.App.SentenceStudio;
using Lector.Core.SentenceStudio;

internal static partial class Probe
{
    private const string HtmlInjection = "</script><script>globalThis.__lector_probe_injected=1</script>";

    private static async Task VerifyHtmlExport(SentenceStudioView view)
    {
        var pdfType = typeof(SentenceStudioView).Assembly.GetType("Lector.App.SentenceStudio.SentenceStudioPdf", true)!;
        var browsers = ((IEnumerable<string>)pdfType.GetMethod("InstalledBrowsers", Static)!.Invoke(null, null)!).ToArray();
        var timer = Stopwatch.StartNew();
        var reference = await ExportTemporaryImage(view, ".html", ReadBytes);
        var exportMilliseconds = timer.Elapsed.TotalMilliseconds;
        Require(Encoding.UTF8.GetString(reference).StartsWith("<!doctype html>", StringComparison.OrdinalIgnoreCase),
            "Studio did not write a standalone HTML document.");
        if (browsers.Length == 0)
        {
            Console.WriteLine($"HTML export: {reference.Length:N0} bytes in {exportMilliseconds:F1} ms; browser probe unavailable.");
            return;
        }

        var workspace = Directory.CreateTempSubdirectory("LECTOR-html-probe-");
        var browserProfile = Path.Combine(workspace.FullName, "browser");
        var referencePath = Path.Combine(workspace.FullName, "reference.html");
        var interactivePath = Path.Combine(workspace.FullName, "interactive.html");
        try
        {
            await File.WriteAllBytesAsync(referencePath, reference);
            var analysis = HtmlProbeAnalysis();
            view.ShowAnalysis(analysis);
            SetAllBranches(view, expanded: false);
            Click(Named<Button>(view, "NextLevelButton"));
            view.GetType().GetMethod("SelectGraphItem", Hidden)!.Invoke(view, ["aside"]);
            Click(Named<Button>(view, "FocusButton"));
            Click(Named<Button>(view, "TreeTab"));
            var interactive = await ExportTemporaryImage(view, ".html", ReadBytes);
            Require(!Encoding.UTF8.GetString(interactive).Contains(HtmlInjection, StringComparison.Ordinal),
                "Exported reader data could close its own script tag.");
            await File.WriteAllBytesAsync(interactivePath, interactive);

            var preferred = Environment.GetEnvironmentVariable("LECTOR_HTML_PROBE_BROWSER");
            var browser = browsers.FirstOrDefault(path => string.Equals(Path.GetFileName(path), preferred, StringComparison.OrdinalIgnoreCase));
            using var process = StartHtmlBrowser(browser ?? browsers[0], browserProfile);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
                var endpoint = await ReadLocalHtmlTarget(process, browserProfile, timeout.Token);
                using var tab = new HtmlBrowserTab(timeout.Token);
                await tab.ConnectAsync(endpoint);
                await tab.CommandAsync("Runtime.enable");
                await tab.CommandAsync("Network.enable");
                await tab.CommandAsync("Network.emulateNetworkConditions", new
                {
                    offline = true, latency = 0, downloadThroughput = 0, uploadThroughput = 0
                });
                await tab.OpenFileAsync(referencePath);
                var result = await tab.EvaluateAsync(ReferenceHtmlScenario);
                var layoutMilliseconds = result.GetProperty("graphMs").GetDouble();
                var count = result.GetProperty("nodes").GetInt32();
                Require(count == 26, "The 26-node French outline did not round-trip through the HTML export.");
                if (Environment.GetEnvironmentVariable("LECTOR_HTML_PROBE_PREVIEW") == "1")
                {
                    var image = await tab.CommandAsync("Page.captureScreenshot", new { format = "png", fromSurface = true });
                    var preview = Path.Combine(root, ".local", "studio-html-preview.png");
                    await File.WriteAllBytesAsync(preview, Convert.FromBase64String(image.GetProperty("data").GetString()!));
                    Console.WriteLine($"HTML visual preview: {preview}");
                }
                await tab.OpenFileAsync(interactivePath);
                await tab.EvaluateAsync(HtmlInteractionScenario);
                Require(tab.ExternalRequests.Count == 0,
                    $"HTML attempted a network request: {string.Join(", ", tab.ExternalRequests)}");
                Require(tab.RuntimeErrors.Count == 0,
                    $"HTML raised a browser error: {string.Join(", ", tab.RuntimeErrors)}");
                Console.WriteLine($"HTML probe passed offline: {reference.Length:N0} bytes / {count} nodes, export {exportMilliseconds:F1} ms, tree layout {layoutMilliseconds:F1} ms.");
                Console.WriteLine("HTML probe: both views, state round-trip, directional level alignment, double-click disclosure, exact UTF-16 highlights, focus, zoom/fit, fullscreen and escaped input passed.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await process.WaitForExitAsync(timeout.Token);
                }
            }
        }
        finally
        {
            var temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (Path.GetDirectoryName(workspace.FullName)?.Equals(temporary, StringComparison.OrdinalIgnoreCase) == true &&
                (workspace.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                for (var attempt = 0; attempt < 5 && workspace.Exists; attempt++)
                {
                    try { workspace.Delete(recursive: true); }
                    catch (IOException) when (attempt < 4) { await Task.Delay(50); }
                    catch (UnauthorizedAccessException) when (attempt < 4) { await Task.Delay(50); }
                    workspace.Refresh();
                }
            }
        }
    }

    private static SentenceAnalysis HtmlProbeAnalysis()
    {
        const string aside = "Quand elle dit « oui »";
        const string cause = "parce qu’il hésite encore";
        const string last = "parce qu’elle insiste";
        const string main = "il répond « oui » " + cause + " et " + last;
        const string hostileLabel = "<img src=\"https://invalid.example/lector-probe.png\" onerror=\"globalThis.__lector_probe_injected=1\">";
        const string source = "📚 " + aside + ", " + main + ". " + HtmlInjection;
        SyntaxNode Node(string id, string? parent, SyntaxNodeType kind, string text, string? label = null, int from = 0) =>
            new(id, new(source.IndexOf(text, from, StringComparison.Ordinal), text.Length), kind) { ParentId = parent, Label = label ?? id };

        var raw = new SentenceAnalysis(source)
        {
            Language = "fr",
            Nodes =
            [
                Node("root", null, SyntaxNodeType.Sentence, source),
                Node("aside", "root", SyntaxNodeType.SubordinateClause, aside) with
                    { Summary = "她说好的时候", Translation = "当她说「好」时……" },
                Node("first", "aside", SyntaxNodeType.DirectObject, "oui"),
                Node("main", "root", SyntaxNodeType.MainClause, main),
                Node("second", "main", SyntaxNodeType.DirectObject, "oui", from: source.IndexOf(main, StringComparison.Ordinal)),
                Node("cause", "main", SyntaxNodeType.SubordinateClause, cause) with { Explanation = "Relation causale." },
                Node("adverb", "cause", SyntaxNodeType.Adverbial, "encore"),
                Node("last", "main", SyntaxNodeType.SubordinateClause, last, hostileLabel),
                Node("verb", "last", SyntaxNodeType.Predicate, "insiste")
            ]
        };
        var checkedAnalysis = SentenceAnalysisValidator.Validate(raw);
        Require(checkedAnalysis.Issues.Count == 0, "The HTML interaction fixture has invalid spans.");
        return checkedAnalysis.Analysis;
    }

    private static Process StartHtmlBrowser(string browser, string profile)
    {
        var start = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[]
        {
            "--headless", "--no-first-run", "--no-default-browser-check", "--remote-debugging-port=0",
            "--remote-debugging-address=127.0.0.1", "--disable-background-networking", "--disable-component-update",
            "--disable-extensions", "--disable-sync", "--proxy-server=http://127.0.0.1:9",
            "--host-resolver-rules=MAP * ~NOTFOUND", "--window-size=1280,840", "--user-data-dir=" + profile, "about:blank"
        })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the local browser.");
    }

    private static async Task<Uri> ReadLocalHtmlTarget(Process process, string profile, CancellationToken ct)
    {
        var portFile = Path.Combine(profile, "DevToolsActivePort");
        ushort port;
        while (true)
        {
            Require(!process.HasExited, "The local browser quit before exposing its test target.");
            if (File.Exists(portFile))
            {
                var lines = await File.ReadAllLinesAsync(portFile, ct);
                if (lines.Length > 0 && ushort.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out port) && port > 0)
                    break;
            }
            await Task.Delay(35, ct);
        }

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        while (true)
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/json/list", ct);
            response.EnsureSuccessStatusCode();
            using var list = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (var item in list.RootElement.EnumerateArray())
            {
                if (item.GetProperty("type").GetString() == "page" &&
                    Uri.TryCreate(item.GetProperty("webSocketDebuggerUrl").GetString(), UriKind.Absolute, out var url) &&
                    url is { Scheme: "ws", IsLoopback: true } && url.Port == port)
                    return url;
            }
            await Task.Delay(35, ct);
        }
    }

    private sealed class HtmlBrowserTab(CancellationToken ct) : IDisposable
    {
        private readonly ClientWebSocket socket = new();
        private readonly byte[] buffer = new byte[16_384];
        private int sequence;
        internal List<string> ExternalRequests { get; } = [];
        internal List<string> RuntimeErrors { get; } = [];

        internal async Task ConnectAsync(Uri endpoint)
        {
            socket.Options.Proxy = null;
            await socket.ConnectAsync(endpoint, ct);
        }

        internal async Task OpenFileAsync(string path)
        {
            var url = new Uri(path).AbsoluteUri;
            var navigation = await CommandAsync("Page.navigate", new { url });
            Require(!navigation.TryGetProperty("errorText", out var error), "Could not open the HTML file: " + error.ToString());
            var expected = JsonSerializer.Serialize(url);
            while (true)
            {
                var ready = await EvaluateAsync($"location.href === {expected} && document.readyState === 'complete' && Boolean(document.querySelector('.card[data-node]'))");
                if (ready.ValueKind == JsonValueKind.True)
                    return;
                Require(RuntimeErrors.Count == 0, "HTML startup raised an error: " + string.Join(", ", RuntimeErrors));
                await Task.Delay(35, ct);
            }
        }

        internal async Task<JsonElement> EvaluateAsync(string expression)
        {
            var result = await CommandAsync("Runtime.evaluate", new
            {
                expression, awaitPromise = true, returnByValue = true, userGesture = true
            });
            if (result.TryGetProperty("exceptionDetails", out var error))
            {
                var message = error.TryGetProperty("exception", out var exception) &&
                              exception.TryGetProperty("description", out var description)
                    ? description.GetString() : error.GetProperty("text").GetString();
                throw new InvalidOperationException("Offline HTML assertion failed: " + message);
            }
            return result.GetProperty("result").GetProperty("value").Clone();
        }

        internal async Task<JsonElement> CommandAsync(string method, object? options = null)
        {
            var id = ++sequence;
            var command = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = options ?? new object() });
            await socket.SendAsync(command.AsMemory(), WebSocketMessageType.Text, true, ct);
            while (true)
            {
                using var frame = new MemoryStream();
                ValueWebSocketReceiveResult chunk;
                do
                {
                    chunk = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    Require(chunk.MessageType == WebSocketMessageType.Text, "The local browser closed its test connection.");
                    frame.Write(buffer, 0, chunk.Count);
                } while (!chunk.EndOfMessage);
                using var message = JsonDocument.Parse(frame.ToArray());
                var payload = message.RootElement;
                if (payload.TryGetProperty("id", out var tag) && tag.GetInt32() == id)
                {
                    if (payload.TryGetProperty("error", out var error))
                        throw new InvalidOperationException($"{method}: {error}");
                    return payload.GetProperty("result").Clone();
                }
                Observe(payload);
            }
        }

        private void Observe(JsonElement message)
        {
            if (!message.TryGetProperty("method", out var method) || !message.TryGetProperty("params", out var options))
                return;
            switch (method.GetString())
            {
                case "Runtime.exceptionThrown":
                    RuntimeErrors.Add(options.GetProperty("exceptionDetails").GetRawText());
                    break;
                case "Network.requestWillBeSent":
                    var url = options.GetProperty("request").GetProperty("url").GetString() ?? "";
                    if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                        ExternalRequests.Add(url);
                    break;
            }
        }

        public void Dispose() => socket.Dispose();
    }

    private const string ReferenceHtmlScenario = """
        (async () => {
            const data = JSON.parse(document.querySelector('#studio-data').textContent);
            const nodes = container => document.querySelectorAll(container + ' .card[data-node]').length;
            const waitFor = async (condition, message) => {
                for (let attempt = 0; attempt < 80; attempt++) {
                    if (condition()) return;
                    await new Promise(resolve => setTimeout(resolve, 16));
                }
                throw new Error(message);
            };
            if (document.querySelector('#source').textContent !== data.source) throw new Error('Reference original changed');
            document.querySelector('#show-blocks').click();
            await waitFor(() => nodes('#blocks') === data.nodes.length, 'Expanded reference semantic blocks omitted nodes');
            const start = performance.now();
            document.querySelector('#show-tree').click();
            await waitFor(() => nodes('#tree') === data.nodes.length, 'Expanded reference tree omitted nodes');
            if (!document.querySelector('#tree svg path[d]')) throw new Error('Horizontal tree has no native vector connections');
            return {nodes: data.nodes.length, graphMs: performance.now() - start};
        })()
        """;

    private const string HtmlInteractionScenario = """
        (async () => {
            const data = JSON.parse(document.querySelector('#studio-data').textContent);
            const $ = selector => document.querySelector(selector);
            const click = selector => $(selector).click();
            const card = (label, pane = '#blocks') =>
                $(pane + ' .card[data-node="' + data.nodes.findIndex(node => node[4] === label) + '"]');
            const disclosure = label => card(label).querySelector('.disclosure[data-toggle]').click();
            const choose = label => card(label).querySelector('.card-choice').click();
            const assert = (condition, message) => { if (!condition) throw new Error(message); };
            const key = (key, ctrlKey = false) =>
                document.dispatchEvent(new KeyboardEvent('keydown', {key, ctrlKey, bubbles: true}));
            const waitFor = async (condition, message) => {
                for (let attempt = 0; attempt < 80; attempt++) {
                    if (condition()) return;
                    await new Promise(resolve => setTimeout(resolve, 16));
                }
                throw new Error(message);
            };
            const count = pane => document.querySelectorAll(pane + ' .card[data-node]').length;
            const original = $('#source');
            const highlighted = () => original.querySelector('mark');
            const highlightAt = (offset, text) => {
                const marks = original.querySelectorAll('mark');
                if (marks.length !== 1 || marks[0].textContent !== text) return false;
                const before = document.createRange();
                before.selectNodeContents(original);
                before.setEndBefore(marks[0]);
                return before.toString().length === offset;
            };
            assert(original.textContent === data.source && original.textContent.includes('</script>'),
                'Source did not preserve inert markup');
            assert(!globalThis.__lector_probe_injected && !document.querySelector('img[src*=lector-probe]'),
                'Export executed or activated reader markup');
            assert(!$('#tree').hidden && $('#blocks').hidden && $('#focus').getAttribute('aria-pressed') === 'true',
                'Export did not restore tree mode with focused scope');
            await waitFor(() => card('aside', '#tree')?.classList.contains('selected'), 'Export lost selected tree node');
            assert(highlighted()?.textContent === 'Quand elle dit « oui »', 'Export lost the original highlight');
            const checkNotes = pane => card('aside', pane).querySelector('.card-summary')?.textContent === '她说好的时候' &&
                card('aside', pane).querySelector('.card-choice').title === '当她说「好」时……';
            assert(checkNotes('#tree'), 'The tree did not include offline summary and hover translation');
            assert(card('aside', '#tree').querySelector('.card-label .branch-number')?.textContent.trim() === '[1]',
                'The offline tree lost the visible child number');

            key('Escape');
            await waitFor(() => $('#focus').getAttribute('aria-pressed') === 'false', 'Escape did not clear focus');
            click('#show-blocks');
            await waitFor(() => count('#blocks') === 3, 'Semantic view lost the expanded level');
            assert(checkNotes('#blocks'), 'Semantic cards lost the summary or hover translation');
            assert(card('root').querySelector('.card-text .branch-number')?.textContent.trim() === '[1]',
                'The offline parent text lost the inline child reference');
            disclosure('aside');
            await waitFor(() => count('#blocks') === 4 && card('first'), 'Branch disclosed more or less than one level');
            key('ArrowRight', true);
            await waitFor(() => count('#blocks') === 7 && card('cause') && !card('adverb'), 'Next did not align to deepest visible level');
            key('ArrowRight', true);
            await waitFor(() => count('#blocks') === 9 && card('adverb'), 'Next after alignment did not open one level');
            key('ArrowLeft', true);
            await waitFor(() => count('#blocks') === 7, 'Previous did not fold one level');
            card('cause').dispatchEvent(new MouseEvent('dblclick', {bubbles: true, button: 0}));
            await waitFor(() => count('#blocks') === 8 && card('adverb'), 'Double-click did not disclose only this branch');
            click('#previous');
            await waitFor(() => count('#blocks') === 7 && !card('adverb') && !card('verb'), 'Previous did not align to the shallower level');

            choose('second');
            const offset = data.source.lastIndexOf('oui');
            assert(highlightAt(offset, 'oui'),
                'The second repeated word highlighted a different UTF-16 occurrence');
            click('#show-tree');
            await waitFor(() => card('second', '#tree')?.classList.contains('selected'), 'Switching did not restore selected tree card');
            const root = card('root', '#tree').getBoundingClientRect();
            const child = card('main', '#tree').getBoundingClientRect();
            assert(child.left > root.right && document.querySelector('#tree svg path[d]'), 'Tree connections were not horizontal');
            const beforeZoom = $('#zoom-value').textContent;
            click('#zoom-in');
            await waitFor(() => $('#zoom-value').textContent !== beforeZoom, 'Zoom in did not modify scale');
            click('#fit');
            await waitFor(() => Boolean($('#zoom-value').textContent.trim()), 'Fit did not report scale');

            click('#show-blocks');
            const firstOffset = data.source.indexOf('oui');
            const pointerEvent = type => new PointerEvent(type, {bubbles: true, button: 0, pointerId: 1, pointerType: 'mouse'});
            function setNativeRange(start, length) {
                const walker = document.createTreeWalker(original, NodeFilter.SHOW_TEXT);
                let currentOffset = 0;
                for (let text = walker.nextNode(); text; text = walker.nextNode()) {
                    if (start >= currentOffset && start + (length ?? 1) <= currentOffset + text.length) {
                        const range = document.createRange();
                        range.setStart(text, start - currentOffset);
                        if (length === undefined) range.setEndAfter(original);
                        else range.setEnd(text, start - currentOffset + length);
                        getSelection().removeAllRanges();
                        getSelection().addRange(range);
                        return;
                    }
                    currentOffset += text.length;
                }
                throw new Error('Could not locate the native range in the original');
            }
            highlighted().dispatchEvent(pointerEvent('pointerdown'));
            assert(getComputedStyle(highlighted()).backgroundColor === 'rgba(0, 0, 0, 0)',
                'The previous green highlight stayed visible while dragging a new selection');
            setNativeRange(firstOffset, 3);
            original.dispatchEvent(pointerEvent('pointerup'));
            await waitFor(() => card('first')?.classList.contains('selected'), 'Original selection did not choose the correct repeated word');
            assert(highlightAt(firstOffset, 'oui') && getSelection().toString() === 'oui',
                'The previous highlight remained or the new native selection could not be copied');
            highlighted().dispatchEvent(pointerEvent('pointerdown'));
            assert(getSelection().isCollapsed, 'Dragging from already-selected text started with the stale native selection');
            setNativeRange(offset);
            $('#structure').dispatchEvent(pointerEvent('pointerup'));
            const tail = data.source.slice(offset);
            await waitFor(() => highlightAt(offset, tail), 'Dragging out of the original pane kept the previous highlight');
            assert(getSelection().toString() === tail, 'A drag outside the original pane did not clamp to its text');
            choose('first');
            click('#toggle-all');
            await waitFor(() => count('#blocks') === 9, 'Expand all omitted a node');
            assert($('#blocks').textContent.includes('<img src=') && !document.querySelector('img[src*=lector-probe]'),
                'Analysis labels were interpreted as HTML');
            const copies = [];
            Object.defineProperty(navigator, 'clipboard', {value: { async writeText(value) { copies.push(value); } }});
            click('#copy-original');
            click('#copy-selection');
            click('#copy-structure');
            choose('cause');
            click('#copy-explanation');
            assert(copies[0] === data.source && copies[1] === 'oui' && copies[2]?.includes('encore') && copies[3] === 'Relation causale.',
                'Copying original, selection, structure or explanation did not use the current analysis');
            click('#toggle-all');
            await waitFor(() => count('#blocks') === 1, 'Collapse all did not return to the root');
            click('#full');
            await waitFor(() => $('#layout').classList.contains('structure-only'), 'Structure fullscreen did not enter');
            key('Escape');
            await waitFor(() => !$('#layout').classList.contains('structure-only'), 'Escape did not leave structure fullscreen');
            return true;
        })()
        """;
}
