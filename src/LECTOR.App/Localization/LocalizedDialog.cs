using System.Windows;
using System.Windows.Controls;

namespace Lector.App;

internal static class LocalizedDialog
{
    public static bool Confirm(Window owner, string titleKey, string messageKey, bool destructive = false) =>
        Choose(owner, titleKey, Localizer.Text(messageKey), destructive, "Common.Confirm", "Common.Cancel") == 0;

    public static void Show(Window owner, string titleKey, string messageKey) =>
        Choose(owner, titleKey, Localizer.Text(messageKey), destructive: false, "Common.Ok");

    public static int? Choose(Window owner, string titleKey, string message, bool destructive, params string[] buttons)
    {
        var dialog = new Window
        {
            Owner = owner, SizeToContent = SizeToContent.Height, Width = 520, MaxWidth = 520,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(Window.TitleProperty, titleKey);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        panel.Children.Add(actions);
        dialog.Content = panel;

        int? choice = null;
        for (var index = 0; index < buttons.Length; index++)
        {
            var option = index;
            var button = new Button
            {
                IsCancel = buttons[index] == "Common.Cancel",
                IsDefault = index == buttons.Length - 1
            };
            button.SetResourceReference(ContentControl.ContentProperty, buttons[index]);
            if (index == 0 && !button.IsCancel)
                button.SetResourceReference(FrameworkElement.StyleProperty, destructive ? "Danger" : "Primary");
            button.Click += (_, _) => { choice = option; dialog.DialogResult = true; };
            actions.Children.Add(button);
        }

        dialog.ShowDialog();
        return choice;
    }
}
