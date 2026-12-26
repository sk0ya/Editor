using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Tests;

/// <summary>ヤンクした範囲をホストへ知らせる（<see cref="YankedEvent"/>。ホストはその範囲を一瞬光らせる）。</summary>
public class YankHighlightEventTests
{
    private static (VimEngine Engine, List<VimEvent> Events) Run(string text, CursorPosition cursor, params string[] keys)
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText(text);
        engine.SetCursorPosition(cursor);
        var events = new List<VimEvent>();
        foreach (var key in keys)
            events.AddRange(engine.ProcessKey(key));
        return (engine, events);
    }

    [Fact]
    public void YankInnerWord_ReportsTheWord()
    {
        var (_, events) = Run("foo bar baz", new CursorPosition(0, 5), "y", "i", "w");
        var yanked = Assert.Single(events.OfType<YankedEvent>());
        Assert.Equal(new CursorPosition(0, 4), yanked.Start);
        Assert.Equal(new CursorPosition(0, 6), yanked.End);
        Assert.False(yanked.Linewise);
    }

    [Fact]
    public void YankLine_ReportsWholeLines()
    {
        var (_, events) = Run("a\nb\nc", new CursorPosition(0, 0), "2", "y", "y");
        var yanked = Assert.Single(events.OfType<YankedEvent>());
        Assert.True(yanked.Linewise);
        Assert.Equal(0, yanked.Start.Line);
        Assert.Equal(1, yanked.End.Line);
    }

    [Fact]
    public void VisualYank_ReportsTheSelection()
    {
        var (_, events) = Run("hello world", new CursorPosition(0, 0), "v", "l", "l", "y");
        var yanked = Assert.Single(events.OfType<YankedEvent>());
        Assert.Equal(new CursorPosition(0, 0), yanked.Start);
        Assert.Equal(new CursorPosition(0, 2), yanked.End);
    }

    [Fact]
    public void Delete_DoesNotReport()
    {
        var (_, events) = Run("foo bar", new CursorPosition(0, 0), "d", "w");
        Assert.Empty(events.OfType<YankedEvent>());
    }

    [Theory]
    [InlineData("set nostickylines", false, true)]
    [InlineData("set noyankhighlight", true, false)]
    [InlineData("set noyh", true, false)]
    public void Options_CanBeTurnedOff(string command, bool sticky, bool yank)
    {
        var engine = new VimEngine(new VimConfig());
        Assert.True(engine.Options.StickyLines);
        Assert.True(engine.Options.YankHighlight);
        engine.ExecuteExCommand(command);
        Assert.Equal(sticky, engine.Options.StickyLines);
        Assert.Equal(yank, engine.Options.YankHighlight);
    }
}
