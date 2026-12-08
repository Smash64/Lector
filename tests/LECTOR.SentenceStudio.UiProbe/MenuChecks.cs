using System.ComponentModel;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lector.App;

internal static partial class Probe
{
    private static async Task VerifyModernMenus(MainWindow window, MethodInfo theme)
    {
        var cards = Named<ListBox>(window, "ConversationCards");
        var card = (Grid)cards.ItemTemplate.LoadContent();
        var cardMenu = card.ContextMenu;
        cardMenu.PlacementTarget = card;
        cardMenu.Measure(new Size(500, 500));
        cardMenu.ApplyTemplate();
        var frame = cardMenu.Template.FindName("MenuFrame", cardMenu) as Border;
        Require(frame is { CornerRadius.TopLeft: >= 10 } && cardMenu.Items.OfType<MenuItem>().Count() == 3 &&
            cardMenu.Items.OfType<MenuItem>().Count(item => item.IsCheckable) == 2,
            "Conversation shortcuts lost their rounded menu or existing display choices.");
        var rename = cardMenu.Items.OfType<MenuItem>().First();
        rename.ApplyTemplate();
        Require(rename.Template.FindName("Row", rename) is Border { CornerRadius.TopLeft: >= 6 } &&
            rename.Icon is System.Windows.Shapes.Path, "Conversation actions kept the stock menu-item chrome.");

        var trayType = typeof(App).Assembly.GetType("Lector.App.TrayContextMenu", true)!;
        var activations = 0;
        var opened = new List<string>();
        var longTitle = false;
        var pending = new TaskCompletionSource<IReadOnlyList<(string Title, Action Open)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        (string Title, Action Open) Link(string name) => (name, () => opened.Add(name));
        Func<IEnumerable<(string Title, Action Open)>> chats = () =>
            [Link("会话一"), Link(longTitle ? new string('长', 100) : "会话二 & 较长标题"), Link("会话三"), Link("会话四"), Link("会话五")];
        Func<CancellationToken, Task<IReadOnlyList<(string Title, Action Open)>>> syntax = _ => pending.Task;
        IDisposable? menuInstance = null;
        DispatcherOperation? openingWorkspace = null;
        Action openWorkspace = () => openingWorkspace = window.Dispatcher.InvokeAsync(() =>
        {
            trayType.GetMethod("Dismiss", Hidden)!.Invoke(menuInstance, null);
            activations++;
            window.Show();
        }, DispatcherPriority.Input);
        using var tray = (IDisposable)Activator.CreateInstance(trayType, Hidden, null,
            [openWorkspace, chats, syntax, (Action)(() => opened.Add("capture")),
                (Action)(() => opened.Add("new")), (Action)(() => opened.Add("exit"))], null)!;
        menuInstance = tray;
        var forms = trayType.BaseType!.Assembly;
        var prepare = trayType.GetMethod("OnOpening", Hidden)!;
        var opening = new CancelEventArgs(cancel: true);
        prepare.Invoke(tray, [opening]);
        Require(!opening.Cancel, "WinForms would cancel the first opening of the on-demand tray menu.");
        trayType.GetMethod("OnOpened", Hidden)!.Invoke(tray, [EventArgs.Empty]);
        Require(TrayRows(tray).Count(item => ItemName(item) == "Tray.Recent.chat") == 3 &&
            TrayRows(tray).Any(item => ItemName(item) == "Studio.HistoryLoading"),
            "The tray did not show the three latest chats while loading analyses.");
        pending.SetResult([Link("法语长句一"), Link("法语长句二"), Link("法语长句三"), Link("法语长句四"), Link("法语长句五")]);
        await Until(() => TrayRows(tray).Count(item => ItemName(item) == "Tray.Recent.syntax") == 3,
            "The recent syntax rows did not replace the loading indicator.");
        var items = TrayRows(tray);
        Require(items.Select(ItemKind).SequenceEqual(
            ["Tray.Recent.syntax", "Tray.Recent.syntax", "Tray.Recent.syntax", "separator",
                "Tray.Recent.chat", "Tray.Recent.chat", "Tray.Recent.chat", "separator",
                "Tray.More", "Tray.Capture", "Chat.New", "Main.Exit"]), "The tray menu groups or action order is wrong.");
        OpenItem(items.First(item => ItemName(item) == "Tray.Recent.syntax"));
        OpenItem(items.Last(item => ItemName(item) == "Tray.Recent.chat"));
        var more = items.Single(item => ItemName(item) == "Tray.More");
        var moreItems = TrayRows(PreviewPopup(more));
        Require(moreItems.Select(ItemKind).SequenceEqual(
            ["Tray.Recent.syntax", "Tray.Recent.syntax", "separator", "Tray.Recent.chat", "Tray.Recent.chat"]),
            "The More menu should contain only the remaining analyses and chats separated by a line.");
        OpenItem(moreItems[0]);
        OpenItem(moreItems[3]);
        OpenItem(items.Single(item => ItemName(item) == "Tray.Capture"));
        OpenItem(items.Single(item => ItemName(item) == "Chat.New"));
        OpenItem(items.Single(item => ItemName(item) == "Main.Exit"));
        Require(opened.SequenceEqual(["法语长句一", "会话三", "法语长句四", "会话四", "capture", "new", "exit"]),
            "One or more tray rows did not dispatch their own action.");

        var traySurface = trayType.GetProperty("BackColor")!;
        if (Environment.GetEnvironmentVariable("LECTOR_MENU_PROBE_PREVIEW") == "1")
        {
            cardMenu.Items.OfType<MenuItem>().Last().IsChecked = true;
            SaveMenuPreviews(cardMenu, tray, trayType, prepare);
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
        int OpenAndMeasure()
        {
            trayType.GetMethod("Show", [typeof(System.Drawing.Point)])!.Invoke(tray, [new System.Drawing.Point(40, 40)]);
            var row = TrayRows(tray).Single(item => ItemName(item) == "Tray.Capture");
            var size = (System.Drawing.Size)trayType.GetProperty("ClientSize")!.GetValue(tray)!;
            var rowBounds = (System.Drawing.Rectangle)row.GetType().GetProperty("Bounds")!.GetValue(row)!;
            var dpi = (int)trayType.GetProperty("DeviceDpi")!.GetValue(tray)!;
            Require(Equals(trayType.GetProperty("Visible")!.GetValue(tray), true) && rowBounds.Right <= size.Width &&
                size.Width - rowBounds.Right <= (14 * dpi + 48) / 96 && size.Width * 96 / dpi <= 205,
                $"Tray menu is too wide or rows don't fill its width at {dpi} DPI ({size.Width}px, row ends at {rowBounds.Right}px).");
            trayType.GetMethod("Close", Type.EmptyTypes)!.Invoke(tray, null);
            return size.Width;
        }

        var shortWidth = OpenAndMeasure();
        longTitle = true;
        Require(OpenAndMeasure() > shortWidth, "The tray menu didn't fit shorter titles more tightly.");

        // Exercise the native NotifyIcon window. Calling the handler with Clicks = 1 misses the Windows regression.
        var notifyType = forms.GetType("System.Windows.Forms.NotifyIcon", true)!;
        using var notifyIcon = (IDisposable)Activator.CreateInstance(notifyType)!;
        notifyType.GetProperty("Text")!.SetValue(notifyIcon, "LECTOR tray test");
        trayType.GetMethod("AttachTo", Hidden)!.Invoke(tray, [notifyIcon]);
        notifyType.GetProperty("Visible")!.SetValue(notifyIcon, true);
        var iconWindow = notifyType.GetField("_window", Hidden)!.GetValue(notifyIcon)!;
        var handle = (nint)iconWindow.GetType().GetProperty("Handle")!.GetValue(iconWindow)!;
        var callback = (int)notifyType.GetField("WM_TRAYMOUSEMESSAGE", Static)!.GetRawConstantValue()!;
        Require(handle != 0, "The test NotifyIcon did not create its message window.");
        window.ShowActivated = true; // Restore like the production window even after the earlier maximize checks.
        window.Hide();
        var syntaxRows = pending.Task.Result;
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        trayType.GetField("lastSyntax", Hidden)!.SetValue(tray, null);
        SendMenuMessage(handle, (uint)callback, 0, 0x0205); // Right-button release
        Require(activations == 0 && !window.IsVisible && IsPopupVisible(tray),
            "A right-click did not show only the tray menu.");
        VerifyAnchor();
        pending.SetResult(syntaxRows);
        await Until(() => TrayRows(tray).Count(item => ItemName(item) == "Tray.Recent.syntax") == 3,
            "The first native menu did not finish loading its recent records.");
        VerifyAnchor();
        trayType.GetMethod("Dismiss", Hidden)!.Invoke(tray, null);
        SendMenuMessage(handle, (uint)callback, 0, 0x0205);
        VerifyAnchor();
        more = TrayRows(tray).Single(item => ItemName(item) == "Tray.More");
        // WinForms' hover timer uses the physical cursor. Dispatch its item event without moving the desktop pointer.
        var itemType = forms.GetType("System.Windows.Forms.ToolStripItem", true)!;
        var eventType = forms.GetType("System.Windows.Forms.ToolStripItemEventType", true)!;
        itemType.GetMethod("FireEvent", Hidden, [eventType])!.Invoke(more, [Enum.Parse(eventType, "MouseHover")]);
        await Until(() => IsPopupVisible(PreviewPopup(more)), "Hovering More did not open the native preview menu.");
        if (Environment.GetEnvironmentVariable("LECTOR_MENU_PROBE_PREVIEW") == "1")
            SavePopupPreview(PreviewPopup(more), "tray-more-preview.png");
        SendMenuMessage(handle, (uint)callback, 0, 0x0202); // Left-button release
        Require(openingWorkspace is not null, "The native left-button release didn't schedule the workspace.");
        await openingWorkspace!.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(activations == 1 && window.IsVisible && !IsPopupVisible(tray),
            $"The native left-button release did not restore the hidden window and close the menus (opens={activations}, window={window.IsVisible}, menu={IsPopupVisible(tray)}).");
        window.Hide();
        SendMenuMessage(handle, (uint)callback, 0, 0x0202);
        await Until(() => activations == 2 && window.IsVisible, "A single-click with no menu open did not restore the hidden window.");
        Console.WriteLine("Menus: native left and right clicks, hover preview, three categorized recents, compact width, screenshot, new draft, exit and theme passed.");

        System.Drawing.Rectangle VerifyAnchor()
        {
            var bounds = (System.Drawing.Rectangle)trayType.GetProperty("Bounds")!.GetValue(tray)!;
            var anchor = (System.Drawing.Point)trayType.GetField("trayAnchor", Hidden)!.GetValue(tray)!;
            var expected = (System.Drawing.Point)trayType.GetMethod("AtAnchor", Static)!.Invoke(null, [anchor, bounds.Size])!;
            Require(expected == bounds.Location, $"The tray position shifted while loading ({bounds.Location}, expected {expected}).");
            return bounds;
        }
    }

    private static object[] TrayRows(object menu) =>
        ((IEnumerable)menu.GetType().GetProperty("Items")!.GetValue(menu)!).Cast<object>().ToArray();

    private static string? ItemName(object row) => row.GetType().GetProperty("Name")!.GetValue(row) as string;

    private static string? ItemKind(object row) => row.GetType().Name == "ToolStripSeparator" ? "separator" : ItemName(row);

    private static object PreviewPopup(object item) => item.GetType().GetProperty("DropDown")!.GetValue(item)!;

    private static bool IsPopupVisible(object popup) => Equals(popup.GetType().GetProperty("Visible")!.GetValue(popup), true);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMenuMessage(nint window, uint message, nint wParam, nint lParam);

    private static void OpenItem(object row) => row.GetType().GetMethod("PerformClick")!.Invoke(row, null);

    private static void SaveMenuPreviews(ContextMenu cardMenu, IDisposable tray, Type trayType, MethodInfo prepare)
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

        prepare.Invoke(tray, [new CancelEventArgs()]);
        var size = (System.Drawing.Size)trayType.GetMethod("GetPreferredSize")!.Invoke(tray, [System.Drawing.Size.Empty])!;
        trayType.GetProperty("Size")!.SetValue(tray, size);
        SavePopupPreview(tray, "tray-menu-preview.png");
    }

    private static void SavePopupPreview(object popup, string filename)
    {
        var type = popup.GetType();
        var size = (System.Drawing.Size)type.GetProperty("Size")!.GetValue(popup)!;
        var bitmapType = Type.GetType("System.Drawing.Bitmap, System.Drawing.Common", true)!;
        var formatType = Type.GetType("System.Drawing.Imaging.ImageFormat, System.Drawing.Common", true)!;
        using var bitmap = (IDisposable)Activator.CreateInstance(bitmapType, [size.Width, size.Height])!;
        type.GetMethod("DrawToBitmap")!.Invoke(popup, [bitmap, new System.Drawing.Rectangle(System.Drawing.Point.Empty, size)]);
        bitmapType.GetMethod("Save", [typeof(string), formatType])!.Invoke(bitmap,
            [Path.Combine(root, ".local", filename), formatType.GetProperty("Png")!.GetValue(null)]);
    }
}
