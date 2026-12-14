using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using CSharpMath.SkiaSharp;
using Avalonia.Controls.Documents;
using Avalonia.Automation;
using Avalonia.Input.Platform;
using System.Text;
using Avalonia.Media;
using Lector.Core;
using Markdig;
using Markdig.Syntax;
using Markdig.Extensions.Tables;
using Markdig.Extensions.Mathematics;
using Markdig.Syntax.Inlines;
using static Lector.App.DesktopUi;

namespace Lector.App;

internal static class TranscriptView
{
    private static readonly MarkdownPipeline MarkdownOptions = new MarkdownPipelineBuilder().UsePipeTables().UseMathematics().DisableHtml().Build();

    internal static Control Render(ChatMessage message, double size)
    {
        if (message.Role == ChatRole.User) return Selectable(message.Text, size);
        var result = Column();
        result.Spacing = 9;
        var source = NormalizeMathDelimiters(message.Text);
        foreach (var block in Markdown.Parse(source, MarkdownOptions))
            Append(result, block, size, source);
        return result;
    }

    private static void Append(StackPanel panel, Block block, double size, string source)
    {
        switch (block)
        {
            case HeadingBlock heading:
                panel.Children.Add(Paragraph(heading.Inline, size * (heading.Level == 1 ? 1.32 : heading.Level == 2 ? 1.22 : 1.12), FontWeight.SemiBold));
                break;
            case ParagraphBlock paragraph:
                panel.Children.Add(Paragraph(paragraph.Inline, size, FontWeight.Normal));
                break;
            case MathBlock formula:
                var expression = formula.Lines.ToString();
                panel.Children.Add(RenderMath(expression, size + 2) ?? (Control)Selectable(expression, size));
                break;
            case CodeBlock code:
                var codeText = Selectable(code.Lines.ToString(), size - 1);
                codeText.FontFamily = new FontFamily("Consolas, Menlo, monospace");
                var codeFrame = Card(codeText);
                codeFrame.Padding = new Thickness(9, 6);
                codeFrame.CornerRadius = new CornerRadius(0);
                codeFrame.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AccentSoft"));
                panel.Children.Add(codeFrame);
                break;
            case ListBlock list:
                var index = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list)
                {
                    var details = Column();
                    if (item is ContainerBlock child)
                        foreach (var entry in child) Append(details, entry, size, source);
                    var row = new DockPanel { LastChildFill = true };
                    var label = Text(list.IsOrdered ? $"{index++}.  " : "•  ", size);
                    DockPanel.SetDock(label, Dock.Left);
                    row.Children.Add(label);
                    row.Children.Add(details);
                    panel.Children.Add(row);
                }
                break;
            case QuoteBlock quote:
                var contents = Column();
                foreach (var entry in quote) Append(contents, entry, size, source);
                panel.Children.Add(Card(contents));
                break;
            case Table table:
                var rows = table.OfType<TableRow>().ToArray();
                var columns = rows.Select(row => row.Count).DefaultIfEmpty().Max();
                if (columns == 0) break;
                var grid = new Grid();
                for (var column = 0; column < columns; column++)
                    grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                for (var row = 0; row < rows.Length; row++)
                {
                    grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    for (var column = 0; column < rows[row].Count; column++)
                    {
                        if (rows[row][column] is not TableCell cell) continue;
                        var content = Column();
                        foreach (var part in cell)
                        {
                            if (part is ParagraphBlock cellText)
                                content.Children.Add(Paragraph(cellText.Inline, size, rows[row].IsHeader ? FontWeight.SemiBold : FontWeight.Normal));
                            else Append(content, part, size, source);
                        }
                        var border = Card(content);
                        border.CornerRadius = new Avalonia.CornerRadius(0);
                        Grid.SetRow(border, row);
                        Grid.SetColumn(border, column);
                        grid.Children.Add(border);
                    }
                }
                panel.Children.Add(grid);
                break;
            case ThematicBreakBlock:
                panel.Children.Add(new Separator());
                break;
            default:
                var span = block.Span;
                if (span.Start >= 0 && span.End >= span.Start && span.End < source.Length)
                    panel.Children.Add(Selectable(source[span.Start..(span.End + 1)], size));
                break;
        }
    }

    private static Border? RenderMath(string expression, double size)
    {
        if (expression.Length is 0 or > 2048) return null;
        try
        {
            var painter = new MathPainter
            {
                LaTeX = expression,
                FontSize = (float)size * 2,
                TextColor = SkiaSharp.SKColors.Black
            };
            var bounds = painter.Measure();
            if (painter.ErrorMessage is not null || bounds.Width <= 0 || bounds.Height <= 0 ||
                bounds.Width > 5000 || bounds.Height > 900)
                return null;
            using var pixels = painter.DrawAsStream();
            if (pixels is null) return null;
            var bitmap = new Bitmap(pixels);
            // Keep glyph coverage separate from theme ink so an open formula can change color.
            var image = new Border
            {
                OpacityMask = new ImageBrush(bitmap) { Stretch = Stretch.Fill },
                Width = bitmap.Size.Width / 2, Height = bitmap.Size.Height / 2
            };
            image.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Ink"));
            image.DetachedFromVisualTree += (_, _) => { image.OpacityMask = null; bitmap.Dispose(); };
            Avalonia.Automation.AutomationProperties.SetName(image, expression);
            return image;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException or
            NotSupportedException or IndexOutOfRangeException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static SelectableTextBlock Selectable(string? text, double size)
    {
        var block = new SelectableTextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.5 };
        var copy = new MenuItem { Header = Localizer.Text("Common.CopyText") };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(block)?.Clipboard is { } clipboard && !string.IsNullOrEmpty(block.SelectedText))
                await clipboard.SetTextAsync(block.SelectedText);
        };
        var selectAll = new MenuItem { Header = Localizer.Mac("Select all", "全选", "Tout sélectionner") };
        selectAll.Click += (_, _) => { block.SelectionStart = 0; block.SelectionEnd = block.Text?.Length ?? block.Inlines?.Text?.Length ?? 0; };
        block.ContextMenu = new ContextMenu { ItemsSource = new[] { copy, selectAll } };
        return block;
    }

    private static string NormalizeMathDelimiters(string text)
    {
        var result = new StringBuilder(text.Length);
        char fence = '\0';
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.AsSpan().TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (fence == '\0') fence = trimmed[0];
                else if (fence == trimmed[0]) fence = '\0';
                result.AppendLine(line);
                continue;
            }
            if (fence != '\0') { result.AppendLine(line); continue; }
            var inCode = false;
            for (var index = 0; index < line.Length; index++)
            {
                if (line[index] == '`') inCode = !inCode;
                if (!inCode && line[index] == '\\' && index + 1 < line.Length &&
                    line[index + 1] is '(' or ')' or '[' or ']' && (index == 0 || line[index - 1] != '\\'))
                {
                    result.Append(line[index + 1] is '[' or ']' ? "$$" : "$");
                    index++;
                }
                else result.Append(line[index]);
            }
            result.AppendLine();
        }
        return result.ToString();
    }

    private static SelectableTextBlock Paragraph(ContainerInline? content, double size, FontWeight weight)
    {
        var text = Selectable(null, size);
        text.FontWeight = weight;
        if (content is not null) Add(content, weight == FontWeight.SemiBold, false);
        return text;

        void Add(ContainerInline container, bool bold, bool italic)
        {
            foreach (var entry in container)
            {
                if (entry is EmphasisInline emphasis)
                {
                    Add(emphasis, bold || emphasis.DelimiterCount >= 2, italic || emphasis.DelimiterCount == 1);
                    continue;
                }
                if (entry is ContainerInline children)
                {
                    Add(children, bold, italic);
                    continue;
                }
                if (entry is MathInline formula)
                {
                    var expression = formula.Content.ToString();
                    if (RenderMath(expression, size) is { } image) text.Inlines!.Add(new InlineUIContainer(image));
                    else text.Inlines!.Add(new Run(expression));
                    continue;
                }
                if (entry is LineBreakInline line)
                {
                    if (line.IsHard) text.Inlines!.Add(new LineBreak());
                    else text.Inlines!.Add(new Run(" "));
                    continue;
                }
                var value = entry switch
                {
                    LiteralInline literal => literal.Content.ToString(),
                    CodeInline code => code.Content,
                    HtmlEntityInline entity => entity.Transcoded.ToString(),
                    AutolinkInline link => link.Url,
                    _ => null
                };
                if (value is null) continue;
                var run = new Run(value) { FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
                    FontStyle = italic ? FontStyle.Italic : FontStyle.Normal };
                if (entry is CodeInline) run.FontFamily = new FontFamily("Menlo,monospace");
                text.Inlines!.Add(run);
            }
        }
    }
}
