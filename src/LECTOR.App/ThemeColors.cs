using System.Globalization;

namespace Lector.App;

internal sealed record ThemeColorPreset(string Id, string Background, string Foreground, string Accent, string? Paper = null)
{
    internal string Outline => ThemeColors.Mix(Background, Foreground, .20);
}

internal sealed record ThemeSwatch(string Background, string Foreground);

internal static class ThemeColors
{
    internal const string DefaultId = "mist";
    internal const string CustomId = "custom";

    // Verso MainWindow.Themes: daylight choices, in the original display order.
    internal static IReadOnlyList<ThemeColorPreset> Presets { get; } =
    [
        new("mist", "#F6F3FC", "#29233A", "#6848A0", "#FFFEFC"),
        new("green", "#F5F6F2", "#202A28", "#397D68", "#FFFFFF"),
        new("gray", "#E2E2E2", "#292929", "#565656"),
        new("sepia", "#F2E9CF", "#5A4938", "#887044"),
        new("grass", "#D8DFC1", "#29321D", "#586E3E"),
        new("pink", "#F1D2D7", "#56261D", "#955868"),
        new("sky", "#D0E0F6", "#293247", "#496D98"),
        new("daylight", "#FFF8E5", "#354B52", "#487985"),
        new("warm", "#FFF3C4", "#45403A", "#8E702B"),
        new("arctic", "#EDF0F6", "#343A46", "#626F88"),
        new("contrast", "#FFFFFF", "#000000", "#181818", "#FFFFFF"),
        new("sunset", "#FFF7F0", "#4D382B", "#8C6048")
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

    // The night reader is a single palette, independent of the saved daytime
    // choice. Both platforms load Dark.xaml and Light.xaml for night and mist.
    internal static ThemeSwatch CustomInput(string? background, string? foreground) =>
        new(NormalizeHex(background) ?? "#F2E9CF", NormalizeHex(foreground) ?? "#5A4938");

    internal static ThemeSwatch CustomPreview(string? background, string? foreground)
    {
        var (page, ink) = CustomInput(background, foreground);
        if (Luminance(page) < .18) (page, ink) = (ink, page);
        page = Readable(page, "#000000", "#FFFFFF", 11.8);
        return new(page, Readable(ink, page, "#000000", 7));
    }

    internal static IReadOnlyDictionary<string, string> ResolveDay(string? id, string? background, string? foreground)
    {
        id = NormalizeId(id);
        var preset = Presets.FirstOrDefault(p => p.Id == id);
        var (page, ink) = preset is null ? CustomPreview(background, foreground)
            : new ThemeSwatch(preset.Background, preset.Foreground);
        var accent = preset?.Accent ?? ink;
        var paper = preset?.Paper ?? Mix(page, "#FFFFFF", .50);
        var hover = Mix(paper, accent, .22);
        var selection = Mix(paper, accent, .14);
        var primaryInk = Luminance(accent) > .1791287847 ? "#000000" : "#FFFFFF";
        var pressed = Mix(paper, accent, .25);
        var limit = new[] { page, hover, pressed, selection }.MinBy(Luminance)!;
        var warning = "#8B433E";
        var dangerPressed = Mix(paper, warning, .14);
        var side = id == "mist" ? "#FAF9FC" : Mix(paper, accent, .035);
        var highlight = id == "contrast" ? "#E0E0E0" : "#BCE4D1";
        string Rail(string hue) => id is "gray" or "contrast" ? accent : Readable(Mix(hue, accent, .32), limit, "#000000", 3.05);

        return new Dictionary<string, string>
        {
            ["Page"] = page, ["CardSurface"] = paper, ["ControlSurface"] = paper,
            ["Sidebar"] = side, ["ToolbarSurface"] = Mix(paper, accent, .05),
            ["Line"] = Mix(paper, ink, .19), ["Ink"] = ink,
            ["Accent"] = accent, ["PrimaryInk"] = primaryInk,
            ["AccentSoft"] = selection, ["HoverSurface"] = hover, ["ActionPressed"] = pressed,
            // Small type also occurs on tinted cards in LECTOR. Keep the original
            // fill and adjust only the ink if a role would lose contrast.
            ["AccentInk"] = Readable(accent, limit, "#000000", 4.55),
            ["Muted"] = Readable(Mix(ink, paper, .22), limit, "#000000", 4.55),
            ["ActionDisabledInk"] = Readable(Mix(ink, page, .49), limit, "#000000", 3.0),
            ["PrimaryActionHover"] = Mix(accent, primaryInk == "#FFFFFF" ? "#000000" : "#FFFFFF", .06),
            ["PrimaryActionPressed"] = Mix(accent, primaryInk == "#FFFFFF" ? "#000000" : "#FFFFFF", .12),
            ["StudioSourceHighlight"] = highlight,
            ["StudioSourceHighlightInk"] = Readable(ink, highlight, "#000000", 4.55),
            ["DangerInk"] = Readable(warning, Luminance(limit) < Luminance(dangerPressed) ? limit : dangerPressed, "#000000", 4.55),
            ["DangerLine"] = Mix(paper, warning, .38), ["DangerSoft"] = Mix(paper, warning, .08),
            ["DangerPressed"] = dangerPressed,
            ["ChatScrollThumb"] = Readable(Mix(paper, ink, .42), page, "#000000", 3.05),
            ["ChatScrollThumbActive"] = Mix(paper, ink, .69),
            ["RailMain"] = Rail("#4C7294"), ["RailSubordinate"] = Rail("#357D65"),
            ["RailCoordinate"] = Rail("#407A83"), ["RailOther"] = Rail("#707F8F")
        };
    }

    private static string Readable(string color, string surface, string pole, double minimum)
    {
        var baseLight = Luminance(surface) + 0.05;
        bool Passes(string value)
        {
            var light = Luminance(value) + 0.05;
            return pole == "#FFFFFF" ? light >= baseLight * minimum : baseLight >= light * minimum;
        }

        if (Passes(color)) return color;
        double low = 0, high = 1;
        for (var step = 0; step < 9; step++)
        {
            var mid = (low + high) / 2;
            if (Passes(Mix(color, pole, mid))) high = mid;
            else low = mid;
        }
        return Mix(color, pole, high);
    }

    internal static string Mix(string first, string second, double amount)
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
