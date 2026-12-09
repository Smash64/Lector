using System.Globalization;
using System.Xml.Linq;

namespace Lector.App;

internal static class Localizer
{
    private static Dictionary<string, string> strings = new();
    public static event EventHandler? Changed;
    public static string Language { get; private set; } = "en";
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(Language);

    internal static void SetLanguage(string? code)
    {
        var next = (code ?? CultureInfo.CurrentUICulture.Name).ToLowerInvariant() switch
        {
            "zh" or "zh-hans" or "zh-cn" or "zh-sg" => "zh-Hans",
            var value when value.StartsWith("fr", StringComparison.Ordinal) => "fr",
            _ => "en"
        };
        var loaded = new Dictionary<string, string>(StringComparer.Ordinal);
        Load("en");
        if (next != "en") Load(next);
        strings = loaded;
        Language = next;
        Override("Ai.GeminiHelp",
            "Install Gemini CLI and Node.js. Choose an executable path or use the standard Homebrew or npm installation, then configure GEMINI_API_KEY or a saved key.",
            "安装 Gemini CLI 和 Node.js。可选择可执行文件路径，或使用 Homebrew、npm 的标准安装位置，再配置 GEMINI_API_KEY 或保存的密钥。",
            "Installez Gemini CLI et Node.js, puis configurez GEMINI_API_KEY ou une clé enregistrée.");
        Override("Ai.AntigravityHelp",
            "Install Antigravity CLI and sign in with agy in Terminal. LECTOR can find it on PATH, Homebrew or ~/.antigravity/bin.",
            "安装 Antigravity CLI 并在终端运行 agy 登录。LECTOR 会从 PATH、Homebrew 和 ~/.antigravity/bin 查找程序。",
            "Installez Antigravity CLI et connectez-vous avec agy dans le Terminal.");
        Override("Ai.KeyStored", "An API key is saved in macOS Keychain.", "API 密钥已保存在 macOS 钥匙串中。", "Une clé API est enregistrée dans le trousseau macOS.");
        Changed?.Invoke(null, EventArgs.Empty);

        void Override(string key, string en, string zh, string fr) => strings[key] = Mac(en, zh, fr);

        void Load(string language)
        {
            var assembly = typeof(Localizer).Assembly;
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            foreach (var name in assembly.GetManifestResourceNames().Where(name =>
                name.StartsWith("LECTOR.Localization.", StringComparison.Ordinal) && name.EndsWith($".{language}.xaml", StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                foreach (var entry in XDocument.Load(stream).Root!.Elements())
                    if (entry.Attribute(xaml + "Key") is { } key) loaded[key.Value] = entry.Value;
            }
        }
    }

    public static string Text(string key, params object?[] args)
    {
        var format = strings.GetValueOrDefault(key, key);
        return args.Length == 0 ? format : string.Format(Culture, format, args);
    }

    internal static string Mac(string en, string zh, string fr) => Language switch
    {
        "zh-Hans" => zh,
        "fr" => fr,
        _ => en
    };
}
