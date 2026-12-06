using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Lector.Infrastructure.Windows;

public sealed partial class WindowsSelectionCapture
{
    public sealed record SelectionResult(string? Text, bool AllowCopyFallback);

    private const uint RootWindow = 2;
    private const uint UnicodeTextFormat = 13;
    private const int MaximumAncestors = 64;
    private const int MaximumDocumentSearchDepth = 8;
    private const int MaximumDocumentSearchElements = 72;
    private const int MaximumRanges = 32;
    private const int MaximumCharacters = 65_536;
    private const int LeftButton = 0x01;
    private const int RightButton = 0x02;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly SelectionResult SelectionUnavailable = new(null, true);
    private static readonly SelectionResult SelectionBlocked = new(null, false);
    private readonly SemaphoreSlim selectionAccess = new(1, 1);
    private readonly SemaphoreSlim clipboardAccess = new(1, 1);

    public async Task<string?> TryCaptureAsync(nint sourceWindow, CancellationToken ct) =>
        (await TryCaptureWithStatusAsync(sourceWindow, ct).ConfigureAwait(false)).Text;

    public async Task<SelectionResult> TryCaptureWithStatusAsync(nint sourceWindow, CancellationToken ct) =>
        await ReadAsync(selectionAccess, stop => ReadSelection(sourceWindow, stop), ct).ConfigureAwait(false)
        ?? SelectionUnavailable;

    public nint GetCompletedSelectionWindow()
    {
        // Avoid reading transient selections during a mouse drag.
        if (GetAsyncKeyState(LeftButton) < 0 || GetAsyncKeyState(RightButton) < 0)
            return 0;
        var window = GetForegroundWindow();
        return GetWindowThreadProcessId(window, out var processId) != 0 && processId != Environment.ProcessId
            ? window : 0;
    }

    public Task<string?> TryReadClipboardAsync(CancellationToken ct) =>
        ReadAsync(clipboardAccess, ReadClipboard, ct);

    private static async Task<T?> ReadAsync<T>(SemaphoreSlim access, Func<CancellationToken, T?> read,
        CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!access.Wait(0))
            return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ReadTimeout);
        var stop = limit.Token;
        // Providers can outlive the timeout. Keep their slot occupied until the native call returns.
        var operation = Task.Run(() =>
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                return read(stop);
            }
            catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or
                ExternalException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
            {
                return null;
            }
            finally
            {
                access.Release();
            }
        });

        try
        {
            var result = await operation.WaitAsync(stop).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static SelectionResult ReadSelection(nint window, CancellationToken stop)
    {
        if (window == 0 || GetForegroundWindow() != window ||
            GetWindowThreadProcessId(window, out var processId) == 0 || processId == Environment.ProcessId)
        {
            return SelectionBlocked;
        }

        var focus = FindAutomationElement(() => AutomationElement.FocusedElement);
        var focusedBranch = FindBranch(focus, window, processId, stop, out var protectedElement);
        if (protectedElement)
            return SelectionBlocked;
        var selected = ReadPatterns(focusedBranch, window, focus, stop);
        if (selected != SelectionUnavailable)
            return selected;

        // A viewer can leave keyboard focus on its surrounding pane.
        // Follow the pointing location independently of the keyboard focus provider.
        if (GetCursorPos(out var cursor))
        {
            var pointedWindow = WindowFromPoint(cursor);
            if (GetAncestor(pointedWindow, RootWindow) == window)
            {
                selected = ReadPointerSelection(window, processId, pointedWindow, cursor, focus, stop);
                if (selected != SelectionUnavailable)
                    return selected;
            }
        }

        var focused = focusedBranch.FirstOrDefault(item => IsDocumentHost(item.Type) && item.Type != ControlType.Window).Element;
        return focused is not null
            ? ReadPatterns(FindDocuments(focused, null, window, stop), window, focus, stop)
            : SelectionUnavailable;
    }

    private static SelectionResult ReadPointerSelection(nint window, uint processId, nint pointedWindow,
        NativePoint cursor, AutomationElement? focus, CancellationToken stop)
    {
        var point = new Point(cursor.X, cursor.Y);
        var hit = FindAutomationElement(() => AutomationElement.FromPoint(point));
        var branch = FindBranch(hit, window, processId, stop, out var protectedElement);
        if (protectedElement)
            return SelectionBlocked;

        var selected = ReadPatterns(branch.Where(item => IsDocumentHost(item.Type) || item.Type == ControlType.Text),
            window, focus, stop);
        if (selected != SelectionUnavailable)
            return selected;

        // Embedded document providers can expose their own child HWND without a
        // complete UIA parent chain back to the main application window.
        var nativeHost = FindAutomationElement(() => AutomationElement.FromHandle(pointedWindow));
        var nativeBranch = FindBranch(nativeHost, window, processId, stop, out protectedElement);
        if (protectedElement)
            return SelectionBlocked;

        var host = branch.FirstOrDefault(item => IsDocumentHost(item.Type)).Element;
        nativeHost = nativeBranch.FirstOrDefault().Element;
        if (host is not null)
        {
            selected = ReadPatterns(FindDocuments(host, point, window, stop), window, focus, stop);
            if (selected != SelectionUnavailable)
                return selected;
        }
        if (nativeHost is null || (host is not null && Automation.Compare(host, nativeHost)))
            return SelectionUnavailable;

        selected = ReadPatterns(nativeBranch.Take(1), window, focus, stop);
        return selected != SelectionUnavailable
            ? selected
            : ReadPatterns(FindDocuments(nativeHost, point, window, stop), window, focus, stop);
    }

    private static List<(AutomationElement Element, ControlType Type)> FindBranch(
        AutomationElement? element, nint window, uint processId, CancellationToken stop, out bool protectedElement)
    {
        protectedElement = false;
        var branch = new List<(AutomationElement, ControlType)>();
        var anchored = false;
        try
        {
            for (var depth = 0; depth < MaximumAncestors && element is not null; depth++)
            {
                stop.ThrowIfCancellationRequested();
                var info = element.Current;
                var handle = (nint)info.NativeWindowHandle;
                if (handle != 0 && GetAncestor(handle, RootWindow) != window)
                    return anchored ? branch : [];
                if (info.IsPassword)
                {
                    protectedElement = true;
                    return [];
                }
                if (!IsVisibleExternalElement(info))
                    return [];

                branch.Add((element, info.ControlType));
                if (handle == window)
                    return info.ProcessId == processId ? branch : [];
                if (handle != 0)
                    anchored = true;

                element = TreeWalker.RawViewWalker.GetParent(element);
            }
        }
        catch (Exception error) when (IsUnavailableAutomation(error)) { }

        return anchored ? branch : [];
    }

    private static AutomationElement? FindAutomationElement(Func<AutomationElement?> read)
    {
        try { return read(); }
        catch (Exception error) when (IsUnavailableAutomation(error)) { return null; }
    }

    private static bool IsUnavailableAutomation(Exception error) =>
        error is ElementNotAvailableException or InvalidOperationException or COMException;

    private static bool IsVisibleExternalElement(AutomationElement.AutomationElementInformation info) =>
        info.ProcessId > 0 && info.ProcessId != Environment.ProcessId && !info.IsPassword && !info.IsOffscreen;

    private static bool IsDocumentHost(ControlType type) =>
        type == ControlType.Pane || type == ControlType.Group || type == ControlType.Document ||
        type == ControlType.Window || type == ControlType.Custom;

    private static IEnumerable<(AutomationElement Element, ControlType Type)> FindDocuments(
        AutomationElement host, Point? point, nint window, CancellationToken stop)
    {
        var pending = new Queue<(AutomationElement Element, int Depth)>();
        pending.Enqueue((host, 0));
        var visited = 0;
        var walker = TreeWalker.RawViewWalker;
        while (pending.TryDequeue(out var parent) && visited < MaximumDocumentSearchElements)
        {
            stop.ThrowIfCancellationRequested();
            for (var child = walker.GetFirstChild(parent.Element);
                 child is not null && visited < MaximumDocumentSearchElements;
                 child = walker.GetNextSibling(child))
            {
                stop.ThrowIfCancellationRequested();
                visited++;
                var info = child.Current;
                var handle = (nint)info.NativeWindowHandle;
                if (!IsVisibleExternalElement(info) || (handle != 0 && GetAncestor(handle, RootWindow) != window))
                    continue;
                var bounds = info.BoundingRectangle;
                if (point is Point location && bounds.Width > 0 && bounds.Height > 0 && !bounds.Contains(location))
                    continue;
                if (info.ControlType == ControlType.Document || info.ControlType == ControlType.Pane ||
                    info.ControlType == ControlType.Custom)
                    yield return (child, info.ControlType);
                if (parent.Depth + 1 < MaximumDocumentSearchDepth)
                    pending.Enqueue((child, parent.Depth + 1));
            }
        }
    }

    private static SelectionResult ReadPatterns(
        IEnumerable<(AutomationElement Element, ControlType Type)> elements, nint window,
        AutomationElement? focus, CancellationToken stop)
    {
        foreach (var (element, _) in elements)
        {
            stop.ThrowIfCancellationRequested();
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var candidate) && candidate is TextPattern pattern)
            {
                var selected = ReadRanges(pattern, window, focus, stop);
                if (selected != SelectionUnavailable)
                    return selected;
            }
        }
        return SelectionUnavailable;
    }

    private static SelectionResult ReadRanges(
        TextPattern pattern, nint window, AutomationElement? focus, CancellationToken stop)
    {
        if (!HasSameFocus(window, focus))
            return SelectionBlocked;
        TextPatternRange[]? ranges;
        try { ranges = pattern.GetSelection(); }
        catch (Exception error) when (IsUnavailableAutomation(error)) { return SelectionUnavailable; }
        if (ranges is null or { Length: 0 })
            return SelectionUnavailable;
        if (ranges.Length > MaximumRanges)
            return SelectionBlocked;

        var segments = new List<string>(ranges.Length);
        var remaining = MaximumCharacters;
        foreach (var range in ranges)
        {
            stop.ThrowIfCancellationRequested();
            if (range.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0)
                continue;

            object hidden;
            try { hidden = range.GetAttributeValue(TextPattern.IsHiddenAttribute); }
            catch (Exception error) when (IsUnavailableAutomation(error)) { return SelectionBlocked; }
            if (hidden is true || ReferenceEquals(hidden, TextPattern.MixedAttributeValue))
                return SelectionBlocked;

            stop.ThrowIfCancellationRequested();
            var separator = segments.Count == 0 ? 0 : Environment.NewLine.Length;
            var text = range.GetText(Math.Max(0, remaining - separator) + 1);
            if (string.IsNullOrWhiteSpace(text))
                continue;
            if (text.Length + separator > remaining)
                return SelectionBlocked;

            segments.Add(text);
            remaining -= text.Length + separator;
        }

        stop.ThrowIfCancellationRequested();
        if (!HasSameFocus(window, focus))
            return SelectionBlocked;
        return segments.Count == 0 ? SelectionUnavailable : new SelectionResult(string.Join(Environment.NewLine, segments), false);
    }

    private static bool HasSameFocus(nint window, AutomationElement? focus)
    {
        if (GetForegroundWindow() != window)
            return false;

        var current = FindAutomationElement(() => AutomationElement.FocusedElement);
        return current is null ? focus is null : focus is not null && Automation.Compare(focus, current);
    }

    private static string? ReadClipboard(CancellationToken stop)
    {
        // The user explicitly copies in the source application. This fallback only reads the clipboard.
        if (!OpenClipboard(0))
            return null;

        try { return ReadOpenedClipboard(stop); }
        finally { CloseClipboard(); }
    }

    private static string? ReadOpenedClipboard(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var data = GetClipboardData(UnicodeTextFormat);
        if (data == 0)
            return null;

        var count = (int)Math.Min((ulong)GlobalSize(data) / sizeof(char), MaximumCharacters + 1UL);
        if (count == 0)
            return null;

        stop.ThrowIfCancellationRequested();
        var address = GlobalLock(data);
        if (address == 0)
            return null;

        try
        {
            var content = Marshal.PtrToStringUni(address, count);
            var terminator = content?.IndexOf('\0') ?? -1;
            if (terminator <= 0)
                return null;

            var text = content![..terminator];
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        finally { GlobalUnlock(data); }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint memory);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);
}
