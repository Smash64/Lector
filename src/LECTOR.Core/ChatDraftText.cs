namespace Lector.Core;

public readonly record struct DraftTextEdit(int Offset, int RemovedLength, int AddedLength);

public sealed class ChatDraftText
{
    private readonly record struct Selection(int Start, int End, int SeparatorLength);
    private static readonly string Separator = Environment.NewLine + Environment.NewLine;
    private readonly Dictionary<Guid, Selection> selections = [];

    public string Text { get; private set; } = "";

    public bool TryAppendSelection(Guid id, string text, int maximumLength)
    {
        var empty = string.IsNullOrWhiteSpace(Text);
        var start = empty ? 0 : Text.Length + Separator.Length;
        if (text.Length > maximumLength - start)
            return false;

        if (empty)
            Clear();
        Text = empty ? text : Text + Separator + text;
        selections.Add(id, new Selection(start, start + text.Length, empty ? 0 : Separator.Length));
        return true;
    }

    public void Edit(string text, IEnumerable<DraftTextEdit> edits)
    {
        if (Text == text)
            return;
        if (selections.Count == 0)
        {
            Text = text;
            return;
        }

        // WPF reports offsets in the order the edits apply to the current text.
        var length = Text.Length;
        var matched = false;
        foreach (var edit in edits.OrderBy(edit => edit.Offset))
        {
            if (edit.Offset < 0 || edit.Offset > length || edit.RemovedLength < 0 ||
                edit.RemovedLength > length - edit.Offset || edit.AddedLength < 0)
            {
                matched = false;
                break;
            }
            MoveSelections(edit);
            length += edit.AddedLength - edit.RemovedLength;
            matched = true;
        }
        if (!matched || length != text.Length)
            selections.Clear();

        Text = text;
    }

    public bool RemoveSelection(Guid id)
    {
        if (!selections.Remove(id, out var selection))
            return false;

        var start = selection.Start - selection.SeparatorLength;
        var end = selection.End;
        if (start == 0)
        {
            // The separator before a following selection is redundant at the start of a draft.
            foreach (var following in selections.Values)
            {
                if (following.SeparatorLength > 0 && following.Start - following.SeparatorLength == end)
                {
                    end = following.Start;
                    break;
                }
            }
        }
        if (start == end)
            return false;

        Text = Text.Remove(start, end - start);
        MoveSelections(new DraftTextEdit(start, end - start, 0));
        return true;
    }

    public void Clear()
    {
        Text = "";
        selections.Clear();
    }

    private void MoveSelections(DraftTextEdit edit)
    {
        var editEnd = edit.Offset + edit.RemovedLength;
        var delta = edit.AddedLength - edit.RemovedLength;
        foreach (var (id, selection) in selections.ToArray())
        {
            if (edit.Offset >= selection.End)
                continue;

            var separator = selection.SeparatorLength;
            var separatorStart = selection.Start - separator;
            if ((edit.Offset < selection.Start && editEnd > separatorStart) ||
                (edit.RemovedLength == 0 && edit.AddedLength > 0 && edit.Offset > separatorStart && edit.Offset <= selection.Start))
                separator = 0;

            if (editEnd <= selection.Start)
            {
                selections[id] = new(selection.Start + delta, selection.End + delta, separator);
                continue;
            }

            // A replacement within a selection belongs to it. A replacement spanning
            // its boundary belongs to the draft, along with the unselected text.
            var start = edit.Offset < selection.Start ? edit.Offset + edit.AddedLength : selection.Start;
            var end = editEnd <= selection.End ? selection.End + delta : edit.Offset;
            selections[id] = new(start, Math.Max(start, end), separator);
        }
    }
}
