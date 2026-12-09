using System.Windows;
using System.Windows.Media;

namespace Lector.App;

internal static class ThemeManager
{
    private static ResourceDictionary? active;
    private static string? activePalette;

    public static string Theme { get; private set; } = "light";
    internal static string ThemeColor { get; private set; } = ThemeColors.DefaultId;
    internal static string? CustomBackground { get; private set; }
    internal static string? CustomForeground { get; private set; }

    static ThemeManager()
    {
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast))
                Application.Current?.Dispatcher.InvokeAsync(() => SetTheme(Theme));
        };
    }

    public static void SetTheme(string? theme) => SetTheme(theme, ThemeColor, CustomBackground, CustomForeground);

    internal static void SetTheme(string? theme, string? color, string? background, string? foreground)
    {
        Theme = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";
        ThemeColor = ThemeColors.NormalizeId(color);
        CustomBackground = ThemeColors.NormalizeHex(background);
        CustomForeground = ThemeColors.NormalizeHex(foreground);
        var palette = SystemParameters.HighContrast ? "HighContrast" : Theme == "dark" ? "Dark" : "Light";
        var cacheKey = string.Join('|', palette, ThemeColor, CustomBackground, CustomForeground);
        if (activePalette == cacheKey) return;

        var colors = Localizer.Load($"Themes/{palette}");
        if (!SystemParameters.HighContrast)
        {
            foreach (var (key, value) in ThemeColors.Resolve(ThemeColor, Theme == "dark", CustomBackground, CustomForeground))
                colors[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
            if (ThemeColor != ThemeColors.DefaultId)
            {
                colors[SystemColors.WindowBrushKey] = colors["CardSurface"];
                colors[SystemColors.WindowTextBrushKey] = colors["Ink"];
                colors[SystemColors.ControlBrushKey] = colors["ControlSurface"];
                colors[SystemColors.ControlTextBrushKey] = colors["Ink"];
                colors[SystemColors.HighlightBrushKey] = colors["Accent"];
                colors[SystemColors.HighlightTextBrushKey] = colors["PrimaryInk"];
            }
        }
        var resources = Application.Current.Resources.MergedDictionaries;
        if (active is null) resources.Add(colors);
        else resources[resources.IndexOf(active)] = colors;
        active = colors;
        activePalette = cacheKey;
    }
}
