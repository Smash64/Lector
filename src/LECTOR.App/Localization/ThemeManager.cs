using System.Windows;

namespace Lector.App;

internal static class ThemeManager
{
    private static ResourceDictionary? active;
    private static string? activePalette;

    public static string Theme { get; private set; } = "light";

    static ThemeManager()
    {
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast))
                Application.Current?.Dispatcher.InvokeAsync(() => SetTheme(Theme));
        };
    }

    public static void SetTheme(string? theme)
    {
        var next = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";
        var palette = SystemParameters.HighContrast ? "HighContrast" : next == "dark" ? "Dark" : "Light";
        Theme = next;
        if (activePalette == palette)
            return;

        var colors = Localizer.Load($"Themes/{palette}");
        var resources = Application.Current.Resources.MergedDictionaries;
        if (active is null)
            resources.Add(colors);
        else
            resources[resources.IndexOf(active)] = colors;
        active = colors;
        activePalette = palette;
    }
}
