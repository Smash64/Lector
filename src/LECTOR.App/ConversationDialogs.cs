using System.Windows;
using System.Windows.Controls;

namespace Lector.App;

internal static class ConversationDialogs
{
    public static Task RenameAsync(Window owner, ConversationManager manager, Guid? expectedId = null)
    {
        if (!manager.CanManage || (expectedId.HasValue && manager.ActiveId != expectedId))
            return Task.CompletedTask;
        var id = manager.ActiveId;
        var title = Ask(owner, "Chat.Rename", manager.Active?.Title ?? "", multiline: false);
        return title is null || manager.ActiveId != id ? Task.CompletedTask : manager.RenameAsync(title.Trim());
    }

    public static Task RenameCardAsync(Window owner, ConversationManager manager, ConversationRow row)
    {
        if (manager.HasLocalOperation)
            return Task.CompletedTask;

        var title = Ask(owner, "Chat.Rename", row.Conversation.Title, multiline: false);
        return title is null ? Task.CompletedTask : manager.RenameAsync(row.Id, title.Trim());
    }

    public static Task CategorizeCardAsync(Window owner, ConversationManager manager, ConversationRow row, string[] categories)
    {
        if (manager.HasLocalOperation)
            return Task.CompletedTask;

        var editor = new TextBox
        {
            Text = row.Category ?? "",
            MinHeight = 34,
            MaxLength = 180
        };
        if (!ShowEditor(owner, "Main.SetChatCategory", editor, categories))
            return Task.CompletedTask;

        var name = editor.Text.Trim();
        var existing = categories.FirstOrDefault(category =>
            string.Equals(category, name, StringComparison.OrdinalIgnoreCase));
        return manager.SetCategoryAsync(row.Id, existing ?? name);
    }

    public static Task EditAsync(Window owner, ConversationManager manager)
    {
        if (!manager.CanEditLast)
            return Task.CompletedTask;
        var id = manager.ActiveId;
        var text = Ask(owner, "Chat.EditLast", manager.LastUserMessage?.Text ?? "", multiline: true);
        return text is null || manager.ActiveId != id ? Task.CompletedTask : manager.EditLastAsync(text.Trim());
    }

    public static Task DeleteAsync(Window owner, ConversationManager manager)
    {
        var id = manager.ActiveId;
        return manager.CanManage && LocalizedDialog.Confirm(owner, "Chat.Delete", "Chat.ConfirmDelete", destructive: true) &&
            manager.ActiveId == id ? manager.DeleteAsync() : Task.CompletedTask;
    }

    private static string? Ask(Window owner, string label, string initial, bool multiline)
    {
        var editor = new TextBox
        {
            Text = initial, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            AcceptsReturn = multiline, MinHeight = multiline ? 120 : 34,
            MaxHeight = 280, MaxLength = multiline ? 65536 : 180,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        return ShowEditor(owner, label, editor) ? editor.Text : null;
    }

    private static bool ShowEditor(Window owner, string label, TextBox editor, string[]? categoryChoices = null)
    {
        var window = new Window
        {
            Title = Localizer.Text(label), Owner = owner, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new DockPanel { Margin = new Thickness(17) };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        if (categoryChoices is not null)
        {
            var hint = new TextBlock { Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
            hint.SetResourceReference(TextBlock.TextProperty, "Main.ChatCategoryHint");
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(hint, Dock.Top);
            panel.Children.Add(hint);
            if (categoryChoices.Length > 0)
            {
                var picker = new ComboBox
                {
                    ItemsSource = new[] { Localizer.Text("Main.ChooseChatCategory") }.Concat(categoryChoices),
                    SelectedIndex = 0,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                picker.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, "Main.ChooseChatCategory");
                picker.SelectionChanged += (_, _) =>
                {
                    if (picker.SelectedIndex > 0 && picker.SelectedItem is string name)
                        editor.Text = name;
                };
                DockPanel.SetDock(picker, Dock.Top);
                panel.Children.Add(picker);
            }
        }
        editor.SetResourceReference(Control.ForegroundProperty, "Ink");
        editor.SetResourceReference(Control.BackgroundProperty, "CardSurface");
        editor.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, label);
        var cancel = new Button { IsCancel = true };
        cancel.SetResourceReference(ContentControl.ContentProperty, "Chat.Cancel");
        footer.Children.Add(cancel);
        var save = new Button { IsDefault = true, Margin = new Thickness(0) };
        save.SetResourceReference(ContentControl.ContentProperty, "Chat.Save");
        save.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        save.Click += (_, _) => window.DialogResult = true;
        if (categoryChoices is null)
        {
            save.IsEnabled = !string.IsNullOrWhiteSpace(editor.Text);
            editor.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(editor.Text);
        }
        footer.Children.Add(save);
        panel.Children.Add(editor);
        window.Content = panel;
        window.Loaded += (_, _) => { editor.Focus(); editor.SelectAll(); };
        return window.ShowDialog() == true;
    }
}
