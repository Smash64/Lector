using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static Lector.App.DesktopUi;

namespace Lector.App;

internal sealed class ReadingActionsWindow : Window
{
    private sealed record ActionFields(Border Card, TextBox Name, TextBox Prompt, ReadingQuickAction? Preset);
    private readonly Workspace workspace;
    private readonly List<ActionFields> fields = [];
    private readonly StackPanel rows = new() { Margin = new Thickness(0, 0, 6, 0), Spacing = 0 };
    private readonly TextBlock notice = DesktopUi.Text(null);
    private readonly Button add;
    private readonly ScrollViewer scroll;
    private bool saved;
    private bool saving;

    internal ReadingActionsWindow(Workspace workspace)
    {
        this.workspace = workspace;
        Title = Localizer.Text("Chat.ReadingActionSettings");
        Width = 555;
        Height = 540;
        MinWidth = 400;
        MinHeight = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(16) };
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Spacing = 0 };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        notice.Classes.Add("muted");
        notice.Margin = new Thickness(0, 0, 0, 8);
        footer.Children.Add(notice);
        var controls = new DockPanel { LastChildFill = false };
        add = Button(Localizer.Text("Chat.ReadingActionAdd"), AddShortcut);
        controls.Children.Add(add);
        var done = Button(Localizer.Text("Chat.ReadingActionDone"), Close, true);
        done.Margin = new Thickness(0);
        DockPanel.SetDock(done, Dock.Right);
        controls.Children.Add(done);
        footer.Children.Add(controls);
        scroll = Scroll(rows);
        root.Children.Add(scroll);
        Content = root;
        foreach (var action in ReadingAction.FromSettings(workspace.Settings))
            AddRow(action.Name, action.Prompt ?? ReadingAction.DefaultPrompt(action.Preset!.Value), action.Preset);
        UpdateLimit();
        Closing += (_, args) =>
        {
            if (saved) return;
            args.Cancel = true;
            if (!saving) _ = SaveAndClose();
        };
    }

    private void AddShortcut()
    {
        if (fields.Count >= 2 + ReadingAction.MaximumCustom) return;
        var added = AddRow("", "", null);
        UpdateLimit();
        Dispatcher.UIThread.Post(() => { scroll.ScrollToEnd(); added.Name.Focus(); }, DispatcherPriority.Loaded);
    }

    private ActionFields AddRow(string name, string prompt, ReadingQuickAction? preset)
    {
        var card = Card(new Panel());
        card.Margin = new Thickness(0, 0, 0, 8);
        card.Padding = new Thickness(12);
        var panel = new StackPanel { Spacing = 0 };
        card.Child = panel;
        var header = new DockPanel();
        if (preset is null)
        {
            var remove = Button("−", () =>
            {
                fields.RemoveAll(row => ReferenceEquals(row.Card, card));
                rows.Children.Remove(card);
                UpdateLimit();
            });
            remove.MinWidth = 31;
            remove.MinHeight = 26;
            remove.Padding = new Thickness(7, 1);
            remove.Margin = new Thickness(6, 0, 0, 0);
            AutomationProperties.SetName(remove, Localizer.Text("Chat.ReadingActionRemove"));
            ToolTip.SetTip(remove, Localizer.Text("Chat.ReadingActionRemove"));
            DockPanel.SetDock(remove, Dock.Right);
            header.Children.Add(remove);
            header.Children.Add(DesktopUi.Text(Localizer.Text("Chat.ReadingActionName")));
        }
        else header.Children.Add(DesktopUi.Text(ReadingAction.DefaultName(preset.Value), 14, true));
        panel.Children.Add(header);
        var nameBox = Input(name);
        nameBox.MaxLength = 40;
        nameBox.Margin = new Thickness(0, 4, 0, 6);
        AutomationProperties.SetName(nameBox, Localizer.Text("Chat.ReadingActionName"));
        panel.Children.Add(nameBox);
        panel.Children.Add(DesktopUi.Text(Localizer.Text("Chat.ReadingActionPrompt")));
        var promptBox = Input(prompt, multi: true);
        promptBox.MinHeight = 76;
        promptBox.MaxHeight = 130;
        promptBox.VerticalContentAlignment = VerticalAlignment.Top;
        promptBox.Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetName(promptBox, Localizer.Text("Chat.ReadingActionPrompt"));
        panel.Children.Add(promptBox);
        var row = new ActionFields(card, nameBox, promptBox, preset);
        fields.Add(row);
        rows.Children.Add(card);
        return row;
    }

    private void UpdateLimit()
    {
        add.IsEnabled = fields.Count < 2 + ReadingAction.MaximumCustom;
        notice.Text = Localizer.Text("Chat.ReadingActionLimit");
    }

    private async Task SaveAndClose()
    {
        var custom = new List<ReadingActionSetting>();
        foreach (var row in fields.Skip(2))
        {
            var name = row.Name.Text?.Trim() ?? "";
            var prompt = row.Prompt.Text?.Trim() ?? "";
            if (name.Length == 0 || prompt.Length == 0)
            {
                notice.Text = Localizer.Text("Chat.ReadingActionIncomplete");
                (name.Length == 0 ? row.Name : row.Prompt).Focus();
                return;
            }
            custom.Add(new ReadingActionSetting(name, prompt));
        }
        saving = true;
        try
        {
            await workspace.ApplySettingsAsync(workspace.Settings with
            {
                ExplainAction = ReadPreset(fields[0]), ExpandAction = ReadPreset(fields[1]),
                CustomReadingActions = custom.Count == 0 ? null : custom.ToArray()
            });
            saved = true;
            Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notice.Text = Localizer.Text("Settings.SaveFailed");
        }
        finally { saving = false; }
    }

    private static ReadingActionSetting? ReadPreset(ActionFields row)
    {
        var preset = row.Preset!.Value;
        var name = row.Name.Text?.Trim() ?? "";
        var prompt = row.Prompt.Text?.Trim() ?? "";
        var customName = name.Length != 0 && name != ReadingAction.DefaultName(preset) ? name : null;
        var customPrompt = prompt.Length != 0 && prompt != ReadingAction.DefaultPrompt(preset) ? prompt : null;
        return customName is null && customPrompt is null ? null : new(customName, customPrompt);
    }
}
