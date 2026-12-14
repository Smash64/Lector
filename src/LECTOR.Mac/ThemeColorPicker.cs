using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;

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
        Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://LECTOR/ThemeColorPickerStyles.axaml")));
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
            tile.Classes.Add("theme-color");
            tile.Click += async (_, _) => await Choose(preset.Id);
            tiles.Add(preset.Id, tile);
            grid.Children.Add(tile);
        }
        var custom = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
        custom.Click += async (_, _) => await Choose(ThemeColors.CustomId);
        tiles.Add(ThemeColors.CustomId, custom);
        panel.Children.Add(custom);
        Content = panel;
        AttachedToVisualTree += (_, _) => Localizer.Changed += LanguageChanged;
        DetachedFromVisualTree += (_, _) => Localizer.Changed -= LanguageChanged;
        RefreshTiles();
    }

    internal void SetMode(string? mode)
    {
        dark = mode == "dark";
        RefreshTiles();
    }

    private void LanguageChanged(object? sender, EventArgs args) => RefreshTiles();

    private async Task Choose(string id)
    {
        if (id == ThemeColors.CustomId)
        {
            var initial = ThemeColors.CustomInput(CustomBackground, CustomForeground);
            var chosen = await EditCustom(initial);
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

    private async Task<ThemeSwatch?> EditCustom(ThemeSwatch initial)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;
        var dialog = DesktopUi.Dialog(Localizer.Text("ThemeColors.EditCustom"), new Panel(), 400, 370);
        dialog.CanResize = false;
        var background = DesktopUi.Input(initial.Background);
        var foreground = DesktopUi.Input(initial.Foreground);
        background.MaxLength = foreground.MaxLength = 7;
        var sample = new TextBlock
        {
            Text = "Aa", FontSize = 28, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var preview = new Border
        {
            Height = 92, CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 14, 0, 10),
            Child = sample
        };
        var error = DesktopUi.Text(Localizer.Text("ThemeColors.InvalidHex"));
        error.Classes.Add("danger");
        error.IsVisible = false;
        var apply = DesktopUi.Button(Localizer.Text("ThemeColors.Apply"), () => { }, true);
        apply.IsDefault = true;
        apply.Click += (_, _) =>
        {
            if (ThemeColors.NormalizeHex(background.Text) is not { } page || ThemeColors.NormalizeHex(foreground.Text) is not { } ink) return;
            dialog.Close(new ThemeSwatch(page, ink));
        };
        var cancel = DesktopUi.Button(Localizer.Text("Common.Cancel"), () => dialog.Close());
        cancel.IsCancel = true;
        var actions = DesktopUi.Tools(cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Margin = new Thickness(0, 12, 0, 0);
        var panel = new StackPanel { Margin = new Thickness(20) };
        AddField("ThemeColors.Background", background);
        AddField("ThemeColors.Foreground", foreground);
        panel.Children.Add(preview);
        panel.Children.Add(error);
        panel.Children.Add(actions);
        dialog.Content = panel;
        background.TextChanged += (_, _) => RefreshPreview();
        foreground.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();
        return await dialog.ShowDialog<ThemeSwatch?>(owner);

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
            error.IsVisible = !apply.IsEnabled;
            if (page is null || ink is null) return;
            var previewColors = ThemeColors.CustomPreview(page, ink);
            preview.Background = Brush(previewColors.Background);
            sample.Foreground = Brush(previewColors.Foreground);
        }
    }

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));
}
