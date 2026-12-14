using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.App;
using Lector.Core;

internal static partial class Probe
{
    private static async Task VerifyGalleryPalette(MainWindow window)
    {
        if (SystemParameters.HighContrast) return;
        var set = typeof(App).Assembly.GetType("Lector.App.ThemeManager", true)!
            .GetMethod("SetTheme", Static, [typeof(string), typeof(string), typeof(string), typeof(string)])!;
        var cards = Named<ListBox>(window, "ConversationCards");
        var rowType = typeof(App).Assembly.GetType("Lector.App.ConversationRow", true)!;
        var rows = Array.CreateInstance(rowType, 3);
        void Add(int index, string title, string preview)
        {
            var day = new DateTimeOffset(2026, 12, 10 - index, 15, 30, 0, TimeSpan.FromHours(8));
            var chat = new ChatConversation(Guid.NewGuid(), title, day, day, false) { Preview = preview };
            rows.SetValue(Activator.CreateInstance(rowType, chat), index);
        }
        Add(0, "法语长句分析", "Toute la journée, je la passais dans ma chambre.");
        Add(1, "测试", "La structure de la phrase");
        Add(2, "法语报刊阅读", "La crise de l’emploi");
        try
        {
            window.GetType().GetMethod("RenderConversationCards", Hidden)!.Invoke(window, [rows, new HashSet<Guid>()]);
            cards.SelectedIndex = 1;
            foreach (var (mode, id, background) in new[] {
                ("light", "warm", "#EFE6C8"), ("dark", "warm", "#313440"),
                ("light", "arctic", "#E1E5EA"), ("dark", "arctic", "#313440"),
                ("light", "mist", "#EAE5EF") })
            {
                set.Invoke(null, [mode, id, null, null]);
                await Pump();
                var item = (ListBoxItem)cards.ItemContainerGenerator.ContainerFromIndex(1);
                var button = ChildrenOf<Button>(item).Single();
                var card = (Border)button.Template.FindName("Card", button);
                var texts = ChildrenOf<TextBlock>(button).ToArray();
                Require(card.Background is SolidColorBrush fill && fill.Color == (Color)ColorConverter.ConvertFromString(background),
                    $"Stale gallery background after {mode}/{id}: {card.Background}");
                Require(texts.Length == 3 && texts[0].Foreground == window.FindResource("Ink") &&
                    texts.Skip(1).All(text => text.Foreground == window.FindResource("Muted")), "Stale gallery type.");
                var nav = Named<System.Windows.Controls.Primitives.ToggleButton>(window, "ChatsTab");
                Require(nav.IsChecked == true && nav.Foreground == window.FindResource("Ink") &&
                    nav.Background == window.FindResource("AccentSoft"), "Gallery navigation mixed colors.");
                SaveThemePreview(window, $"gallery-{id}-{mode}");
            }
        }
        finally
        {
            window.GetType().GetMethod("RefreshConversationCards", Hidden)!.Invoke(window, null);
            set.Invoke(null, ["light", "mist", null, null]);
        }
        Console.WriteLine("Gallery: warm, night, arctic, night and mist preserve selected card and navigation colors.");

        static IEnumerable<T> ChildrenOf<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var nested in ChildrenOf<T>(child)) yield return nested;
            }
        }
    }

    private static async Task VerifyThemes(MainWindow window, FloatingChatWindow floating, RichTextBox original)
    {
        if (SystemParameters.HighContrast) return;
        var set = typeof(App).Assembly.GetType("Lector.App.ThemeManager", true)!
            .GetMethod("SetTheme", Static, [typeof(string), typeof(string), typeof(string), typeof(string)])!;
        VerifyPaletteContrast(set);
        var document = original.Document;
        foreach (var (mode, palette) in new[] { ("dark", "default"), ("light", "sepia"), ("dark", "sky"), ("light", "default") })
        {
            set.Invoke(null, [mode, palette, null, null]);
            await Pump();
            SaveThemePreview(window, $"{palette}-{mode}");
            Require(window.Background.Equals(window.FindResource("Page")) && window.Foreground.Equals(window.FindResource("Ink")),
                $"Workspace theme mismatch {mode}/{palette} {window.Background} {window.Foreground} expected {window.FindResource("Page")} {window.FindResource("Ink")}");
            Require(Equals(floating.Foreground, window.FindResource("Ink")), "Floating text has stale colors.");
            var highlighted = original.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines.OfType<Run>())
                .Single(run => run.Text == "passais");
            Require(Equals(highlighted.Background, window.FindResource("StudioSourceHighlight")) &&
                Equals(highlighted.Foreground, window.FindResource("StudioSourceHighlightInk")), "Stale source highlight.");
            Require(ReferenceEquals(original.Document, document) && HighlightedText(original) == "passais",
                "Theme switching reset the reading position or lost the highlight.");
        }
    }

    private static void SaveThemePreview(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("LECTOR_THEME_PREVIEW") != "1") return;
        var target = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)target.ActualWidth, (int)target.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var rect = new Rect(target.RenderSize);
            drawing.DrawRectangle(window.Background, null, rect);
            drawing.DrawRectangle(new VisualBrush(target), null, rect);
        }
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(root, ".local", $"theme-{name}.png"));
        encoder.Save(output);
    }

    private static void VerifyPaletteContrast(System.Reflection.MethodInfo set)
    {
        static double Brightness(string key)
        {
            static double Channel(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
            var color = ((SolidColorBrush)Application.Current.FindResource(key)).Color;
            return .2126 * Channel(color.R / 255d) + .7152 * Channel(color.G / 255d) + .0722 * Channel(color.B / 255d);
        }

        var presets = (System.Collections.IEnumerable)typeof(App).Assembly.GetType("Lector.App.ThemeColors", true)!
            .GetProperty("Presets", Static)!.GetValue(null)!;
        var count = 0;
        foreach (var mode in new[] { "light", "dark" })
        {
            foreach (var preset in presets)
                Verify((string)preset.GetType().GetProperty("Id")!.GetValue(preset)!);
            Verify("custom", "#eee", "#eee");
            Verify("custom", "#000", "#000");
            Verify("custom", "#777", "#888");
            Verify("custom", "#414141", "#FFFFFF");
            Verify("custom", "#F00", "#00F");
            Verify("custom", "#F2E9CF", "#5A4938");
            Verify("custom", "#112233", "#FFFFFF");
            Verify("custom", "#FF00FF", "#00FF00");

            void Verify(string palette, string? bg = null, string? fg = null)
            {
                set.Invoke(null, [mode, palette, bg, fg]);
                count++;
                if (mode == "dark")
                {
                    foreach (var (key, value) in new[] { ("Page", "#191B20"), ("Ink", "#DCDAD3"),
                        ("CardSurface", "#22252B"), ("AccentSoft", "#313440"), ("Accent", "#CBB7FC"),
                        ("HoverSurface", "#393C44"), ("Muted", "#ACAEB7") })
                        Require(((SolidColorBrush)Application.Current.FindResource(key)).Color == (Color)ColorConverter.ConvertFromString(value),
                            $"Verso night {key} changed with {palette}.");
                }
                var variant = $"{mode}/{palette} {bg} {fg}";
                Require((Brightness("Page") < .18) == (mode == "dark"), $"Wrong page polarity for {variant}");
                foreach (var surface in new[] { "Page", "CardSurface", "ControlSurface", "HoverSurface", "AccentSoft", "ActionPressed" })
                    foreach (var role in new[] { "Ink", "Muted", "AccentInk", "DangerInk" })
                        Contrast(role, surface);
                foreach (var surface in new[] { "Accent", "PrimaryActionHover", "PrimaryActionPressed" })
                    Contrast("PrimaryInk", surface);
                Contrast("DangerInk", "DangerSoft");
                Contrast("DangerInk", "DangerPressed");
                Contrast("StudioSourceHighlightInk", "StudioSourceHighlight");
                Contrast("ChatScrollThumb", "CardSurface", 3);
                Contrast("ChatScrollThumb", "Page", 3);
                Contrast("ActionDisabledInk", "AccentSoft", 3);

                void Contrast(string ink, string surface, double minimum = 4.5)
                {
                    double a = Brightness(ink), b = Brightness(surface);
                    var ratio = (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
                    Require(ratio >= minimum, $"{variant} {ink}/{surface} contrast {ratio:F2} below {minimum}");
                }
            }
        }
        Console.WriteLine($"Theme contrast passed for {count} light/dark combinations.");
    }
}
