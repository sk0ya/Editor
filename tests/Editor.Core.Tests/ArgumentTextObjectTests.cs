using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Tests;

/// <summary>引数のテキストオブジェクト <c>ia</c> / <c>aa</c>（IdeaVim の argtextobj と同じ）。</summary>
public class ArgumentTextObjectTests
{
    private static string Run(string text, CursorPosition cursor, params string[] keys)
    {
        var engine = new VimEngine(new Editor.Core.Config.VimConfig());
        engine.SetText(text);
        engine.SetCursorPosition(cursor);
        foreach (var key in keys)
            engine.ProcessKey(key);
        return engine.CurrentBuffer.Text.GetText().Replace("\r\n", "\n");
    }

    [Theory]
    // 真ん中・最初・最後の引数を書き換える。
    [InlineData("f(a, bb, c)", 5, "f(a, X, c)")]
    [InlineData("f(a, bb, c)", 2, "f(X, bb, c)")]
    [InlineData("f(a, bb, c)", 9, "f(a, bb, X)")]
    // 入れ子の呼び出し・文字列の中のカンマは区切りではない。
    [InlineData("f(g(1, 2), \"x, y\")", 4, "f(g(X, 2), \"x, y\")")]
    [InlineData("f(g(1, 2), \"x, y\")", 2, "f(X, \"x, y\")")]
    [InlineData("f(a, \"x, y\")", 7, "f(a, X)")]
    // 角括弧（添字・配列）も。
    [InlineData("xs[i, j]", 6, "xs[i, X]")]
    // 引数の前後の空白は残す。
    [InlineData("f( a ,  b )", 3, "f( X ,  b )")]
    public void ChangeInnerArgument(string text, int column, string expected)
        => Assert.Equal(expected, Run(text, new CursorPosition(0, column), "c", "i", "a", "X", "Escape"));

    [Theory]
    [InlineData("f(a, bb, c)", 5, "f(a, c)")]   // 真ん中：後ろのカンマと空白も
    [InlineData("f(a, bb, c)", 2, "f(bb, c)")]  // 最初
    [InlineData("f(a, bb, c)", 9, "f(a, bb)")]  // 最後：前のカンマから
    [InlineData("f(only)", 3, "f()")]           // 1 つだけ
    public void DeleteAnArgument(string text, int column, string expected)
        => Assert.Equal(expected, Run(text, new CursorPosition(0, column), "d", "a", "a"));

    [Fact]
    public void DeleteAnArgument_AcrossLines()
    {
        var text = "call(\n    first,\n    second,\n    third)";
        var result = Run(text, new CursorPosition(2, 6), "d", "a", "a");
        Assert.Equal("call(\n    first,\n    third)", result);
    }

    [Fact]
    public void VisualInnerArgument_SelectsTheArgument()
        => Assert.Equal("f(a, , c)", Run("f(a, bb, c)", new CursorPosition(0, 6), "v", "i", "a", "d"));

    [Fact]
    public void OutsideAnyBrackets_DoesNothing()
        => Assert.Equal("a, b", Run("a, b", new CursorPosition(0, 0), "d", "i", "a"));

    [Fact]
    public void EmptyBrackets_DoesNothing()
        => Assert.Equal("f()", Run("f()", new CursorPosition(0, 1), "d", "i", "a"));
}
