using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Lector.Core;

namespace Lector.Infrastructure.Windows;

public sealed class SelectedTextCaptureProvider : ITextCaptureProvider
{
    private const string EngineName = "Windows UI Automation";
    private const uint RootWindow = 2;
    private const int MaximumAncestorDepth = 12;
    private const int MaximumTextLength = 65536;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(450);
    private int active;

    public async Task<OcrDocument?> TryCaptureAsync(CaptureSource source, PixelRect region,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.WindowHandle == 0 || region.IsEmpty || Interlocked.CompareExchange(ref active, 1, 0) != 0)
            return null;

        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeLimit.CancelAfter(Timeout);
        var stop = timeLimit.Token;
        // Run UI Automation calls off the UI thread. Its cross-process calls can outlive our timeout.
        var attempt = Task.Run(() =>
        {
            try
            {
                return ReadSelection(source.WindowHandle, region, stop);
            }
            catch (Exception exception) when (exception is ElementNotAvailableException
                or COMException or InvalidOperationException or UnauthorizedAccessException
                or ArgumentException or OperationCanceledException)
            {
                return null;
            }
            finally
            {
                Volatile.Write(ref active, 0);
            }
        });

        try
        {
            return await attempt.WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static OcrDocument? ReadSelection(nint window, PixelRect region, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var center = new NativePoint { X = region.X + region.Width / 2, Y = region.Y + region.Height / 2 };
        if (!PointBelongsToWindow(center, window))
            return null;

        var root = AutomationElement.FromHandle(window);
        var processId = root.Current.ProcessId;
        if (processId == Environment.ProcessId)
            return null;

        var element = AutomationElement.FromPoint(new Point(center.X, center.Y));
        for (var depth = 0; depth < MaximumAncestorDepth && element is not null; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = element.Current;
            if (info.ProcessId != processId || info.IsPassword || info.IsOffscreen)
                return null;

            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var found) && found is TextPattern pattern)
                return ReadRange(pattern, region, center, window, elapsed, cancellationToken);

            if (info.NativeWindowHandle == window)
                break;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }

        return null;
    }

    private static OcrDocument? ReadRange(TextPattern pattern, PixelRect region, NativePoint center, nint window,
        Stopwatch elapsed, CancellationToken cancellationToken)
    {
        var selection = pattern.GetSelection();
        if (selection.Length != 1)
            return null;

        var range = selection[0];
        var bounds = range.GetBoundingRectangles();
        if (bounds.Length == 0 || bounds.Any(rect =>
                rect.IsEmpty || rect.Left < region.X || rect.Top < region.Y ||
                rect.Right > region.Right || rect.Bottom > region.Bottom))
        {
            return null;
        }

        var covered = bounds[0];
        foreach (var rect in bounds.Skip(1))
            covered.Union(rect);
        if (!covered.Contains(center.X, center.Y))
            return null;

        // Bounding rectangles can omit invisible portions. Prove the whole selected range is visible.
        var fullyVisible = pattern.GetVisibleRanges().Any(visible =>
            range.CompareEndpoints(TextPatternRangeEndpoint.Start, visible, TextPatternRangeEndpoint.Start) >= 0 &&
            range.CompareEndpoints(TextPatternRangeEndpoint.End, visible, TextPatternRangeEndpoint.End) <= 0);
        if (!fullyVisible || !Equals(range.GetAttributeValue(TextPattern.IsHiddenAttribute), false))
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        if (!PointBelongsToWindow(center, window))
            return null;

        var text = range.GetText(MaximumTextLength + 1);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength)
            return null;

        var left = (int)Math.Floor(covered.Left) - region.X;
        var top = (int)Math.Floor(covered.Top) - region.Y;
        var right = (int)Math.Ceiling(covered.Right) - region.X;
        var bottom = (int)Math.Ceiling(covered.Bottom) - region.Y;
        var local = new PixelRect(left, top, right - left, bottom - top);
        return new OcrDocument(text, null, [new OcrLine(text, local)], EngineName, elapsed.Elapsed);
    }

    private static bool PointBelongsToWindow(NativePoint point, nint window)
    {
        var hit = WindowFromPoint(point);
        return hit != 0 && GetAncestor(hit, RootWindow) == window;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);
}
