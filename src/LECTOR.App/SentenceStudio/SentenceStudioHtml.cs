using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Lector.Core.SentenceStudio;

namespace Lector.App.SentenceStudio;

internal static class SentenceStudioHtml
{
    private sealed record WebAssets(string Css, string Script, string ScriptHash);
    private static readonly Lazy<WebAssets> Assets = new(LoadAssets);
    private static readonly JsonWriterOptions JsonFormat = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    internal static Task SaveAsync(string destination, SentenceStudioState state, bool tree)
    {
        var analysis = state.Analysis;
        var (depth, opened, closed) = state.Expansion();
        var visible = state.VisibleNodes().Select(node => node.Id).ToArray();
        var selected = state.NodeId;
        var selection = state.Selection;
        var focus = state.Focus;
        var types = Enum.GetValues<SyntaxNodeType>()
            .ToDictionary(type => type, type => Localizer.Text($"Studio.Node.{type}"));
        var labels = new Dictionary<string, string>
        {
            ["expandAll"] = L("ExpandAll"), ["collapseAll"] = L("CollapseAll"),
            ["focus"] = L("Focus"), ["exitFocus"] = L("ExitFocus"),
            ["full"] = L("FullStructure"), ["exitFull"] = L("ExitFullStructure"),
            ["expandBranch"] = L("ExpandBranch"), ["collapseBranch"] = L("CollapseBranch"),
            ["copied"] = L("Html.Copied"), ["copyFailed"] = L("Html.CopyFailed"),
            ["focusCaption"] = L("FocusCaption")
        };
        var lang = Encode(Localizer.Language);
        var heading = Encode(L("Open"));
        var html = $$"""
            <!doctype html>
            <html lang="{{lang}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'sha256-%%SCRIPT-HASH%%'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>LECTOR · {{heading}}</title>
            """;
        var body = $$"""
            </head>
            <body>
            <header class="toolbar">
              <div class="brand">LECTOR <span>{{heading}}</span></div>
              <div class="tools" role="group" aria-label="{{E("Open")}}">
                <div class="switcher">
                  {{Button("show-blocks", "Blocks")}}
                  {{Button("show-tree", "Tree")}}
                </div>
                <div class="tool-group">
                  {{Button("previous", "PreviousLevel", "←")}}
                  {{Button("next", "NextLevel", "→")}}
                  {{Button("toggle-all", "ExpandAll", "<span data-glyph aria-hidden=\"true\">⊞</span>")}}
                </div>
                <div class="tool-group">
                  {{Button("focus", "Focus")}}
                  {{Button("full", "FullStructure", "⛶")}}
                </div>
                <details id="copy-tools">
                  <summary aria-label="{{E("Html.More")}}" title="{{E("Html.More")}}">⋯</summary>
                  <div class="menu">
                    {{Button("copy-original", "CopyOriginal")}}
                    {{Button("copy-selection", "CopySelection")}}
                    {{Button("copy-structure", "CopyStructure")}}
                    {{Button("copy-explanation", "CopyExplanation")}}
                    {{Button("print", "Html.Print")}}
                  </div>
                </details>
              </div>
              <span id="focus-caption" hidden></span>
              <output id="copy-status" aria-live="polite"></output>
            </header>
            <main id="layout">
              <section id="original-pane" aria-labelledby="original-label">
                <h1 id="original-label">{{E("Original")}}</h1>
                <div id="source" tabindex="0" dir="auto"></div>
              </section>
              <div id="divider" role="separator" aria-label="{{E("Resize")}}" aria-orientation="vertical"
                   aria-valuemin="20" aria-valuemax="75" aria-valuenow="42" tabindex="0"></div>
              <section id="structure" aria-label="{{E("Open")}}">
                <div id="blocks" tabindex="0"></div>
                <div id="zoom-tools" class="zoom-tools" hidden>
                  {{Button("zoom-out", "Html.ZoomOut", "−")}}
                  {{Button("zoom-in", "Html.ZoomIn", "+")}}
                  <output id="zoom-value">100%</output>
                  {{Button("fit", "Html.Fit")}}
                </div>
                <div id="tree" tabindex="0" aria-label="{{E("Tree")}}" hidden><div id="stage"></div></div>
              </section>
            </main>
            <noscript>{{E("Html.NoScript")}}</noscript>
            <script type="application/json" id="studio-data">
            """;

        return Task.Run(() =>
        {
            var assets = Assets.Value;
            var nodes = OrderedNodes(analysis.Nodes);
            var excerpts = SentenceStructureExcerpts.CreateVisible(analysis.OriginalText, nodes);
            var marks = SentenceCardNumbers.Locate(analysis.OriginalText, nodes, excerpts);
            var indexes = nodes.Select((node, index) => (node.Id, index))
                .ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal);
            SentenceStudioImageFile.Save(destination, stream =>
            {
                using var text = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                text.Write(html.Replace("%%SCRIPT-HASH%%", assets.ScriptHash, StringComparison.Ordinal));
                text.Write("<style>");
                text.Write(assets.Css);
                text.Write("</style>");
                text.Write(body);
                text.Flush();
                using (var json = new Utf8JsonWriter(stream, JsonFormat))
                {
                    json.WriteStartObject();
                    json.WriteString("source", analysis.OriginalText);
                    json.WriteString("language", analysis.Language);
                    json.WriteStartArray("nodes");
                    foreach (var node in nodes)
                    {
                        json.WriteStartArray();
                        json.WriteNumberValue(node.ParentId is { } parent ? indexes[parent] : -1);
                        json.WriteNumberValue(node.StartOffset);
                        json.WriteNumberValue(node.Length);
                        json.WriteStringValue(node.NodeType.ToString());
                        json.WriteStringValue(node.IsJunction ? "" : string.IsNullOrWhiteSpace(node.Label) ? types[node.NodeType] : node.Label);
                        var excerpt = excerpts[node.Id];
                        json.WriteStringValue((node.ChildIds.Count != 0 || node.IsModifierGroup) &&
                            !analysis.OriginalText.AsSpan(node.StartOffset, node.Length).SequenceEqual(excerpt) ? excerpt : null);
                        if (node.Explanation is not null || node.Summary is not null || node.Translation is not null)
                            json.WriteStringValue(node.Explanation);
                        if (node.Summary is not null || node.Translation is not null)
                            json.WriteStringValue(node.Summary);
                        if (node.Translation is not null)
                            json.WriteStringValue(node.Translation);
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                    WriteIndexes("junctions", nodes.Where(node => node.IsJunction).Select(node => node.Id).ToArray());
                    WriteIndexes("modifierGroups", nodes.Where(node => node.IsModifierGroup).Select(node => node.Id).ToArray());
                    json.WriteStartObject("branchMarks");
                    foreach (var (id, locations) in marks)
                    {
                        json.WriteStartArray(indexes[id].ToString(System.Globalization.CultureInfo.InvariantCulture));
                        foreach (var group in locations.GroupBy(mark => mark.Number))
                        {
                            json.WriteStartArray();
                            foreach (var mark in group)
                            {
                                json.WriteStartArray();
                                json.WriteNumberValue(mark.Offset);
                                json.WriteNumberValue(mark.Remove);
                                json.WriteEndArray();
                            }
                            json.WriteEndArray();
                        }
                        json.WriteEndArray();
                    }
                    json.WriteEndObject();
                    json.WriteStartArray("segments");
                    foreach (var segment in analysis.Segments)
                        WriteSpan(json, segment.Span);
                    json.WriteEndArray();
                    json.WriteString("mode", tree ? "tree" : "blocks");
                    WriteIndexes("visible", visible);
                    WriteIndexes("opened", opened);
                    WriteIndexes("closed", closed);
                    if (selected is not null && indexes.TryGetValue(selected, out var chosen))
                        json.WriteNumber("selected", chosen);
                    else
                        json.WriteNull("selected");
                    if (depth is { } level)
                        json.WriteNumber("depth", level);
                    else
                        json.WriteNull("depth");
                    json.WritePropertyName("selection");
                    WriteSpan(json, selection);
                    json.WritePropertyName("focus");
                    WriteSpan(json, focus);
                    json.WriteStartObject("labels");
                    foreach (var (key, value) in labels)
                        json.WriteString(key, value);
                    json.WriteEndObject();
                    json.WriteEndObject();

                    void WriteIndexes(string property, string[] ids)
                    {
                        json.WriteStartArray(property);
                        foreach (var id in ids)
                            if (indexes.TryGetValue(id, out var index))
                                json.WriteNumberValue(index);
                        json.WriteEndArray();
                    }
                }
                text.Write("</script><script>");
                text.Write(assets.Script);
                text.Write("</script></body></html>");
            });
        });

        static string Button(string id, string key, string? glyph = null) =>
            $"<button type=\"button\" id=\"{id}\" aria-label=\"{E(key)}\" title=\"{E(key)}\">{glyph ?? E(key)}</button>";
    }

    private static string L(string key) => Localizer.Text($"Studio.{key}");
    private static string E(string key) => Encode(L(key));
    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static IReadOnlyList<SyntaxNode> OrderedNodes(IReadOnlyList<SyntaxNode> source)
    {
        var children = source.OrderBy(node => node.StartOffset).ThenByDescending(node => node.Length)
            .ToLookup(node => node.ParentId, StringComparer.Ordinal);
        var nodes = new List<SyntaxNode>(source.Count);
        Visit(null);
        return nodes;

        void Visit(string? parent)
        {
            foreach (var node in children[parent])
            {
                nodes.Add(node);
                Visit(node.Id);
            }
        }
    }

    private static void WriteSpan(Utf8JsonWriter json, TextSpan? span)
    {
        if (span is not { } range)
        {
            json.WriteNullValue();
            return;
        }

        json.WriteStartArray();
        json.WriteNumberValue(range.StartOffset);
        json.WriteNumberValue(range.Length);
        json.WriteEndArray();
    }

    private static WebAssets LoadAssets()
    {
        var script = Resource("tree.js") + "\n" + Resource("studio.js");
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        return new(Resource("studio.css"), script, hash);

        static string Resource(string name)
        {
            using var stream = typeof(SentenceStudioHtml).Assembly.GetManifestResourceStream("LECTOR.SentenceStudio." + name)
                ?? throw new InvalidOperationException("The interactive sentence export assets are missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().ReplaceLineEndings("\n");
        }
    }
}
