using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using Path = System.IO.Path;
using Avalonia.Markup.Xaml.MarkupExtensions;
using System.Xml.Linq;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using static Lector.App.Localizer;

namespace Lector.App;

internal static class DesktopUi
{
    private static readonly Lazy<Dictionary<string, string>> IconPaths = new(() =>
    {
        using var source = typeof(DesktopUi).Assembly.GetManifestResourceStream("LECTOR.WindowsChatStyles.xaml")!;
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(source).Root!.Elements().Where(element => element.Name.LocalName == "Geometry")
            .ToDictionary(element => element.Attribute(xaml + "Key")!.Value["Icon.".Length..].ToLowerInvariant(),
                element => element.Value);
    });

    internal static Control Icon(string name, double size = 16)
    {
        var alias = name.ToLowerInvariant() switch
        {
            "archive" => "folder", "back" => "chevron-left", "plus" => "add", "new" => "add", _ => name.ToLowerInvariant()
        };
        var data = IconPaths.Value.GetValueOrDefault(alias) ?? alias switch
        {
            "folder" => "M3,7 L9,7 11,9 21,9 21,20 3,20 Z M3,7 L3,5 10,5 12,7 20,7 20,9",
            "chevron-left" => "M15 5 L8 12 L15 19",
            "chevron-right" => "M9 5 L16 12 L9 19",
            "minus" => "M4 12 H20",
            "more" => "M4 12 H5 M11 12 H12 M18 12 H19",
            "rename" => "M14 5 L19 10 M4 20 L9 19 L20 8 L16 4 L5 15 Z",
            "delete" => "M4 6 H20 M9 6 V3 H15 V6 M6 6 L7 21 H17 L18 6 M10 10 V17 M14 10 V17",
            "download" => "M12 3 V16 M6 10 L12 16 L18 10 M4 17 V21 H20 V17",
            "history" => "M3 12 A9 9 0 1 1 5.7 18.4 M3 5 V12 H10 M12 7 V12 L16 14",
            "fit" => "M3 9 V3 H9 M15 3 H21 V9 M21 15 V21 H15 M9 21 H3 V15",
            "focus" => "M3 8 V3 H8 M16 3 H21 V8 M21 16 V21 H16 M8 21 H3 V16 M8 12 H16 M12 8 V16",
            "blocks" => "M3 3 H21 V8 H3 Z M6 10 H21 V15 H6 Z M9 17 H21 V22 H9 Z",
            "tree" => IconPaths.Value["syntax"],
            "expand-all" => "M5 7 L10 12 L5 17 M13 7 L18 12 L13 17",
            "collapse-all" => "M10 7 L5 12 L10 17 M18 7 L13 12 L18 17",
            "copy" => "M9 9 H21 V21 H9 Z M15 9 V3 H3 V15 H9",
            _ => IconPaths.Value["add"]
        };
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), Width = size, Height = size, Stretch = Stretch.Uniform,
            StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            [!Shape.StrokeProperty] = new DynamicResourceExtension("Ink")
        };
        // Match the enclosing button's foreground, including disabled and primary states.
        path.AttachedToVisualTree += (_, _) =>
        {
            if (path.GetVisualAncestors().OfType<Avalonia.Controls.Button>().FirstOrDefault() is { } button)
                path.Bind(Shape.StrokeProperty, button.GetObservable(Avalonia.Controls.Button.ForegroundProperty));
        };
        return path;
    }

    internal static Button IconButton(string icon, string label, Func<Task> action)
    {
        var button = Button("", action);
        button.Content = Icon(icon);
        button.Classes.Add("icon");
        button.Width = 30;
        button.Height = 30;
        ToolTip.SetTip(button, label);
        Avalonia.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    internal static Button IconButton(string icon, string label, Action action) =>
        IconButton(icon, label, () => { action(); return Task.CompletedTask; });

    internal static StackPanel IconLabel(string icon, string label)
    {
        var result = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        result.Children.Add(Icon(icon));
        result.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return result;
    }

    internal static Button Button(string label, Func<Task> run, bool primary = false)
    {
        var button = new Button { Content = label, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (primary) button.Classes.Add("accent");
        button.Click += async (_, _) => await run();
        return button;
    }

    internal static Button Button(string label, Action run, bool primary = false) =>
        Button(label, () => { run(); return Task.CompletedTask; }, primary);

    internal static WrapPanel Tools(params Control[] controls)
    {
        var row = new WrapPanel();
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 6, 6);
            row.Children.Add(control);
        }
        return row;
    }

    internal static StackPanel Column(params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }

    internal static TextBlock Text(string? value, double size = 14, bool bold = false) => new()
    {
        Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal
    };

    internal static TextBox Input(string? value = null, string? placeholder = null, bool multi = false) => new()
    {
        Text = value, Watermark = placeholder, AcceptsReturn = multi, TextWrapping = TextWrapping.Wrap
    };

    internal static ScrollViewer Scroll(Control content, bool horizontal = false) => new()
    {
        Content = content, HorizontalScrollBarVisibility = horizontal
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
    };

    internal static Border Card(Control content) => new()
    {
        Child = content, Padding = new Thickness(12), CornerRadius = new CornerRadius(8),
        [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardSurface"),
        [!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
        BorderThickness = new Thickness(1)
    };

    internal static void Row(Grid container, int row, Control child)
    {
        Grid.SetRow(child, row);
        container.Children.Add(child);
    }

    internal static Window Dialog(string title, Control content, double width = 520, double height = 360) => new()
    {
        Title = title, Width = width, Height = height, MinWidth = 340, MinHeight = 160,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content
    };

    internal static async Task<bool> Confirm(Window owner, string message, string? title = null)
    {
        var dialog = Dialog(title ?? "LECTOR", new Panel(), height: 190);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 14,
            Children = { Text(message), Tools(Button(TextKey("Common.Cancel"), () => dialog.Close(false)),
                Button(TextKey("Common.Confirm"), () => dialog.Close(true), primary: true)) }
        };
        return await dialog.ShowDialog<bool>(owner);
    }

    internal static async Task<string?> Ask(Window owner, string title, string? value = null)
    {
        var field = Input(value);
        var dialog = Dialog(title, new Panel(), height: 150);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children = { field, Tools(Button(TextKey("Common.Cancel"), () => dialog.Close()),
                Button(TextKey("Common.Ok"), () => dialog.Close(field.Text?.Trim()), primary: true)) }
        };
        dialog.Opened += (_, _) => { field.Focus(); field.SelectAll(); };
        field.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) dialog.Close(field.Text?.Trim()); };
        return await dialog.ShowDialog<string?>(owner);
    }

    internal static async Task SaveAsync(Window owner, string name, string extension, Func<Stream, Task> write)
    {
        var selected = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = name, DefaultExtension = extension.TrimStart('.'),
            FileTypeChoices = [new FilePickerFileType(extension.TrimStart('.').ToUpperInvariant()) { Patterns = ["*" + extension] }]
        });
        if (selected is null) return;
        if (selected.TryGetLocalPath() is { } local)
        {
            using var prepared = new MemoryStream();
            await write(prepared);
            SentenceStudio.SentenceStudioImageFile.Save(local, stream => prepared.WriteTo(stream));
            return;
        }
        await using var output = await selected.OpenWriteAsync();
        if (output.CanSeek) output.SetLength(0);
        await write(output);
    }

    internal static string TextKey(string key) => Localizer.Text(key);
}
