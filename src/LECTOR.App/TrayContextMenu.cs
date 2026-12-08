using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Lector.App;

internal sealed class TrayContextMenu : Forms.ContextMenuStrip
{
    internal const int RecentPerGroup = 3;
    internal const int PreviewPerGroup = 6;

    private readonly Action openWorkspace;
    private readonly Func<IEnumerable<(string Title, Action Open)>> readChats;
    private readonly Func<CancellationToken, Task<IReadOnlyList<(string Title, Action Open)>>> readSyntax;
    private readonly Action capture;
    private readonly Action newChat;
    private readonly Action exit;
    private readonly Drawing.Font menuFont;
    private readonly List<Forms.ToolStripItem> recentSyntaxRows = [];
    private readonly List<Forms.ToolStripItem> moreSyntaxRows = [];
    private CancellationTokenSource? loadingSyntax;
    private IReadOnlyList<(string Title, Action Open)>? lastSyntax;
    private Forms.ToolStripDropDownMenu? moreMenu;
    private Forms.ToolStripSeparator? commandsSeparator;
    private int chatCount;
    private bool attachedToTray;
    private Drawing.Point? trayAnchor;

    internal TrayContextMenu(Action openWorkspace, Func<IEnumerable<(string Title, Action Open)>> readChats,
        Func<CancellationToken, Task<IReadOnlyList<(string Title, Action Open)>>> readSyntax,
        Action capture, Action newChat, Action exit)
    {
        this.openWorkspace = openWorkspace;
        this.readChats = readChats;
        this.readSyntax = readSyntax;
        this.capture = capture;
        this.newChat = newChat;
        this.exit = exit;
        ShowImageMargin = false;
        ShowCheckMargin = false;
        ShowItemToolTips = true;
        DropShadowEnabled = true;
        menuFont = new Drawing.Font(Drawing.SystemFonts.MenuFont?.FontFamily ?? Drawing.FontFamily.GenericSansSerif, 10);
        Font = menuFont;
        Renderer = new MenuRenderer(this);
    }

    internal void AttachTo(Forms.NotifyIcon icon)
    {
        icon.ContextMenuStrip = this;
        icon.MouseClick += ActivateFromIcon;
        attachedToTray = true;
    }

    private void ActivateFromIcon(object? sender, Forms.MouseEventArgs args)
    {
        // NotifyIcon raises MouseClick after button-up with a click count of zero.
        if (args.Button != Forms.MouseButtons.Left)
            return;

        openWorkspace();
    }

    internal void Dismiss()
    {
        if (moreMenu is { Visible: true } preview)
            preview.Close();
        if (Visible)
            Close();
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        if (attachedToTray)
            trayAnchor = Forms.Cursor.Position;
        var palette = ((MenuRenderer)Renderer).ReadPalette();
        SuspendLayout();
        try
        {
            foreach (var item in Items.Cast<Forms.ToolStripItem>().ToArray())
                item.Dispose();
            recentSyntaxRows.Clear();
            moreSyntaxRows.Clear();
            StylePopup(this, palette);
            var chats = readChats().Take(RecentPerGroup + PreviewPerGroup).ToArray();
            chatCount = chats.Length;
            Items.AddRange(ChatRows(chats.Take(RecentPerGroup)));
            commandsSeparator = new Forms.ToolStripSeparator();
            Items.Add(commandsSeparator);

            var more = Row(Localizer.Text("Tray.More"), "Tray.More", "more");
            more.Enabled = true;
            var preview = moreMenu = (Forms.ToolStripDropDownMenu)more.DropDown;
            preview.ShowImageMargin = false;
            preview.ShowCheckMargin = false;
            preview.ShowItemToolTips = true;
            preview.Renderer = Renderer;
            StylePopup(preview, palette);
            preview.SizeChanged += (_, _) => RoundPopup(preview);
            more.MouseHover += (_, _) =>
            {
                if (Visible && !preview.Visible)
                    more.ShowDropDown();
            };
            preview.Items.AddRange(ChatRows(chats.Skip(RecentPerGroup)));
            Items.Add(more);
            Items.Add(Row(Localizer.Text("Tray.Capture"), "Tray.Capture", "capture", capture));
            Items.Add(Row(Localizer.Text("Chat.New"), "Chat.New", "new", newChat));
            var quit = Row(Localizer.Text("Main.Exit"), "Main.Exit", "exit", exit);
            quit.ForeColor = palette.Danger;
            Items.Add(quit);
            UpdateSyntaxGroups(lastSyntax is null ? "Studio.HistoryLoading" : null);
        }
        finally { ResumeLayout(performLayout: true); }
        // WinForms pre-cancels an empty drop-down before asking it to populate itself.
        args.Cancel = false;
        base.OnOpening(args);
    }

    protected override async void OnOpened(EventArgs args)
    {
        if (trayAnchor is { } anchor)
            Location = AtAnchor(anchor, Size);
        base.OnOpened(args);
        using var request = new CancellationTokenSource();
        loadingSyntax?.Cancel();
        loadingSyntax = request;
        try
        {
            var recent = await readSyntax(request.Token);
            if (request.IsCancellationRequested)
                return;
            var limit = RecentPerGroup + PreviewPerGroup;
            var entries = recent.Count <= limit ? recent : recent.Take(limit).ToArray();
            if (lastSyntax is not null && entries.Select(row => row.Title).SequenceEqual(lastSyntax.Select(row => row.Title)))
            {
                // A refresh with the same labels shouldn't move a selected row.
                RefreshActions(recentSyntaxRows, entries.Take(RecentPerGroup));
                RefreshActions(moreSyntaxRows, entries.Skip(RecentPerGroup));
                lastSyntax = entries;
            }
            else
            {
                lastSyntax = entries;
                UpdateSyntaxGroups();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested)
            {
                lastSyntax = null;
                UpdateSyntaxGroups("Studio.HistoryReadFailed");
            }
        }
        finally
        {
            if (ReferenceEquals(loadingSyntax, request))
                loadingSyntax = null;
        }
    }

    protected override void OnClosed(Forms.ToolStripDropDownClosedEventArgs args)
    {
        loadingSyntax?.Cancel();
        trayAnchor = null;
        base.OnClosed(args);
    }

    protected override void SetBoundsCore(int x, int y, int width, int height, Forms.BoundsSpecified specified)
    {
        if (trayAnchor is { } anchor)
        {
            var position = AtAnchor(anchor, new Drawing.Size(width, height));
            x = position.X;
            y = position.Y;
            specified |= Forms.BoundsSpecified.Location;
        }
        base.SetBoundsCore(x, y, width, height, specified);
    }

    private static Drawing.Point AtAnchor(Drawing.Point anchor, Drawing.Size size)
    {
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        var x = anchor.X - size.Width;
        var y = anchor.Y - size.Height;
        return new Drawing.Point(
            Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - size.Width)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - size.Height)));
    }

    private void UpdateSyntaxGroups(string? message = null)
    {
        var current = lastSyntax ?? [];
        SetSyntaxRows(this, recentSyntaxRows, current.Take(RecentPerGroup), chatCount > 0, message);
        commandsSeparator!.Available = chatCount > 0 || recentSyntaxRows.Count > 0;
        FitWidth(this);

        var preview = moreMenu!;
        var hasMoreChats = chatCount > RecentPerGroup;
        SetSyntaxRows(preview, moreSyntaxRows, current.Skip(RecentPerGroup), hasMoreChats,
            hasMoreChats ? null : message ?? "Tray.NoMore");
        FitWidth(preview);
    }

    private void SetSyntaxRows(Forms.ToolStripDropDown popup, List<Forms.ToolStripItem> rows,
        IEnumerable<(string Title, Action Open)> entries, bool hasChats, string? message)
    {
        popup.SuspendLayout();
        try
        {
            foreach (var row in rows)
                row.Dispose();
            rows.Clear();
            rows.AddRange(entries.Select(entry => Row(entry.Title.ReplaceLineEndings(" "), "Tray.Recent.syntax", "syntax", entry.Open)));
            if (rows.Count == 0 && message is not null)
                rows.Add(Row(Localizer.Text(message), message, ""));
            if (rows.Count > 0 && hasChats)
                rows.Add(new Forms.ToolStripSeparator());
            for (var i = 0; i < rows.Count; i++)
                popup.Items.Insert(i, rows[i]);
        }
        finally { popup.ResumeLayout(performLayout: true); }
    }

    private static void RefreshActions(List<Forms.ToolStripItem> rows, IEnumerable<(string Title, Action Open)> entries)
    {
        var i = 0;
        foreach (var entry in entries)
            rows[i++].Tag = entry.Open;
    }

    private Forms.ToolStripItem[] ChatRows(IEnumerable<(string Title, Action Open)> entries) =>
        entries.Select(entry => Row(entry.Title.ReplaceLineEndings(" "), "Tray.Recent.chat", "chat", entry.Open)).ToArray();

    private Forms.ToolStripMenuItem Row(string label, string key, string glyph, Action? open = null)
    {
        var item = new Forms.ToolStripMenuItem(label)
        {
            Name = key, Tag = open, Font = menuFont, AutoSize = false, Height = Scale(32),
            Margin = Forms.Padding.Empty, Padding = new Forms.Padding(Scale(glyph.Length == 0 ? 10 : 34), 0, Scale(12), 0),
            AccessibleName = label, ToolTipText = key.StartsWith("Tray.Recent.", StringComparison.Ordinal) ? label : "",
            Enabled = open is not null, TextAlign = Drawing.ContentAlignment.MiddleLeft
        };
        if (open is not null)
            item.Click += (_, _) => ((Action?)item.Tag)?.Invoke();
        return item;
    }

    private void StylePopup(Forms.ToolStripDropDown popup, Palette palette)
    {
        popup.BackColor = palette.Surface;
        popup.ForeColor = palette.Ink;
        popup.Font = menuFont;
        popup.Padding = new Forms.Padding(Scale(6));
    }

    private void FitWidth(Forms.ToolStripDropDown popup)
    {
        const Forms.TextFormatFlags flags = Forms.TextFormatFlags.NoPrefix | Forms.TextFormatFlags.SingleLine |
            Forms.TextFormatFlags.NoPadding;
        var width = Scale(120);
        foreach (Forms.ToolStripItem item in popup.Items)
        {
            if (item is Forms.ToolStripSeparator)
                continue;
            var label = item.Text;
            if (!string.IsNullOrEmpty(label))
                width = Math.Max(width, Forms.TextRenderer.MeasureText(label, item.Font, Drawing.Size.Empty, flags).Width +
                    item.Padding.Horizontal + Scale(item.Name == "Tray.More" ? 15 : 3));
        }

        width = Math.Min(width, Scale(192));
        var menuWidth = new Drawing.Size(width + popup.Padding.Horizontal, 0);
        popup.SuspendLayout();
        try
        {
            popup.MinimumSize = Drawing.Size.Empty;
            popup.MaximumSize = menuWidth;
            popup.MinimumSize = menuWidth;
            foreach (var item in popup.Items.OfType<Forms.ToolStripMenuItem>())
                item.Width = width;
        }
        finally { popup.ResumeLayout(performLayout: true); }
    }

    protected override void OnSizeChanged(EventArgs args)
    {
        base.OnSizeChanged(args);
        RoundPopup(this);
    }

    private void RoundPopup(Forms.ToolStripDropDown popup)
    {
        if (popup.ClientSize.Width <= 1 || popup.ClientSize.Height <= 1)
            return;

        using var shape = RoundedRect(popup.ClientRectangle, Scale(11));
        var previous = popup.Region;
        popup.Region = new Drawing.Region(shape);
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            loadingSyntax?.Cancel();
        base.Dispose(disposing);
        if (disposing)
            menuFont?.Dispose();
    }

    private int Scale(int value) => (value * DeviceDpi + 48) / 96;

    private static Drawing2D.GraphicsPath RoundedRect(Drawing.RectangleF bounds, int radius)
    {
        var path = new Drawing2D.GraphicsPath();
        var size = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.X, bounds.Y, size, size, 180, 90);
        path.AddArc(bounds.Right - size, bounds.Y, size, size, 270, 90);
        path.AddArc(bounds.Right - size, bounds.Bottom - size, size, size, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - size, size, size, 90, 90);
        path.CloseFigure();
        return path;
    }

    private sealed record Palette(Drawing.Color Surface, Drawing.Color Ink, Drawing.Color Line,
        Drawing.Color Highlight, Drawing.Color HighlightInk, Drawing.Color Danger, Drawing.Color Muted);

    private sealed class MenuRenderer(TrayContextMenu menu) : Forms.ToolStripRenderer
    {
        private Palette? palette;

        internal Palette ReadPalette()
        {
            if (SystemParameters.HighContrast)
                return palette = new(Drawing.SystemColors.Window, Drawing.SystemColors.WindowText, Drawing.SystemColors.WindowText,
                    Drawing.SystemColors.Highlight, Drawing.SystemColors.HighlightText, Drawing.SystemColors.WindowText,
                    Drawing.SystemColors.GrayText);

            return palette = new(ResourceColor("CardSurface", Drawing.SystemColors.Window),
                ResourceColor("Ink", Drawing.SystemColors.WindowText), ResourceColor("Line", Drawing.SystemColors.ControlDark),
                ResourceColor("AccentSoft", Drawing.SystemColors.Control), ResourceColor("Ink", Drawing.SystemColors.WindowText),
                ResourceColor("DangerInk", Drawing.SystemColors.WindowText), ResourceColor("Muted", Drawing.SystemColors.GrayText));
        }

        private Palette Colors => palette ?? ReadPalette();

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs args)
        {
            using var brush = new Drawing.SolidBrush(Colors.Surface);
            args.Graphics.FillRectangle(brush, args.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs args)
        {
            var size = args.ToolStrip.ClientSize;
            if (size.Width <= 1 || size.Height <= 1)
                return;
            using var outline = RoundedRect(new Drawing.RectangleF(.5f, .5f, size.Width - 1, size.Height - 1), menu.Scale(11));
            using var pen = new Drawing.Pen(Colors.Line);
            var mode = args.Graphics.SmoothingMode;
            args.Graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            args.Graphics.DrawPath(pen, outline);
            args.Graphics.SmoothingMode = mode;
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs args)
        {
            if (!args.Item.Enabled || (!args.Item.Selected && !args.Item.Pressed) ||
                args.Item.Width <= 1 || args.Item.Height <= 1)
                return;
            using var shape = RoundedRect(new Drawing.Rectangle(Drawing.Point.Empty, args.Item.Size), menu.Scale(7));
            using var brush = new Drawing.SolidBrush(Colors.Highlight);
            var mode = args.Graphics.SmoothingMode;
            args.Graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            args.Graphics.FillPath(brush, shape);
            args.Graphics.SmoothingMode = mode;
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs args)
        {
            args.TextColor = !args.Item.Enabled ? Colors.Muted
                : args.Item.Selected ? Colors.HighlightInk
                : args.Item.ForeColor;
            if (args.Item is Forms.ToolStripMenuItem)
            {
                var popup = args.Item.GetCurrentParent() ?? args.Item.Owner ?? menu;
                var width = Math.Min(args.Item.Width, popup.ClientSize.Width - popup.Padding.Horizontal);
                var text = new Drawing.Rectangle(args.Item.Padding.Left, 0,
                    Math.Max(1, width - args.Item.Padding.Horizontal - (args.Item.Name == "Tray.More" ? menu.Scale(12) : 0)),
                    args.Item.Height);
                Forms.TextRenderer.DrawText(args.Graphics, args.Text, args.TextFont, text, args.TextColor,
                    Forms.TextFormatFlags.Left | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.EndEllipsis |
                    Forms.TextFormatFlags.SingleLine | Forms.TextFormatFlags.NoPrefix | Forms.TextFormatFlags.NoPadding);
                DrawGlyph(args);
                return;
            }
            base.OnRenderItemText(args);
        }

        protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs args)
        {
            if (args.Item is not { Name: "Tray.More" } item)
            {
                base.OnRenderArrow(args);
                return;
            }

            var x = item.Width - menu.Scale(10);
            var y = item.Height / 2f;
            var leg = menu.Scale(3);
            var direction = args.Direction == Forms.ArrowDirection.Left ? -1 : 1;
            var g = args.Graphics;
            var saved = g.Save();
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Drawing.Pen(item.Selected ? Colors.HighlightInk : Colors.Muted, 1.3f)
                { StartCap = Drawing2D.LineCap.Round, EndCap = Drawing2D.LineCap.Round, LineJoin = Drawing2D.LineJoin.Round };
            g.DrawLines(pen, [new Drawing.PointF(x - direction * leg, y - leg), new(x, y), new(x - direction * leg, y + leg)]);
            g.Restore(saved);
        }

        private void DrawGlyph(Forms.ToolStripItemTextRenderEventArgs args)
        {
            if (args.Item.Padding.Left <= menu.Scale(10))
                return;
            var g = args.Graphics;
            var saved = g.Save();
            using var pen = new Drawing.Pen(args.TextColor, 1.35f)
                { StartCap = Drawing2D.LineCap.Round, EndCap = Drawing2D.LineCap.Round, LineJoin = Drawing2D.LineJoin.Round };
            g.TranslateTransform(menu.Scale(10), (args.Item.Height - menu.Scale(16)) / 2f);
            var scale = menu.Scale(16) / 16f;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            switch (args.Item.Name)
            {
                case "Tray.Recent.syntax":
                    g.DrawRectangle(pen, 6, 1, 4, 4);
                    g.DrawLines(pen, [new(8, 5), new(8, 8), new(3, 8), new(3, 11)]);
                    g.DrawLines(pen, [new(8, 8), new(13, 8), new(13, 11)]);
                    g.DrawRectangle(pen, 1, 11, 4, 4);
                    g.DrawRectangle(pen, 11, 11, 4, 4);
                    break;
                case "Tray.Recent.chat":
                    g.DrawPolygon(pen, [new(2, 2), new(14, 2), new(14, 11), new(7, 11), new(3, 14), new(3, 11), new(2, 11)]);
                    break;
                case "Tray.More":
                    using (var dot = new Drawing.SolidBrush(args.TextColor))
                        for (var x = 2; x <= 12; x += 5)
                            g.FillEllipse(dot, x, 7, 2, 2);
                    break;
                case "Tray.Capture":
                    g.DrawLines(pen, [new Drawing.Point(1, 5), new(1, 1), new(5, 1)]);
                    g.DrawLines(pen, [new Drawing.Point(11, 1), new(15, 1), new(15, 5)]);
                    g.DrawLines(pen, [new Drawing.Point(15, 11), new(15, 15), new(11, 15)]);
                    g.DrawLines(pen, [new Drawing.Point(5, 15), new(1, 15), new(1, 11)]);
                    g.DrawLine(pen, 5, 8, 11, 8);
                    g.DrawLine(pen, 8, 5, 8, 11);
                    break;
                case "Chat.New":
                    g.DrawLine(pen, 8, 2, 8, 14);
                    g.DrawLine(pen, 2, 8, 14, 8);
                    break;
                case "Main.Exit":
                    g.DrawArc(pen, 2, 2, 12, 12, -50, 280);
                    g.DrawLine(pen, 8, 0, 8, 7);
                    break;
            }
            g.Restore(saved);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs args)
        {
            var inset = menu.Scale(7);
            var y = args.Item.Height / 2;
            using var pen = new Drawing.Pen(Colors.Line);
            args.Graphics.DrawLine(pen, inset, y, args.Item.Width - inset, y);
        }

        private static Drawing.Color ResourceColor(string key, Drawing.Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is not SolidColorBrush brush)
                return fallback;
            var color = brush.Color;
            return Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
        }
    }
}
