using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Lector.App;

public sealed class ReplyTextView : RichTextBox
{
    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(ReplyTextView),
        new FrameworkPropertyMetadata("", (target, _) => ((ReplyTextView)target).QueueRender()));

    public static readonly DependencyProperty IsStreamingProperty =
        DependencyProperty.Register(nameof(IsStreaming), typeof(bool), typeof(ReplyTextView),
            new FrameworkPropertyMetadata(false, (target, _) => ((ReplyTextView)target).QueueRender()));

    private readonly DispatcherTimer renderTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(55)
    };
    private string? renderedText;
    private double renderedFontSize;

    public ReplyTextView()
    {
        IsReadOnly = true;
        IsUndoEnabled = false;
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(ForegroundProperty, "Ink");
        Document.PagePadding = new Thickness(0);
        Loaded += (_, _) => QueueRender();
        Unloaded += (_, _) => renderTimer.Stop();
        IsVisibleChanged += (_, _) => QueueRender();
        renderTimer.Tick += (_, _) =>
        {
            if (!IsMouseCaptureWithin)
                RenderReply();
        };
    }

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ForegroundProperty && IsLoaded && renderedText is { } text &&
            (text.Contains('$') || text.Contains(@"\(") || text.Contains(@"\[")))
        {
            // Ordinary runs already use dynamic resources. Only formulas bake the ink into a drawing.
            renderedText = null;
            QueueRender();
        }
        else if (e.Property == FontSizeProperty && IsLoaded)
            QueueRender();
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        // The transcript owns scrolling, including when the pointer is over a reply.
        if (VisualTreeHelper.GetParent(this) is UIElement parent)
        {
            e.Handled = true;
            parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = MouseWheelEvent
            });
        }
    }

    private void QueueRender()
    {
        if (!IsLoaded || !IsVisible)
        {
            renderTimer.Stop();
            return;
        }

        if (!IsStreaming || string.IsNullOrEmpty(renderedText))
            RenderReply();
        else if (!renderTimer.IsEnabled)
            renderTimer.Start();
    }

    private void RenderReply()
    {
        renderTimer.Stop();
        var text = SourceText ?? "";
        if (renderedText == text && renderedFontSize == FontSize)
            return;

        var document = ReplyMarkdown.Create(text, FontSize);
        document.SetResourceReference(TextElement.ForegroundProperty, "Ink");
        Document = document;
        renderedText = text;
        renderedFontSize = FontSize;
    }
}
