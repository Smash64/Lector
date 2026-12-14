using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Lector.App.SentenceStudio;

public static partial class SentenceCardNumbers
{
    public static readonly DependencyProperty BodyProperty = DependencyProperty.RegisterAttached("Body",
        typeof(object), typeof(SentenceCardNumbers),
        new PropertyMetadata(null, (sender, change) =>
        {
            if (sender is TextBlock text && change.NewValue is SentenceCardBody body)
                SetText(text, body.Text, body.Marks);
        }));

    public static void SetBody(DependencyObject element, object value) => element.SetValue(BodyProperty, value);
    public static object GetBody(DependencyObject element) => element.GetValue(BodyProperty);

    internal static void SetText(TextBlock target, string text, IReadOnlyList<SentenceCardMark> marks)
    {
        if (marks.Count == 0)
        {
            target.Text = text;
            return;
        }
        target.Inlines.Clear();
        foreach (var (part, marker) in Parts(text, marks))
        {
            var run = new Run(part);
            if (marker)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentInk");
                run.FontWeight = FontWeights.SemiBold;
            }
            target.Inlines.Add(run);
        }
    }
}
