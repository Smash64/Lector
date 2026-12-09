using System.Globalization;

namespace Lector.App;

internal sealed record ThemeColorPreset(string Id, string Background, string Foreground, string Accent,
    string DarkBackground, string DarkForeground, string DarkAccent);

internal sealed record ThemeSwatch(string Background, string Foreground);

internal static class ThemeColors
{
    internal const string DefaultId = "default";
    internal const string CustomId = "custom";

    internal static IReadOnlyList<ThemeColorPreset> Presets { get; } =
    [
        new("default", "#FFFFFF", "#202A28", "#397D68", "#1C2421", "#EDF3EF", "#6BB397"),
        new("gray", "#E2E2E2", "#292929", "#565656", "#242424", "#E5E5E5", "#B5B5B5"),
        new("sepia", "#F2E9CF", "#5A4938", "#887044", "#282319", "#E6DDC7", "#C7AD75"),
        new("grass", "#D8DFC1", "#29321D", "#586E3E", "#22291E", "#D7E1C6", "#A5BD86"),
        new("pink", "#F1D2D7", "#56261D", "#955868", "#2E2228", "#E9D0D5", "#D69AA9"),
        new("sky", "#D0E0F6", "#293247", "#496D98", "#202838", "#D1DEF3", "#9BBFEA"),
        new("daylight", "#FFF8E5", "#58747D", "#487985", "#242720", "#E5E7D0", "#A2C1BD"),
        new("warm", "#FFF3C4", "#45403A", "#8E702B", "#2F281B", "#EEE1B6", "#D9BB70"),
        new("arctic", "#EDF0F6", "#343A46", "#626F88", "#242936", "#E0E5EF", "#ADBBD6"),
        new("contrast", "#FFFFFF", "#000000", "#181818", "#080808", "#FAFAFA", "#FFFFFF"),
        new("sunset", "#FFF7F0", "#4D382B", "#8C6048", "#2E241F", "#F0DFD2", "#D3AA8D")
    ];

    internal static string NormalizeId(string? id) =>
        id == CustomId || Presets.Any(preset => preset.Id == id) ? id! : DefaultId;

    internal static string? NormalizeHex(string? input)
    {
        var text = input?.Trim();
        if (text?.StartsWith('#') == true) text = text[1..];
        if (text is null || text.Length is not (3 or 6) || !text.All(Uri.IsHexDigit)) return null;
        if (text.Length == 3) text = string.Concat(text.Select(character => new string(character, 2)));
        return "#" + text.ToUpperInvariant();
    }

    internal static ThemeSwatch Preview(string? id, bool dark, string? background = null, string? foreground = null)
    {
        id = NormalizeId(id);
        if (id == CustomId) return new(NormalizeHex(background) ?? "#F2E9CF", NormalizeHex(foreground) ?? "#5A4938");
        var preset = Presets.First(preset => preset.Id == id);
        return dark ? new(preset.DarkBackground, preset.DarkForeground) : new(preset.Background, preset.Foreground);
    }

    internal static IReadOnlyDictionary<string, string> Resolve(string? id, bool dark, string? background = null, string? foreground = null)
    {
        id = NormalizeId(id);
        if (id == DefaultId) return new Dictionary<string, string>();
        var swatch = Preview(id, dark, background, foreground);
        var page = swatch.Background;
        var ink = swatch.Foreground;
        var isDark = Luminance(page) < 0.2;
        var surface = Mix(page, "#FFFFFF", isDark ? 0.045 : 0.34);
        var preset = Presets.FirstOrDefault(preset => preset.Id == id);
        var accent = preset is null ? ink : dark ? preset.DarkAccent : preset.Accent;
        var danger = isDark ? "#FFB7AE" : "#9C3731";
        return new Dictionary<string, string>
        {
            ["Page"] = page,
            ["Ink"] = ink,
            ["Muted"] = Mix(ink, page, 0.28),
            ["Line"] = Mix(page, ink, 0.2),
            ["Accent"] = accent,
            ["AccentSoft"] = Mix(page, accent, isDark ? 0.21 : 0.12),
            ["PrimaryInk"] = Luminance(accent) > 0.179 ? "#000000" : "#FFFFFF",
            ["StudioSourceHighlight"] = Mix(page, accent, isDark ? 0.38 : 0.28),
            ["StudioSourceHighlightInk"] = ink,
            ["CardSurface"] = surface,
            ["Sidebar"] = Mix(page, accent, 0.055),
            ["ControlSurface"] = Mix(page, "#FFFFFF", isDark ? 0.065 : 0.18),
            ["ActionPressed"] = Mix(page, accent, isDark ? 0.33 : 0.23),
            ["ActionDisabledInk"] = Mix(ink, page, 0.46),
            ["PrimaryActionHover"] = Mix(accent, ink, 0.12),
            ["PrimaryActionPressed"] = Mix(accent, ink, 0.24),
            ["DangerInk"] = danger,
            ["DangerLine"] = Mix(page, danger, 0.35),
            ["DangerSoft"] = Mix(page, danger, 0.1),
            ["DangerPressed"] = Mix(page, danger, 0.2),
            ["ToolbarSurface"] = Mix(page, accent, 0.055),
            ["ChatScrollThumb"] = Mix(page, ink, 0.48),
            ["ChatScrollThumbActive"] = Mix(page, ink, 0.72)
        };
    }

    private static string Mix(string first, string second, double amount)
    {
        var a = Channels(first);
        var b = Channels(second);
        return $"#{Blend(a.R, b.R):X2}{Blend(a.G, b.G):X2}{Blend(a.B, b.B):X2}";
        int Blend(int x, int y) => (int)Math.Round(x + (y - x) * amount);
    }

    private static (int R, int G, int B) Channels(string hex) =>
        (int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
         int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
         int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));

    private static double Luminance(string hex)
    {
        var (r, g, b) = Channels(hex);
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
        static double Linear(int value)
        {
            var channel = value / 255d;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
    }
}
