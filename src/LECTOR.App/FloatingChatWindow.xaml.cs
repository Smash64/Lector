using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Lector.App.SentenceStudio;

namespace Lector.App;

public partial class FloatingChatWindow : Window
{
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmDisplayChange = 0x007e;
    private const int WindowDpiChanged = 0x02e0;
    private const int TransitionsForceDisabled = 3;
    private const uint MonitorDefaultToNearest = 2;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;

    private readonly ConversationManager _conversations;
    private readonly SentenceStudioSessions _studioSessions;
    private readonly string _placementPath;
    private readonly FloatingWindowPlacement? _restored;
    private HwndSource? _source;
    private double _expandedHeight;
    private bool _expanded;
    private bool _inSizeMove;
    private bool _exiting;

    internal FloatingChatWindow(ConversationManager conversations, string dataDirectory, SentenceStudioSessions studioSessions)
    {
        _conversations = conversations;
        _studioSessions = studioSessions;
        _placementPath = Path.Combine(dataDirectory, "floating-window.json");
        _restored = FloatingWindowPlacement.Read(_placementPath);

        InitializeComponent();
        DataContext = conversations;
        _conversations.PropertyChanged += ConversationStateChanged;
        Width = ClampDimension(_restored?.Width, Width, MinWidth, 1600);
        _expandedHeight = ClampDimension(_restored?.ExpandedHeight, 495, 280, 1400);
        Topmost = _restored?.Pinned ?? true;
        SetExpanded(_restored?.Expanded ?? false);
        UpdatePinButton();
        IsVisibleChanged += (_, _) => NotifySelectionState();
        StateChanged += (_, _) => NotifySelectionState();
        SizeChanged += (_, _) =>
        {
            if (IsVisible && !_inSizeMove)
                QueueFit();
        };
    }

    internal ChatSurface Surface => SurfaceHost;
    internal event Action<bool>? WorkspaceRequested;
    internal event Action? SyntaxWorkspaceRequested;
    internal event Action<bool>? SelectionStateChanged;

    internal void ShowChat(bool pin, bool activate)
    {
        if (_exiting)
            return;
        if (pin)
            SetPinned(true);
        if (_conversations.ShowStreaming && !_expanded && !_studioSessions.IsOpen(this))
            SetExpanded(true);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        var firstShow = _source is null;
        if (!IsVisible)
            Show();
        if (firstShow)
            FitToWorkArea(_restored?.Left, _restored?.Top, usePointer: _restored is null);
        if (_source is not null)
            SetWindowPos(_source.Handle, Topmost ? new nint(-1) : 0, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
        if (activate)
            Activate();
        QueueFit();
    }

    internal void SetClipboardAction(bool show) => Surface.ShowClipboardAction(show);

    internal void CloseForExit()
    {
        _exiting = true;
        _studioSessions.Hide(this);
        NotifySelectionState();
        PersistPlacement();
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        if (_source is not null)
        {
            var disabled = 1;
            DwmSetWindowAttribute(_source.Handle, TransitionsForceDisabled, in disabled, sizeof(int));
            _source.AddHook(WindowProc);
        }
        FitToWorkArea(_restored?.Left, _restored?.Top, usePointer: _restored is null);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_exiting)
            return;
        e.Cancel = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_exiting)
                HideWithPlacement();
        }));
    }

    protected override void OnClosed(EventArgs e)
    {
        _conversations.PropertyChanged -= ConversationStateChanged;
        _source = null;
        base.OnClosed(e);
    }

    private void ConversationStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConversationManager.ShowStreaming) || !_conversations.ShowStreaming ||
            !IsVisible || _exiting || _expanded || _studioSessions.IsOpen(this))
            return;
        SetExpanded(true);
        QueueFit();
    }

    private void SetExpanded(bool expanded)
    {
        if (_expanded && ActualHeight > 0)
            _expandedHeight = ActualHeight;
        _expanded = expanded;
        Surface.SetCompact(!expanded);
        if (expanded)
        {
            SizeToContent = SizeToContent.Manual;
            MinHeight = 280;
            Height = Math.Max(MinHeight, _expandedHeight);
        }
        else
        {
            MinHeight = 142;
            SizeToContent = SizeToContent.Height;
        }
        ExpandGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, expanded ? "Icon.Collapse" : "Icon.Expand");
        UseButtonLabel(ExpandButton, expanded ? "Chat.Collapse" : "Chat.Expand");
    }

    private void UpdatePinButton()
    {
        if (Topmost)
            PinButton.SetResourceReference(Control.BackgroundProperty, "AccentSoft");
        else
            PinButton.ClearValue(Control.BackgroundProperty);
        UseButtonLabel(PinButton, Topmost ? "Chat.Unpin" : "Chat.Pin");
    }

    private static void UseButtonLabel(Button button, string key)
    {
        button.SetResourceReference(ToolTipService.ToolTipProperty, key);
        button.SetResourceReference(AutomationProperties.NameProperty, key);
    }

    private void QueueFit(bool snap = false, bool persist = false) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
    {
        if (_exiting || !IsVisible || _inSizeMove)
            return;
        FitToWorkArea(snap: snap);
        if (persist)
            PersistPlacement();
    }));

    private nint WindowProc(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case WmEnterSizeMove:
                _inSizeMove = true;
                break;
            case WmExitSizeMove:
                _inSizeMove = false;
                QueueFit(snap: true, persist: true);
                break;
            case WmDisplayChange:
            case WindowDpiChanged:
                if (!_inSizeMove)
                    QueueFit();
                break;
        }
        return 0;
    }

    private void FitToWorkArea(int? savedX = null, int? savedY = null, bool usePointer = false, bool snap = false)
    {
        if (_source is null || WindowState != WindowState.Normal || !GetWindowRect(_source.Handle, out var current) ||
            current.Width <= 0 || current.Height <= 0)
            return;

        var window = _source.Handle;
        var monitor = savedX is int x && savedY is int y
            ? MonitorFromPoint(new NativePoint(x, y), MonitorDefaultToNearest)
            : usePointer && GetCursorPos(out var cursor)
                ? MonitorFromPoint(cursor, MonitorDefaultToNearest)
                : MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return;

        var work = info.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
            return;
        var width = Math.Min(current.Width, work.Width);
        var height = Math.Min(current.Height, work.Height);
        var gap = Math.Max(12, (int)Math.Round(GetDpiForWindow(window) * 14.0 / 96));
        var left = savedX ?? (usePointer ? work.Right - width - gap : current.Left);
        var top = savedY ?? (usePointer ? work.Bottom - height - gap : current.Top);
        left = ClampEdge(left, work.Left, work.Right - width, snap ? gap : 0);
        top = ClampEdge(top, work.Top, work.Bottom - height, snap ? gap : 0);

        if (left != current.Left || top != current.Top || width != current.Width || height != current.Height)
            SetWindowPos(window, 0, left, top, width, height, NoZOrder | NoActivate);
    }

    private static int ClampEdge(int value, int min, int max, int snapDistance)
    {
        var clamped = Math.Clamp(value, min, max);
        var lower = clamped - min;
        var upper = max - clamped;
        return Math.Min(lower, upper) <= snapDistance ? (lower <= upper ? min : max) : clamped;
    }

    private void PersistPlacement()
    {
        if (_source is null || WindowState != WindowState.Normal || !GetWindowRect(_source.Handle, out var current))
            return;
        if (_expanded && ActualHeight > 0)
            _expandedHeight = ActualHeight;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        new FloatingWindowPlacement(current.Left, current.Top, width, _expandedHeight, Topmost, _expanded).Write(_placementPath);
    }

    private static double ClampDimension(double? value, double fallback, double minimum, double maximum) =>
        value is double number && double.IsFinite(number) ? Math.Clamp(number, minimum, maximum) : fallback;

    internal void HideWithPlacement()
    {
        PersistPlacement();
        Hide();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void New_Click(object sender, RoutedEventArgs e) => _conversations.StartNewDraft();
    private async void Rename_Click(object sender, RoutedEventArgs e) => await ConversationDialogs.RenameAsync(this, _conversations);
    private void Workspace_Click(object sender, RoutedEventArgs e) => WorkspaceRequested?.Invoke(false);
    private void Home_Click(object sender, RoutedEventArgs e) => WorkspaceRequested?.Invoke(true);
    private void SentenceStudio_Click(object sender, RoutedEventArgs e)
    {
        if (SyntaxWorkspaceRequested is { } open) open();
        else _studioSessions.Show(this, ChatNavigation, SentenceStudioHost, _conversations);
    }
    private void Hide_Click(object sender, RoutedEventArgs e) => HideWithPlacement();

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        SetPinned(!Topmost);
        PersistPlacement();
    }

    private void SetPinned(bool pinned)
    {
        if (Topmost == pinned)
            return;
        Topmost = pinned;
        UpdatePinButton();
        NotifySelectionState();
    }

    private void NotifySelectionState() =>
        SelectionStateChanged?.Invoke(!_exiting && IsVisible && Topmost && WindowState != WindowState.Minimized &&
            !_studioSessions.IsOpen(this));

    private void SentenceStudioHost_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => NotifySelectionState();

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(!_expanded);
        QueueFit(persist: true);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        if (!_studioSessions.TryEscape(this))
            HideWithPlacement();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int valueSize);
}
