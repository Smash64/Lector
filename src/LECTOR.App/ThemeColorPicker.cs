using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Lector.App;

internal sealed class ThemeColorPicker : UserControl
{
    private readonly Dictionary<string, Button> tiles = [];
    private bool dark;
    internal string SelectedId { get; private set; }
    internal string? CustomBackground { get; private set; }
    internal string? CustomForeground { get; private set; }
    internal event EventHandler? Changed;

    internal ThemeColorPicker(LectorSettings settings)
    {
        SelectedId = ThemeColors.NormalizeId(settings.ThemeColor);
        CustomBackground = ThemeColors.NormalizeHex(settings.CustomThemeBackground);
        CustomForeground = ThemeColors.NormalizeHex(settings.CustomThemeForeground);
        dark = settings.Theme == "dark";
        var grid = new UniformGrid { Columns = 6 };
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(grid);
        foreach (var preset in ThemeColors.Presets)
        {
            var tile = new Button
            {
                Height = 40, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(1, 0, 1, 0),
                Background = Brush(preset.Background), Foreground = Brush(preset.Foreground),
                Tag = preset.Id, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            tile.Click += (_, _) => Choose(preset.Id);
            tiles.Add(preset.Id, tile);
            grid.Children.Add(tile);
        }
        var custom = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
        custom.Click += (_, _) => Choose(ThemeColors.CustomId);
        tiles.Add(ThemeColors.CustomId, custom);
        panel.Children.Add(custom);
        Content = panel;
        Loaded += (_, _) => Localizer.Changed += LanguageChanged;
        Unloaded += (_, _) => Localizer.Changed -= LanguageChanged;
        RefreshTiles();
    }

    internal void SetMode(string? mode)
    {
        dark = mode == "dark";
        RefreshTiles();
    }

    private void LanguageChanged(object? sender, EventArgs args) => RefreshTiles();

    private void Choose(string id)
    {
        if (id == ThemeColors.CustomId)
        {
            var initial = ThemeColors.CustomInput(CustomBackground, CustomForeground);
            var chosen = EditCustom(initial);
            if (chosen is null) return;
            CustomBackground = chosen.Background;
            CustomForeground = chosen.Foreground;
        }
        SelectedId = id;
        RefreshTiles();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshTiles()
    {
        foreach (var preset in ThemeColors.Presets)
        {
            var tile = tiles[preset.Id];
            var selected = !dark && SelectedId == preset.Id;
            var label = Localizer.Text("ThemeColors." + preset.Id);
            tile.Content = label;
            tile.BorderBrush = Brush(selected ? preset.Accent : preset.Outline);
            tile.BorderThickness = new Thickness(selected ? 2 : 1);
            AutomationProperties.SetName(tile, label);
            AutomationProperties.SetItemStatus(tile, selected ? Localizer.Text("Settings.Theme") : "");
        }
        var custom = tiles[ThemeColors.CustomId];
        custom.Content = Localizer.Text("ThemeColors.custom");
        custom.BorderThickness = new Thickness(!dark && SelectedId == ThemeColors.CustomId ? 2 : 1);
    }

    private ThemeSwatch? EditCustom(ThemeSwatch initial)
    {
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = Localizer.Text("ThemeColors.EditCustom"),
            Width = 400, Height = 370, MinWidth = 340, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var background = new TextBox { Text = initial.Background, MaxLength = 7 };
        var foreground = new TextBox { Text = initial.Foreground, MaxLength = 7 };
        var preview = new Border
        {
            Height = 92, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 14, 0, 10),
            Child = new TextBlock { Text = "Aa", FontSize = 28, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var error = new TextBlock { Text = Localizer.Text("ThemeColors.InvalidHex"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        error.SetResourceReference(TextBlock.ForegroundProperty, "DangerInk");
        var apply = new Button { Content = Localizer.Text("ThemeColors.Apply"), IsDefault = true };
        apply.SetResourceReference(StyleProperty, "Primary");
        var cancel = new Button { Content = Localizer.Text("Common.Cancel"), IsCancel = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        var panel = new StackPanel { Margin = new Thickness(20) };
        AddField("ThemeColors.Background", background);
        AddField("ThemeColors.Foreground", foreground);
        panel.Children.Add(preview);
        panel.Children.Add(error);
        panel.Children.Add(actions);
        dialog.Content = panel;
        background.TextChanged += (_, _) => RefreshPreview();
        foreground.TextChanged += (_, _) => RefreshPreview();
        ThemeSwatch? result = null;
        apply.Click += (_, _) =>
        {
            if (ThemeColors.NormalizeHex(background.Text) is not { } page || ThemeColors.NormalizeHex(foreground.Text) is not { } ink) return;
            result = new(page, ink);
            dialog.DialogResult = true;
        };
        RefreshPreview();
        dialog.ShowDialog();
        return result;

        void AddField(string key, TextBox field)
        {
            panel.Children.Add(new TextBlock { Text = Localizer.Text(key), Margin = new Thickness(0, 0, 0, 4) });
            field.Margin = new Thickness(0, 0, 0, 10);
            AutomationProperties.SetName(field, Localizer.Text(key));
            panel.Children.Add(field);
        }

        void RefreshPreview()
        {
            var page = ThemeColors.NormalizeHex(background.Text);
            var ink = ThemeColors.NormalizeHex(foreground.Text);
            apply.IsEnabled = page is not null && ink is not null;
            error.Visibility = apply.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
            if (page is null || ink is null) return;
            var previewColors = ThemeColors.CustomPreview(page, ink);
            preview.Background = Brush(previewColors.Background);
            ((TextBlock)preview.Child).Foreground = Brush(previewColors.Foreground);
        }
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}
