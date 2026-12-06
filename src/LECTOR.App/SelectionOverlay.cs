using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Lector.Core;

namespace Lector.App;

internal sealed class RegionSelectionService : IRegionSelectionService
{
    public async Task<PixelRect?> SelectAsync(ScreenFrame frame, IReadOnlyList<DisplayMonitor> monitors)
    {
        using var session = new SelectionSession(frame, monitors);
        return await session.SelectAsync();
    }

    private sealed class SelectionSession(ScreenFrame frame, IReadOnlyList<DisplayMonitor> monitors) : IDisposable
    {
        private readonly List<Overlay> windows = [];
        private readonly TaskCompletionSource<PixelRect?> selected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private NativePoint? start;
        private nint captureOwner;

        public Task<PixelRect?> SelectAsync()
        {
            var initial = Cursor();
            var viewports = monitors.Select(monitor => monitor.Bounds.Intersect(frame.Bounds))
                .Where(bounds => !bounds.IsEmpty).ToArray();
            if (viewports.Length == 0)
                throw new InvalidOperationException("No display is available for capture.");

            var keyboardMonitor = viewports.FirstOrDefault(bounds => initial.X >= bounds.X &&
                initial.X < bounds.Right && initial.Y >= bounds.Y && initial.Y < bounds.Bottom);
            if (keyboardMonitor.IsEmpty)
                keyboardMonitor = viewports[0];

            var bitmap = ImageFormats.ToBitmap(frame);
            Overlay? keyboardOwner = null;
            foreach (var visible in viewports)
            {
                var keyboardTarget = visible == keyboardMonitor;
                var window = new Overlay(this, bitmap, frame.Bounds, visible, keyboardTarget);
                windows.Add(window);
                window.ShowOnMonitor();
                if (keyboardTarget)
                    keyboardOwner = window;
            }

            (keyboardOwner ?? windows[0]).Activate();
            return selected.Task;
        }

        public void Begin(nint window, NativePoint position)
        {
            if (selected.Task.IsCompleted || captureOwner != 0)
                return;

            start = position;
            SetCapture(window);
            captureOwner = GetCapture() == window ? window : 0;
            Move(position);
        }

        public void Move(NativePoint position)
        {
            if (!start.HasValue || selected.Task.IsCompleted)
                return;

            var region = Selection(position);
            foreach (var window in windows)
                window.RenderSelection(region);
        }

        public void End(NativePoint position)
        {
            if (!start.HasValue || selected.Task.IsCompleted)
                return;

            var region = Selection(position);
            ReleasePointer();
            if (region.Width >= 4 && region.Height >= 4)
                selected.TrySetResult(region);
            else
                foreach (var window in windows)
                    window.RenderSelection(default);
        }

        public void Cancel() => selected.TrySetResult(null);

        public void LostCapture(nint window)
        {
            if (window == captureOwner)
                Cancel();
        }

        public void Dispose()
        {
            ReleasePointer();
            foreach (var window in windows)
                window.Close();
        }

        private void ReleasePointer()
        {
            start = null;
            var window = captureOwner;
            captureOwner = 0;
            if (window != 0 && GetCapture() == window)
                ReleaseCapture();
        }

        private PixelRect Selection(NativePoint end)
        {
            var origin = start.GetValueOrDefault();
            return DisplayCoordinateMapper.Select(origin.X, origin.Y, end.X, end.Y, frame.Bounds);
        }
    }

    private sealed class Overlay : Window
    {
        private readonly SelectionSession session;
        private readonly PixelRect monitor;
        private readonly Canvas canvas = new() { IsHitTestVisible = false };
        private readonly Rectangle[] shade = new Rectangle[4];
        private readonly Rectangle border = new() { Stroke = Brushes.White, StrokeThickness = 2 };
        private readonly TextBlock prompt = new()
        {
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(32, 42, 40)), Padding = new Thickness(9, 5, 9, 5),
            FontSize = 14
        };

        public Overlay(SelectionSession session, BitmapSource bitmap, PixelRect desktop, PixelRect monitor, bool keyboardTarget)
        {
            this.session = session;
            this.monitor = monitor;
            SetResourceReference(TitleProperty, "Capture.OverlayTitle");
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = keyboardTarget;
            ShowActivated = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = Cursors.Cross;
            Background = Brushes.Black;
            Width = 100;
            Height = 100;

            var image = new CroppedBitmap(bitmap, new Int32Rect(monitor.X - desktop.X,
                monitor.Y - desktop.Y, monitor.Width, monitor.Height));

            var grid = new Grid { ClipToBounds = true };
            grid.Children.Add(new Image { Source = image, Stretch = Stretch.Fill, SnapsToDevicePixels = true });
            grid.Children.Add(canvas);
            var fill = new SolidColorBrush(Color.FromArgb(135, 0, 0, 0));
            for (var index = 0; index < shade.Length; index++)
            {
                shade[index] = new Rectangle { Fill = fill };
                canvas.Children.Add(shade[index]);
            }
            canvas.Children.Add(border);
            canvas.Children.Add(prompt);
            Content = grid;
            SizeChanged += (_, _) => RenderSelection(default);
            PreviewKeyDown += (_, args) =>
            {
                if (args.Key == Key.Escape) { args.Handled = true; session.Cancel(); }
            };
            Closed += (_, _) => session.Cancel();
            SourceInitialized += (_, _) =>
            {
                ((HwndSource)PresentationSource.FromVisual(this)!).AddHook(ObserveWindow);
                Place();
            };
        }

        public void ShowOnMonitor()
        {
            Show();
            Place();
            RenderSelection(default);
        }

        public void RenderSelection(PixelRect selection)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var width = monitor.Width / dpi.DpiScaleX;
            var height = monitor.Height / dpi.DpiScaleY;
            var (x, y, w, h) = DisplayCoordinateMapper.ToMonitorDips(selection, monitor, dpi.DpiScaleX, dpi.DpiScaleY);
            if (w <= 0 || h <= 0)
            {
                SetRect(shade[0], 0, 0, width, height);
                foreach (var rect in shade.Skip(1))
                    SetRect(rect, 0, 0, 0, 0);
                SetRect(border, 0, 0, 0, 0);
            }
            else
            {
                SetRect(shade[0], 0, 0, width, y);
                SetRect(shade[1], 0, y + h, width, height - y - h);
                SetRect(shade[2], 0, y, x, h);
                SetRect(shade[3], x + w, y, width - x - w, h);
                SetRect(border, x, y, w, h);
            }

            if (w > 0 && h > 0)
                prompt.Text = Localizer.Text("Capture.OverlaySize", selection.Width, selection.Height);
            else
                prompt.SetResourceReference(TextBlock.TextProperty, "Capture.OverlayHint");
            prompt.Measure(new Size(width, double.PositiveInfinity));
            Canvas.SetLeft(prompt, w > 0 ? Math.Clamp(x, 8, Math.Max(8, width - prompt.DesiredSize.Width - 8)) : 14);
            Canvas.SetTop(prompt, y > 32 ? y - 32 : 12);
        }

        private void Place()
        {
            if (!SetWindowPos(new WindowInteropHelper(this).Handle, new nint(-1), monitor.X, monitor.Y,
                monitor.Width, monitor.Height, 0x0010))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        private nint ObserveWindow(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x007E) // WM_DISPLAYCHANGE
                session.Cancel();
            if (message == 0x0215) // WM_CAPTURECHANGED
                session.LostCapture(hwnd);

            switch (message)
            {
                case 0x0201: // WM_LBUTTONDOWN
                case 0x0203: // WM_LBUTTONDBLCLK
                    if (TryGetScreenPosition(hwnd, lParam, out var down))
                        session.Begin(hwnd, down);
                    handled = true;
                    break;
                case 0x0200: // WM_MOUSEMOVE
                    if (TryGetScreenPosition(hwnd, lParam, out var move))
                        session.Move(move);
                    handled = true;
                    break;
                case 0x0202: // WM_LBUTTONUP
                    if (TryGetScreenPosition(hwnd, lParam, out var up))
                        session.End(up);
                    handled = true;
                    break;
            }
            return 0;
        }

        private static bool TryGetScreenPosition(nint window, nint lParam, out NativePoint position)
        {
            // Each mouse message carries its own client coordinates, even when input is queued.
            var packed = (int)lParam;
            position = new NativePoint { X = (short)packed, Y = (short)(packed >> 16) };
            return ClientToScreen(window, ref position);
        }

        private static void SetRect(FrameworkElement element, double x, double y, double width, double height)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, y);
            element.Width = Math.Max(0, width);
            element.Height = Math.Max(0, height);
        }
    }

    private static NativePoint Cursor()
    {
        if (!GetCursorPos(out var point))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetCapture();

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
