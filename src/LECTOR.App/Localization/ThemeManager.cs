using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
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
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ApplyCaption((Window)sender)));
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

        // Publish one complete dictionary. A compiled base dictionary can still
        // hold deferred resource entries from a different palette.
        ResourceDictionary colors;
        if (palette == "Light" && ThemeColor != ThemeColors.DefaultId)
        {
            colors = new ResourceDictionary();
            foreach (var (key, value) in ThemeColors.ResolveDay(ThemeColor, CustomBackground, CustomForeground))
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
                brush.Freeze();
                colors[key] = brush;
            }
            colors[SystemColors.WindowBrushKey] = colors["CardSurface"];
            colors[SystemColors.WindowTextBrushKey] = colors["Ink"];
            colors[SystemColors.ControlBrushKey] = colors["ControlSurface"];
            colors[SystemColors.ControlTextBrushKey] = colors["Ink"];
            colors[SystemColors.HighlightBrushKey] = colors["Accent"];
            colors[SystemColors.HighlightTextBrushKey] = colors["PrimaryInk"];
        }
        else colors = Localizer.Load($"Themes/{palette}");
        var resources = Application.Current.Resources.MergedDictionaries;
        if (active is null) resources.Add(colors);
        else resources[resources.IndexOf(active)] = colors;
        active = colors;
        activePalette = cacheKey;
        foreach (Window window in Application.Current.Windows)
            ApplyCaption(window);
    }

    private static void ApplyCaption(Window window)
    {
        if (window.WindowStyle == WindowStyle.None || PresentationSource.FromVisual(window) is not HwndSource source)
            return;
        if (source.CompositionTarget is { } target && active?["Page"] is SolidColorBrush page)
            target.BackgroundColor = page.Color;
        // Native title bars are outside the WPF resource tree.
        var system = SystemParameters.HighContrast;
        DwmSetWindowAttribute(source.Handle, 20, !system && Theme == "dark" ? 1 : 0, sizeof(int));
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        DwmSetWindowAttribute(source.Handle, 35, CaptionColor("CardSurface"), sizeof(int));
        DwmSetWindowAttribute(source.Handle, 36, CaptionColor("Ink"), sizeof(int));

        int CaptionColor(string key)
        {
            if (system || active?[key] is not SolidColorBrush brush) return -1;
            var c = brush.Color;
            return c.R | (c.G << 8) | (c.B << 16);
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);
}
