using System.Globalization;
using System.Windows;

namespace Lector.App;

internal static class Localizer
{
    private static readonly List<string> dictionaryPrefixes = ["Localization/Strings"];
    private static ResourceDictionary? active;

    public static event EventHandler? Changed;
    public static string Language { get; private set; } = "en";
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(Language);

    public static string Text(string key, params object?[] args)
    {
        var format = Application.Current?.TryFindResource(key) as string ?? key;
        return args.Length == 0 ? format : string.Format(Culture, format, args);
    }

    public static void RegisterDictionaries(string prefix)
    {
        if (dictionaryPrefixes.Contains(prefix, StringComparer.Ordinal))
            return;

        dictionaryPrefixes.Add(prefix);
        if (active is not null)
            ApplyDictionaries(Language);
    }

    public static void SetLanguage(string? code)
    {
        var next = (code ?? CultureInfo.CurrentUICulture.Name).ToLowerInvariant() switch
        {
            "zh" or "zh-hans" or "zh-cn" or "zh-sg" => "zh-Hans",
            var value when value == "fr" || value.StartsWith("fr-", StringComparison.Ordinal) => "fr",
            _ => "en"
        };
        if (Language == next && active is not null)
            return;

        ApplyDictionaries(next);
    }

    public static string? EngineLabel(string? engine) => engine switch
    {
        "Windows OCR" => Text("Capture.Engine.Ocr"),
        "Windows UI Automation" => Text("Capture.Engine.Uia"),
        _ => engine
    };

    internal static ResourceDictionary Load(string path) => new()
    {
        Source = new Uri($"/LECTOR;component/{path}.xaml", UriKind.Relative)
    };

    private static void ApplyDictionaries(string language)
    {
        var translations = new ResourceDictionary();
        foreach (var prefix in dictionaryPrefixes)
            translations.MergedDictionaries.Add(Load($"{prefix}.en"));
        if (language != "en")
        {
            foreach (var prefix in dictionaryPrefixes)
                translations.MergedDictionaries.Add(Load($"{prefix}.{language}"));
        }

        var resources = Application.Current.Resources.MergedDictionaries;
        if (active is null)
            resources.Add(translations);
        else
            resources[resources.IndexOf(active)] = translations;
        active = translations;
        Language = language;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
