using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Lector.App;

internal sealed class TrayContextMenu : Forms.ContextMenuStrip
{
    private readonly Action openWorkspace;
    private readonly Drawing.Font menuFont;

    internal TrayContextMenu(Action openWorkspace)
    {
        this.openWorkspace = openWorkspace;
        ShowImageMargin = false;
        ShowCheckMargin = false;
        DropShadowEnabled = true;
        menuFont = new Drawing.Font(Drawing.SystemFonts.MenuFont?.FontFamily ?? Drawing.FontFamily.GenericSansSerif, 10);
        Font = menuFont;
        Renderer = new MenuRenderer(this);
    }

    internal void ActivateFromIcon(object? sender, Forms.MouseEventArgs args)
    {
        if (args.Button == Forms.MouseButtons.Left && args.Clicks == 1)
            openWorkspace();
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        // Use the same palette as the WPF workspace, also when the workspace is hidden.
        var palette = ((MenuRenderer)Renderer).ReadPalette();
        SuspendLayout();
        try
        {
            BackColor = palette.Surface;
            ForeColor = palette.Ink;
            Padding = new Forms.Padding(Scale(6));
            MinimumSize = new Drawing.Size(Scale(198), 0);
            foreach (Forms.ToolStripItem item in Items)
            {
                item.Margin = Forms.Padding.Empty;
                item.ForeColor = item.Name == "Main.Exit" ? palette.Danger : palette.Ink;
                if (item is Forms.ToolStripMenuItem)
                    item.Padding = new Forms.Padding(Scale(10), Scale(6), Scale(12), Scale(6));
            }
        }
        finally { ResumeLayout(performLayout: true); }
        base.OnOpening(args);
    }

    protected override void OnSizeChanged(EventArgs args)
    {
        base.OnSizeChanged(args);
        if (ClientSize.Width <= 1 || ClientSize.Height <= 1)
            return;

        using var shape = RoundedRect(ClientRectangle, Scale(11));
        var previous = Region;
        Region = new Drawing.Region(shape);
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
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
        Drawing.Color Highlight, Drawing.Color HighlightInk, Drawing.Color Danger, Drawing.Color Disabled);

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
                ResourceColor("DangerInk", Drawing.SystemColors.WindowText), ResourceColor("ActionDisabledInk", Drawing.SystemColors.GrayText));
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
            args.TextColor = !args.Item.Enabled ? Colors.Disabled
                : args.Item.Selected ? Colors.HighlightInk
                : args.Item.ForeColor;
            base.OnRenderItemText(args);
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
