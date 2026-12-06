namespace Lector.App;

internal enum ReadingQuickAction { Explain, Expand }

internal sealed record ReadingActionSetting(string? Name, string? Prompt);

internal sealed record ReadingAction(string Name, string? Prompt, ReadingQuickAction? Preset)
{
    internal const int MaximumCustom = 4;

    internal static IReadOnlyList<ReadingAction> FromSettings(LectorSettings settings)
    {
        var actions = new List<ReadingAction>
        {
            BuiltIn(ReadingQuickAction.Explain, settings.ExplainAction),
            BuiltIn(ReadingQuickAction.Expand, settings.ExpandAction)
        };
        actions.AddRange((settings.CustomReadingActions ?? [])
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.Prompt))
            .Take(MaximumCustom).Select(item => new ReadingAction(item.Name!.Trim(), item.Prompt!.Trim(), null)));
        return actions;
    }

    internal static string DefaultName(ReadingQuickAction preset) =>
        Localizer.Text(preset == ReadingQuickAction.Explain ? "Chat.ReadingExplain" : "Chat.ReadingExpand");

    internal static string DefaultPrompt(ReadingQuickAction preset, bool hasImage = false) =>
        Localizer.Text((preset, hasImage) switch
        {
            (ReadingQuickAction.Explain, true) => "Chat.ExplainImagePrompt",
            (ReadingQuickAction.Expand, true) => "Chat.ExpandImagePrompt",
            (ReadingQuickAction.Explain, false) => "Chat.ExplainPrompt",
            _ => "Chat.ExpandPrompt"
        });

    internal string Hint => Prompt ?? Localizer.Text(Preset == ReadingQuickAction.Explain
        ? "Chat.ReadingExplainHint" : "Chat.ReadingExpandHint");

    private static ReadingAction BuiltIn(ReadingQuickAction preset, ReadingActionSetting? settings) =>
        new(string.IsNullOrWhiteSpace(settings?.Name) ? DefaultName(preset) : settings.Name.Trim(),
            string.IsNullOrWhiteSpace(settings?.Prompt) ? null : settings.Prompt.Trim(), preset);
}
