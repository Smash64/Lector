using Lector.Core;

namespace Lector.Core.Tests;

public sealed class ChatDraftTextTests
{
    private static readonly string Separator = Environment.NewLine + Environment.NewLine;

    [Fact]
    public void RemovingSelectionKeepsIdenticalTextTypedSeparately()
    {
        var draft = new ChatDraftText();
        var captured = Guid.NewGuid();
        Assert.True(draft.TryAppendSelection(captured, "repeat", 100));

        draft.Edit("repeat / repeat", [new(0, 0, "repeat / ".Length)]);

        Assert.True(draft.RemoveSelection(captured));
        Assert.Equal("repeat / ", draft.Text);
    }

    [Fact]
    public void RemovingSelectionsKeepsOtherCapturesAndCleansUpAddedSeparators()
    {
        var draft = new ChatDraftText();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        Assert.True(draft.TryAppendSelection(first, "first", 100));
        Assert.True(draft.TryAppendSelection(second, "second", 100));
        Assert.True(draft.TryAppendSelection(third, "third", 100));

        Assert.True(draft.RemoveSelection(second));
        Assert.Equal("first" + Separator + "third", draft.Text);
        Assert.True(draft.RemoveSelection(first));
        Assert.Equal("third", draft.Text);
        Assert.True(draft.RemoveSelection(third));
        Assert.Empty(draft.Text);
    }

    [Fact]
    public void RemovingEditedSelectionKeepsNotesOnBothSides()
    {
        var draft = new ChatDraftText();
        const string note = "My note";
        draft.Edit(note, [new(0, 0, note.Length)]);
        var captured = Guid.NewGuid();
        Assert.True(draft.TryAppendSelection(captured, "capture", 100));

        var start = note.Length + Separator.Length;
        draft.Edit(note + Separator + "captured text", [new(start + 6, 1, 7)]);
        draft.Edit(draft.Text + " and my question", [new(draft.Text.Length, 0, " and my question".Length)]);

        Assert.True(draft.RemoveSelection(captured));
        Assert.Equal(note + " and my question", draft.Text);
    }

    [Fact]
    public void RemovingAnAttachmentWithoutLinkedTextLeavesDraftContentIntact()
    {
        var draft = new ChatDraftText();
        var captured = Guid.NewGuid();
        Assert.True(draft.TryAppendSelection(captured, "relevant text", 100));

        Assert.False(draft.RemoveSelection(Guid.NewGuid()));
        Assert.Equal("relevant text", draft.Text);
    }
}
