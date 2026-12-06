using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.App;

internal static partial class Probe
{
    private static void VerifyModernMenus(MainWindow window, MethodInfo theme)
    {
        var cards = Named<ListBox>(window, "ConversationCards");
        var card = (Grid)cards.ItemTemplate.LoadContent();
        var cardMenu = card.ContextMenu;
        cardMenu.PlacementTarget = card;
        cardMenu.Measure(new Size(500, 500));
        cardMenu.ApplyTemplate();
        var frame = cardMenu.Template.FindName("MenuFrame", cardMenu) as Border;
        Require(frame is { CornerRadius.TopLeft: >= 10 } && cardMenu.Items.OfType<MenuItem>().Count() == 5 &&
            cardMenu.Items.OfType<MenuItem>().Count(item => item.IsCheckable) == 2,
            "Conversation shortcuts lost their rounded menu or existing display choices.");
        var rename = cardMenu.Items.OfType<MenuItem>().First();
        rename.ApplyTemplate();
        Require(rename.Template.FindName("Row", rename) is Border { CornerRadius.TopLeft: >= 6 } &&
            rename.Icon is System.Windows.Shapes.Path, "Conversation actions kept the stock menu-item chrome.");

        var trayType = typeof(App).Assembly.GetType("Lector.App.TrayContextMenu", true)!;
        var activations = 0;
        using var tray = (IDisposable)Activator.CreateInstance(trayType, Hidden, null,
            [(Action)(() => activations++)], null)!;
        var forms = trayType.BaseType!.Assembly;
        var mouseButtons = forms.GetType("System.Windows.Forms.MouseButtons", true)!;
        var mouseArgs = forms.GetType("System.Windows.Forms.MouseEventArgs", true)!;
        var activate = trayType.GetMethod("ActivateFromIcon", Hidden)!;
        void TrayClick(string button, int clicks) =>
            activate.Invoke(tray, [null, Activator.CreateInstance(mouseArgs, [Enum.Parse(mouseButtons, button), clicks, 0, 0, 0])]);

        TrayClick("Right", 1);
        Require(activations == 0, "Right-clicking the tray opened the workspace instead of leaving the menu.");
        TrayClick("Left", 1);
        Require(activations == 1, "A single left-click on the tray did not open the workspace.");

        var prepare = trayType.GetMethod("OnOpening", Hidden)!;
        var traySurface = trayType.GetProperty("BackColor")!;
        if (Environment.GetEnvironmentVariable("LECTOR_MENU_PROBE_PREVIEW") == "1")
        {
            cardMenu.Items.OfType<MenuItem>().Last().IsChecked = true;
            SaveMenuPreviews(cardMenu, tray, trayType, forms, prepare);
        }
        try
        {
            theme.Invoke(null, ["dark"]);
            prepare.Invoke(tray, [new CancelEventArgs()]);
            var trayColor = traySurface.GetValue(tray);
            // The first template is deliberately detached, so it does not receive WPF's
            // resource invalidation broadcast. Opening a new menu resolves the active palette.
            var darkCard = (Grid)cards.ItemTemplate.LoadContent();
            var darkMenu = darkCard.ContextMenu;
            darkMenu.PlacementTarget = window;
            Require(trayColor is not null && darkMenu.Background is SolidColorBrush brush &&
                Equals(trayColor.GetType().GetProperty("R")!.GetValue(trayColor), brush.Color.R) &&
                Equals(trayColor.GetType().GetProperty("G")!.GetValue(trayColor), brush.Color.G) &&
                Equals(trayColor.GetType().GetProperty("B")!.GetValue(trayColor), brush.Color.B),
                $"Tray and conversation menu surfaces do not follow the same palette ({trayColor} and {darkMenu.Background}).");
        }
        finally { theme.Invoke(null, ["light"]); }
        Console.WriteLine("Menus: rounded conversation actions and tray single-click behavior passed.");
    }

    private static void SaveMenuPreviews(ContextMenu cardMenu, IDisposable tray, Type trayType, Assembly forms, MethodInfo prepare)
    {
        cardMenu.Arrange(new Rect(cardMenu.DesiredSize));
        cardMenu.UpdateLayout();
        var snapshot = new RenderTargetBitmap((int)Math.Ceiling(cardMenu.ActualWidth), (int)Math.Ceiling(cardMenu.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        snapshot.Render(cardMenu);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(snapshot));
        using (var file = File.Create(Path.Combine(root, ".local", "conversation-menu-preview.png")))
            encoder.Save(file);

        var items = trayType.GetProperty("Items")!.GetValue(tray)!;
        var add = items.GetType().GetMethod("Add", [typeof(string)])!;
        foreach (var key in new[] { "Main.OpenApp", "Chat.Float", "Main.Region", "Main.Extract", "Main.Settings",
            "Main.Exit" })
        {
            if (key == "Main.Exit")
            {
                var separator = Activator.CreateInstance(forms.GetType("System.Windows.Forms.ToolStripSeparator", true)!);
                items.GetType().GetMethod("Add", [forms.GetType("System.Windows.Forms.ToolStripItem", true)!])!.Invoke(items, [separator]);
            }
            var item = add.Invoke(items, [Application.Current.TryFindResource(key) ?? key])!;
            item.GetType().GetProperty("Name")!.SetValue(item, key);
        }
        prepare.Invoke(tray, [new CancelEventArgs()]);
        var size = (System.Drawing.Size)trayType.GetMethod("GetPreferredSize")!.Invoke(tray, [System.Drawing.Size.Empty])!;
        trayType.GetProperty("Size")!.SetValue(tray, size);
        var bitmapType = Type.GetType("System.Drawing.Bitmap, System.Drawing.Common", true)!;
        var formatType = Type.GetType("System.Drawing.Imaging.ImageFormat, System.Drawing.Common", true)!;
        using var bitmap = (IDisposable)Activator.CreateInstance(bitmapType, [size.Width, size.Height])!;
        trayType.GetMethod("DrawToBitmap")!.Invoke(tray, [bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, size)]);
        bitmapType.GetMethod("Save", [typeof(string), formatType])!.Invoke(bitmap,
            [Path.Combine(root, ".local", "tray-menu-preview.png"), formatType.GetProperty("Png")!.GetValue(null)]);
    }
}
