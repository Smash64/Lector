using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Lector.App;

internal sealed class ReadingActionsWindow : Window
{
    private sealed record ActionFields(Border Card, TextBox Name, TextBox Prompt, ReadingQuickAction? Preset);

    public ReadingActionsWindow(LectorSettings current, SettingsStore store)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(TitleProperty, "Chat.ReadingActionSettings");
        Width = 555;
        Height = 540;
        MinWidth = 400;
        MinHeight = 360;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(16) };
        Content = root;
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var message = Label("Chat.ReadingActionLimit");
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 0, 0, 8);
        message.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        footer.Children.Add(message);
        var controls = new DockPanel { LastChildFill = false };
        footer.Children.Add(controls);
        var add = ActionButton("Chat.ReadingActionAdd");
        controls.Children.Add(add);
        var done = ActionButton("Chat.ReadingActionDone");
        done.Margin = new Thickness(0);
        done.SetResourceReference(StyleProperty, "Primary");
        done.Click += (_, _) => Close();
        DockPanel.SetDock(done, Dock.Right);
        controls.Children.Add(done);

        var rows = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(scroll);
        var fields = new List<ActionFields>();

        foreach (var action in ReadingAction.FromSettings(current))
            AddRow(action.Name, action.Prompt ?? ReadingAction.DefaultPrompt(action.Preset!.Value), action.Preset);
        UpdateLimit();

        add.Click += (_, _) =>
        {
            if (fields.Count >= 2 + ReadingAction.MaximumCustom)
                return;
            var row = AddRow("", "", null);
            UpdateLimit();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                scroll.ScrollToEnd();
                row.Name.Focus();
            }));
        };

        Closing += (_, e) =>
        {
            var extras = new List<ReadingActionSetting>();
            foreach (var row in fields.Skip(2))
            {
                var name = row.Name.Text.Trim();
                var prompt = row.Prompt.Text.Trim();
                if (name.Length == 0 || prompt.Length == 0)
                {
                    message.SetResourceReference(TextBlock.TextProperty, "Chat.ReadingActionIncomplete");
                    e.Cancel = true;
                    (name.Length == 0 ? row.Name : row.Prompt).Focus();
                    return;
                }
                extras.Add(new ReadingActionSetting(name, prompt));
            }

            var settings = current with
            {
                ExplainAction = ReadPreset(fields[0]),
                ExpandAction = ReadPreset(fields[1]),
                CustomReadingActions = extras.Count > 0 ? extras.ToArray() : null
            };
            if (settings.ExplainAction == current.ExplainAction && settings.ExpandAction == current.ExpandAction &&
                extras.SequenceEqual(current.CustomReadingActions ?? []))
                return;
            try { store.Write(settings); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                message.SetResourceReference(TextBlock.TextProperty, "Settings.SaveFailed");
                e.Cancel = true;
            }
        };

        ActionFields AddRow(string name, string prompt, ReadingQuickAction? preset)
        {
            var card = new Border { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(12) };
            card.SetResourceReference(StyleProperty, "Card");
            var panel = new StackPanel();
            card.Child = panel;

            var header = new DockPanel();
            panel.Children.Add(header);
            if (preset is null)
            {
                var remove = new Button { Content = "−" };
                remove.MinWidth = 31;
                remove.MinHeight = 26;
                remove.Padding = new Thickness(7, 1, 7, 1);
                remove.Margin = new Thickness(6, 0, 0, 0);
                remove.SetResourceReference(ToolTipProperty, "Chat.ReadingActionRemove");
                remove.SetResourceReference(AutomationProperties.NameProperty, "Chat.ReadingActionRemove");
                remove.Click += (_, _) =>
                {
                    fields.RemoveAll(row => ReferenceEquals(row.Card, card));
                    rows.Children.Remove(card);
                    UpdateLimit();
                };
                DockPanel.SetDock(remove, Dock.Right);
                header.Children.Add(remove);
                header.Children.Add(Label("Chat.ReadingActionName"));
            }
            else
            {
                header.Children.Add(new TextBlock
                {
                    Text = ReadingAction.DefaultName(preset.Value), FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var nameBox = new TextBox { Text = name, MaxLength = 40, Margin = new Thickness(0, 4, 0, 6) };
            nameBox.SetResourceReference(AutomationProperties.NameProperty, "Chat.ReadingActionName");
            panel.Children.Add(nameBox);
            panel.Children.Add(Label("Chat.ReadingActionPrompt"));
            var promptBox = new TextBox
            {
                Text = prompt, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 76,
                MaxHeight = 130, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 4, 0, 0)
            };
            promptBox.SetResourceReference(AutomationProperties.NameProperty, "Chat.ReadingActionPrompt");
            panel.Children.Add(promptBox);

            var row = new ActionFields(card, nameBox, promptBox, preset);
            fields.Add(row);
            rows.Children.Add(card);
            return row;
        }

        void UpdateLimit()
        {
            add.IsEnabled = fields.Count < 2 + ReadingAction.MaximumCustom;
            message.SetResourceReference(TextBlock.TextProperty, "Chat.ReadingActionLimit");
        }
    }

    private static ReadingActionSetting? ReadPreset(ActionFields row)
    {
        var preset = row.Preset!.Value;
        var name = row.Name.Text.Trim();
        var prompt = row.Prompt.Text.Trim();
        var customName = name.Length > 0 && name != ReadingAction.DefaultName(preset) ? name : null;
        var customPrompt = prompt.Length > 0 && prompt != ReadingAction.DefaultPrompt(preset) ? prompt : null;
        return customName is null && customPrompt is null ? null : new(customName, customPrompt);
    }

    private static TextBlock Label(string key)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.TextProperty, key);
        return label;
    }

    private static Button ActionButton(string key)
    {
        var button = new Button();
        button.SetResourceReference(ContentControl.ContentProperty, key);
        return button;
    }
}
