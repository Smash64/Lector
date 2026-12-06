using System.ComponentModel;
using Lector.Core;

namespace Lector.App;

public sealed class TranscriptMessage : INotifyPropertyChanged
{
    internal TranscriptMessage(ChatMessage? message = null)
    {
        Role = message?.Role ?? ChatRole.Assistant;
        IsStreaming = message is null;
        Text = message?.Text ?? "";
        Attachments = message?.Attachments ?? [];
    }

    public ChatRole Role { get; }
    public string Text { get; private set; }
    public bool IsStreaming { get; private set; }
    public IReadOnlyList<ChatAttachment> Attachments { get; private set; }
    public bool HasContent => !string.IsNullOrWhiteSpace(Text) || Attachments.Count > 0 || !IsStreaming;
    public double MinimumHeight { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetText(string text)
    {
        if (Text == text)
            return;
        var hadContent = HasContent;
        Text = text;
        Notify(nameof(Text));
        if (HasContent != hadContent)
            Notify(nameof(HasContent));
    }

    internal void Complete(ChatMessage message)
    {
        Attachments = message.Attachments;
        IsStreaming = false;
        SetText(message.Text);
        Notify(nameof(Attachments));
        Notify(nameof(IsStreaming));
        Notify(nameof(HasContent));
    }

    internal void SetMinimumHeight(double height)
    {
        if (MinimumHeight == height)
            return;
        MinimumHeight = height;
        Notify(nameof(MinimumHeight));
    }

    private void Notify(string property) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
