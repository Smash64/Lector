using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Lector.App;

internal sealed class ThemeColorPicker : UserControl
{
    private static readonly ControlTemplate TileTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
              BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="6">
            <Border.Effect><DropShadowEffect Color="#000000" Opacity="0.1" BlurRadius="4" ShadowDepth="1.5"/></Border.Effect>
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter Property="Opacity" Value="0.86"/></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter Property="BorderThickness" Value="2"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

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
        var grid = new UniformGrid { Columns = 6, Rows = 2, MaxWidth = 540, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var id in ThemeColors.Presets.Select(preset => preset.Id).Append(ThemeColors.CustomId))
        {
            var tile = new Button
            {
                Content = "Aa", Height = 46, Margin = new Thickness(3), Padding = new Thickness(0),
                FontSize = 16, FontWeight = FontWeights.SemiBold, Template = TileTemplate,
                Tag = id, BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            tile.Click += (_, _) => Choose(id);
            tiles.Add(id, tile);
            grid.Children.Add(tile);
        }
        Content = grid;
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
            var initial = ThemeColors.Preview(id, dark, CustomBackground, CustomForeground);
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
        foreach (var (id, tile) in tiles)
        {
            var colors = ThemeColors.Preview(id, dark, CustomBackground, CustomForeground);
            tile.Background = Brush(colors.Background);
            tile.Foreground = Brush(colors.Foreground);
            tile.BorderBrush = Brush(colors.Foreground);
            tile.BorderThickness = new Thickness(SelectedId == id ? 2 : 0);
            var label = Localizer.Text("ThemeColors." + id);
            tile.ToolTip = label;
            AutomationProperties.SetName(tile, label);
            AutomationProperties.SetItemStatus(tile, SelectedId == id ? Localizer.Text("Settings.Theme") : "");
        }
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
            preview.Background = Brush(page);
            ((TextBlock)preview.Child).Foreground = Brush(ink);
        }
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}
