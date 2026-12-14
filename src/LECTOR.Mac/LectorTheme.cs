using System.Xml.Linq;
using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;

namespace Lector.App;

internal static class LectorTheme
{
    internal static string CurrentColor { get; private set; } = ThemeColors.DefaultId;
    internal static string? CustomBackground { get; private set; }
    internal static string? CustomForeground { get; private set; }
    internal static void Load(Application application)
    {
        application.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        application.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://LECTOR/LectorTheme.axaml")));
        Apply("light");
    }

    internal static void Apply(string? theme) => Apply(theme, CurrentColor, CustomBackground, CustomForeground);

    internal static void Apply(string? theme, string? color, string? background, string? foreground)
    {
        CurrentColor = ThemeColors.NormalizeId(color);
        CustomBackground = ThemeColors.NormalizeHex(background);
        CustomForeground = ThemeColors.NormalizeHex(foreground);
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = theme switch
        {
            "dark" or "high-contrast" => ThemeVariant.Dark,
            "light" => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        var selected = theme is "dark" or "high-contrast" || (theme != "light" &&
            app.ActualThemeVariant == ThemeVariant.Dark) ? "Dark" : "Light";

        var colors = selected == "Dark" || CurrentColor == ThemeColors.DefaultId
            ? ReadBasePalette(selected)
            : ThemeColors.ResolveDay(CurrentColor, CustomBackground, CustomForeground);
        foreach (var (key, value) in colors)
        {
            var next = Color.Parse(value);
            if (app.Resources.TryGetValue(key, out var old) && old is ISolidColorBrush brush && brush.Color == next)
                continue;
            app.Resources[key] = new SolidColorBrush(next);
        }
        ApplyAccessibility(app, theme);
    }

    private static IReadOnlyDictionary<string, string> ReadBasePalette(string selected)
    {
        var palette = new Dictionary<string, string>();
        using var stream = typeof(LectorTheme).Assembly.GetManifestResourceStream($"LECTOR.Themes.{selected}.xaml")!;
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var brush in XDocument.Load(stream).Root!.Elements().Where(element => element.Name.LocalName == "SolidColorBrush"))
        {
            var key = brush.Attribute(xaml + "Key")?.Value;
            var brushColor = brush.Attribute("Color")?.Value;
            if (key is null || brushColor is null || key.StartsWith('{') || brushColor.StartsWith('{')) continue;
            palette[key] = brushColor;
        }
        return palette;
    }

    private static void ApplyAccessibility(Application app, string? theme)
    {
        if (theme == "high-contrast")
        {
            foreach (var key in new[] { "Page", "CardSurface", "ControlSurface", "Sidebar", "ToolbarSurface", "DangerSoft", "DangerPressed", "ActionPressed", "HoverSurface", "StudioSourceHighlightInk" })
                app.Resources[key] = Brushes.Black;
            foreach (var key in new[] { "Ink", "AccentInk", "Muted", "Line", "DangerInk", "DangerLine", "RailMain", "RailSubordinate", "RailCoordinate", "RailOther", "ChatScrollThumb", "ChatScrollThumbActive" })
                app.Resources[key] = Brushes.White;
            foreach (var key in new[] { "Accent", "PrimaryActionHover", "PrimaryActionPressed", "StudioSourceHighlight" })
                app.Resources[key] = Brushes.Yellow;
            app.Resources["PrimaryInk"] = Brushes.Black;
            app.Resources["AccentSoft"] = new SolidColorBrush(Color.Parse("#303030"));
        }
        app.Resources["SystemAccentColor"] = ((ISolidColorBrush)app.Resources["Accent"]!).Color;
    }
}
