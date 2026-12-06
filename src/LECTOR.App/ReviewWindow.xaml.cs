using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lector.Core;

namespace Lector.App;

public partial class ReviewWindow : Window
{
    private readonly Func<CancellationToken, Task<OcrDocument>> recognize;
    private readonly Func<bool, bool, string, Task<bool>> attach;
    private readonly CaptureSource source;
    private readonly string engine;
    private readonly CancellationTokenSource cancellation = new();
    private OcrDocument? document;
    private bool zoomed;
    private bool working;
    private bool attaching;
    private bool closed;
    public bool Attached { get; private set; }

    internal ReviewWindow(BitmapSource image, CaptureSource source, bool keepImage, string engine,
        Func<CancellationToken, Task<OcrDocument>> recognize,
        Func<bool, bool, string, Task<bool>> attach)
    {
        this.source = source;
        this.engine = engine;
        this.recognize = recognize;
        this.attach = attach;
        InitializeComponent();
        Preview.Source = image;
        KeepImage.IsChecked = keepImage;
        UpdateLocalizedText();
        Localizer.Changed += OnLanguageChanged;
        ContentRendered += FirstRender;
        Closing += (_, args) => args.Cancel = attaching;
        Closed += (_, _) =>
        {
            closed = true;
            Localizer.Changed -= OnLanguageChanged;
            cancellation.Cancel();
            cancellation.Dispose();
        };
    }

    private void OnLanguageChanged(object? sender, EventArgs args) => UpdateLocalizedText();

    private void UpdateLocalizedText()
    {
        var image = (BitmapSource)Preview.Source;
        var size = Localizer.Text("Capture.Size", image.PixelWidth, image.PixelHeight);
        SourceText.Text = string.Join(" · ", new[] { source.App, source.WindowTitle, size }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        UpdateTextStatus();
    }

    private async void FirstRender(object? sender, EventArgs args)
    {
        ContentRendered -= FirstRender;
        await RecognizeAsync();
    }

    private async void Retry_Click(object sender, RoutedEventArgs args)
    {
        if (ExtractedInput.Text != (document?.FullText ?? "") &&
            !LocalizedDialog.Confirm(this, "Capture.RecognizeAgain", "Capture.RecognizeAgainPrompt"))
            return;

        await RecognizeAsync();
    }

    private async Task RecognizeAsync()
    {
        if (working || attaching)
            return;

        working = true;
        RetryButton.IsEnabled = false;
        AttachButton.IsEnabled = false;
        ExtractedInput.IsReadOnly = true;
        SetStatus("Capture.Processing");
        try
        {
            var result = await recognize(cancellation.Token);
            if (closed)
                return;

            document = result;
            ExtractedInput.Text = result.FullText;
            SetStatus(string.IsNullOrWhiteSpace(result.FullText) ? "Capture.NoText" : "Capture.ReviewRequired");
        }
        catch (OperationCanceledException) when (closed) { }
        catch (OcrUnavailableException error)
        {
            if (!closed)
                SetStatus(error.InnerException?.HResult == unchecked((int)0x80073D54)
                    ? "Capture.IdentityRequired" : "Capture.Unavailable");
        }
        catch (Exception)
        {
            if (!closed)
                SetStatus("Capture.RecognitionFailed");
        }
        finally
        {
            working = false;
            if (!closed)
            {
                RetryButton.IsEnabled = true;
                AttachButton.IsEnabled = true;
                ExtractedInput.IsReadOnly = false;
                UpdateTextStatus();
            }
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs args)
    {
        if (!working && !attaching)
            ExtractedInput.Clear();
    }

    private void Text_Changed(object sender, TextChangedEventArgs args) => UpdateTextStatus();

    private void UpdateTextStatus()
    {
        if (TextStatus is not null && ExtractedInput is not null)
        {
            TextStatus.Text = Localizer.Text("Capture.TextStatus", Localizer.EngineLabel(document?.Engine ?? engine),
                document?.Language ?? Localizer.Text("Capture.NoLanguage"), ExtractedInput.Text.Length);
        }
    }

    private void SetStatus(string key) => ReviewStatus.SetResourceReference(TextBlock.TextProperty, key);

    private void Copy_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (ExtractedInput.Text.Length > 0)
            {
                Clipboard.SetText(ExtractedInput.Text);
                SetStatus("Common.Copied");
            }
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            SetStatus("Common.ClipboardBusy");
        }
    }

    private void AttachMenu_Click(object sender, RoutedEventArgs args)
    {
        if (!working && !attaching && AttachButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = AttachButton;
            menu.IsOpen = true;
        }
    }

    private async void AttachCurrent_Click(object sender, RoutedEventArgs args) => await AttachAsync(newChat: false);
    private async void AttachNew_Click(object sender, RoutedEventArgs args) => await AttachAsync(newChat: true);

    private async Task AttachAsync(bool newChat)
    {
        if (working || attaching)
            return;
        var keepImage = KeepImage.IsChecked == true;
        var text = KeepText.IsChecked == true ? ExtractedInput.Text.Trim() : "";
        if (!keepImage && text.Length == 0)
        {
            SetStatus("Chat.NoCaptureAttachment");
            return;
        }

        attaching = true;
        AttachButton.IsEnabled = CancelButton.IsEnabled = false;
        try
        {
            if (await attach(newChat, keepImage, text))
            {
                Attached = true;
                attaching = false;
                DialogResult = true;
            }
            else
            {
                SetStatus("Chat.AttachmentFailed");
            }
        }
        catch (Exception) { SetStatus("Chat.AttachmentFailed"); }
        finally
        {
            attaching = false;
            if (!closed)
                AttachButton.IsEnabled = CancelButton.IsEnabled = true;
        }
    }

    private void Zoom_Click(object sender, RoutedEventArgs args)
    {
        zoomed = !zoomed;
        Preview.Stretch = zoomed ? Stretch.None : Stretch.Uniform;
        ImageScroller.HorizontalScrollBarVisibility = zoomed ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ImageScroller.VerticalScrollBarVisibility = zoomed ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }
}
