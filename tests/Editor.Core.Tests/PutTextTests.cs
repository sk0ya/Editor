using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Tests;

/// <summary>ホストから渡した文字を Vim の p と同じに貼る（<see cref="VimEngine.PutText"/>：クリップボードの履歴から貼る）。</summary>
public class PutTextTests
{
    private static VimEngine Engine(string text, CursorPosition cursor)
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText(text);
        engine.SetCursorPosition(cursor);
        return engine;
    }

    private static string Text(VimEngine e) => e.CurrentBuffer.Text.GetText().Replace("\r\n", "\n");

    [Fact]
    public void TextEndingWithNewline_GoesBelowTheLine()
    {
        var e = Engine("a\nb", new CursorPosition(0, 0));
        e.PutText("x\ny\n");
        Assert.Equal("a\nx\ny\nb", Text(e));
    }

    [Fact]
    public void OtherText_GoesAfterTheCaret()
    {
        var e = Engine("abc", new CursorPosition(0, 0));
        e.PutText("Z");
        Assert.Equal("aZbc", Text(e));
    }

    [Fact]
    public void InInsertMode_GoesAtTheCaret()
    {
        var e = Engine("abc", new CursorPosition(0, 0));
        e.ProcessKey("i");
        e.PutText("Z\n");
        Assert.Equal("Z\nabc", Text(e));
    }

    [Fact]
    public void OneUndoRestores()
    {
        var e = Engine("a\nb", new CursorPosition(0, 0));
        e.PutText("x\ny\n");
        e.ProcessKey("u");
        Assert.Equal("a\nb", Text(e));
    }
}
