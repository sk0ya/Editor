using Editor.Core.Buffer;
using Editor.Core.Editing;
using Editor.Core.Engine;
using Editor.Core.Marks;
using Editor.Core.Models;
using Editor.Core.Syntax;

namespace Editor.Core.Tests;

public class EditTransactionServiceTests
{
    [Fact]
    public void Execute_EmitsOneChangePairAndCreatesOneUndoStep()
    {
        var buffers = new BufferManager();
        buffers.Current.Text.SetText("abc");
        var cursor = CursorPosition.Zero;
        var service = CreateService(buffers, () => cursor, value => cursor = value);
        var events = new List<VimEvent> { new CursorMovedEvent(cursor) };

        var result = service.Execute(events, tx =>
        {
            tx.Buffer.InsertChar(0, 0, 'x');
            tx.Cursor = new CursorPosition(0, 1);
            return "repeat";
        });

        Assert.True(result.TextChanged);
        Assert.Equal("repeat", result.RepeatMetadata);
        Assert.Equal("xabc", buffers.Current.Text.GetText());
        Assert.Equal(new[] { typeof(TextChangedEvent), typeof(CursorMovedEvent) }, events.Select(e => e.GetType()));
        Assert.NotNull(buffers.Current.Undo.Undo(buffers.Current.Text, cursor));
    }

    [Fact]
    public void Execute_WhenMutationThrows_RollsBackBufferAndCursor()
    {
        var buffers = new BufferManager();
        buffers.Current.Text.SetText("abc");
        var cursor = new CursorPosition(0, 1);
        var service = CreateService(buffers, () => cursor, value => cursor = value);

        Assert.Throws<InvalidOperationException>(() =>
            service.Execute([], tx =>
            {
                tx.Buffer.DeleteChar(0, 0);
                tx.Cursor = CursorPosition.Zero;
                throw new InvalidOperationException();
            }));

        Assert.Equal("abc", buffers.Current.Text.GetText());
        Assert.Equal(new CursorPosition(0, 1), cursor);
    }

    [Fact]
    public void Execute_WhenRollbackRequested_LeavesNoPartialEdit()
    {
        var buffers = new BufferManager();
        buffers.Current.Text.SetText("abc");
        var cursor = CursorPosition.Zero;
        var service = CreateService(buffers, () => cursor, value => cursor = value);

        var result = service.Execute([], tx =>
        {
            tx.Buffer.DeleteChar(0, 0);
            tx.Rollback();
            return null;
        });

        Assert.False(result.Applied);
        Assert.Equal("abc", buffers.Current.Text.GetText());
        Assert.Equal(CursorPosition.Zero, cursor);
    }

    private static EditTransactionService CreateService(
        BufferManager buffers,
        Func<CursorPosition> getCursor,
        Action<CursorPosition> setCursor) =>
        new(buffers, new MarkManager(), new SyntaxEngine(), getCursor, setCursor,
            () => false, (events, message) => events.Add(new StatusMessageEvent(message)));
}

public class EditTransactionIntegrationTests
{
    [Fact]
    public void InsertCharacters_KeepSessionUndoAndEmitOneChangePairPerKey()
    {
        var engine = new VimEngine();
        engine.ProcessKey("i");

        var firstEvents = engine.ProcessKey("a");
        var secondEvents = engine.ProcessKey("b");
        engine.ProcessKey("Escape");
        engine.ProcessKey("u");

        Assert.Equal(new[] { typeof(TextChangedEvent), typeof(CursorMovedEvent) },
            firstEvents.Select(e => e.GetType()));
        Assert.Equal(new[] { typeof(TextChangedEvent), typeof(CursorMovedEvent) },
            secondEvents.Select(e => e.GetType()));
        Assert.Equal("", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void PasteText_UsesOneTransactionAndOneUndoStep()
    {
        var engine = new VimEngine();
        engine.SetText("abc");

        var events = engine.PasteText("XY");
        engine.ProcessKey("u");

        Assert.Equal(new[] { typeof(TextChangedEvent), typeof(CursorMovedEvent) },
            events.Select(e => e.GetType()));
        Assert.Equal("abc", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void LinewiseOperator_UsesOneTransactionAndPreservesEventOrder()
    {
        var engine = new VimEngine();
        engine.SetText("one\ntwo");
        engine.ProcessKey("d");

        var events = engine.ProcessKey("d");
        engine.ProcessKey("u");

        Assert.Equal(
            new[] { typeof(StatusMessageEvent), typeof(TextChangedEvent), typeof(CursorMovedEvent) },
            events.Select(e => e.GetType()));
        Assert.Equal("one\ntwo", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void VisualDelete_UsesOneTransactionAndOneUndoStep()
    {
        var engine = new VimEngine();
        engine.SetText("abcd");
        engine.ProcessKey("v");
        engine.ProcessKey("l");

        var events = engine.ProcessKey("d");
        engine.ProcessKey("u");

        Assert.Single(events, e => e is TextChangedEvent);
        Assert.Single(events, e => e is CursorMovedEvent);
        Assert.Equal("abcd", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void ExternalText_IsUndoableAndPreservesSavedBaseline()
    {
        var engine = new VimEngine();
        engine.SetText("before");
        engine.CurrentBuffer.Text.MarkSaved();

        var events = engine.ApplyExternalText("after");

        Assert.Equal(new[] { typeof(TextChangedEvent), typeof(CursorMovedEvent) },
            events.Select(e => e.GetType()));
        Assert.True(engine.CurrentBuffer.Text.IsModified);
        Assert.Equal(new[] { "before" }, engine.CurrentBuffer.Text.SavedLines);

        engine.ProcessKey("u");
        Assert.Equal("before", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void RestoreExternalText_DoesNotCreateAnUndoStep()
    {
        var engine = new VimEngine();
        engine.SetText("before");
        engine.ApplyExternalText("after");

        engine.RestoreExternalText("before");
        engine.ProcessKey("u");

        // The rollback must not make Ctrl+Z resurrect the failed workspace edit.
        Assert.Equal("before", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void DeferredSurround_SnapshotsWhenCharacterCompletes()
    {
        var engine = new VimEngine();
        engine.SetText("word");
        engine.ProcessKey("y");
        engine.ProcessKey("s");
        engine.ProcessKey("w");

        engine.ProcessKey(")");
        engine.ProcessKey("u");

        Assert.Equal("word", engine.CurrentBuffer.Text.GetText());
    }
}
