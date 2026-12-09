using System.IO;
using System.Text.Json;

namespace Lector.App;

internal enum AiService { ChatGpt, GeminiCli, DeepSeek, AntigravityCli }

internal sealed record LectorSettings(
    string? Language = null,
    string? InterfaceLanguage = null,
    string? ResponseLanguage = null,
    string? TranslationLanguage = null,
    string Theme = "light",
    string? ModelId = null,
    string? ReasoningEffort = null,
    int ChatFontSize = LectorSettings.DefaultChatFontSize,
    ReadingActionSetting? ExplainAction = null,
    ReadingActionSetting? ExpandAction = null,
    ReadingActionSetting[]? CustomReadingActions = null,
    bool CompactConversationCards = false,
    AiService Service = AiService.ChatGpt,
    string? GeminiPath = null,
    string? GeminiModel = null,
    string? DeepSeekModel = null,
    string? DeepSeekEffort = null,
    string? AntigravityPath = null,
    string? AntigravityModel = null,
    string? AntigravityEffort = null,
    string? OcrLanguage = null,
    string ThemeColor = ThemeColors.DefaultId,
    string? CustomThemeBackground = null,
    string? CustomThemeForeground = null)
{
    internal const int DefaultChatFontSize = 14;
    internal static IReadOnlyList<int> ChatFontSizes { get; } = [12, DefaultChatFontSize, 16, 18, 20, 22, 24, 26, 28];

    internal (string? Model, string? Effort) ActiveModel() => Service switch
    {
        AiService.GeminiCli => (GeminiModel, null),
        AiService.DeepSeek => (DeepSeekModel, DeepSeekEffort),
        AiService.AntigravityCli => (AntigravityModel, AntigravityEffort),
        _ => (ModelId, ReasoningEffort)
    };
}

internal sealed class SettingsStore(string directory)
{
    private readonly string filePath = Path.Combine(directory, "settings.json");

    public LectorSettings Read()
    {
        if (!File.Exists(filePath))
            return new();

        var settings = JsonSerializer.Deserialize<LectorSettings>(File.ReadAllText(filePath)) ?? new();
        return LectorSettings.ChatFontSizes.Contains(settings.ChatFontSize) ? settings
            : settings with { ChatFontSize = LectorSettings.DefaultChatFontSize };
    }

    public void Write(LectorSettings settings)
    {
        Directory.CreateDirectory(directory);
        var pending = filePath + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(settings));
            File.Move(pending, filePath, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
