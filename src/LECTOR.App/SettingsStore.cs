using System.IO;
using System.Text.Json;

namespace Lector.App;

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
    bool CompactConversationCards = false)
{
    internal const int DefaultChatFontSize = 14;
    internal static IReadOnlyList<int> ChatFontSizes { get; } = [12, DefaultChatFontSize, 16, 18, 20, 22, 24, 26, 28];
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
