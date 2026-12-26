using Editor.Core.Editing;

namespace Editor.Core.Tests;

/// <summary>括弧の色分けの深さ（<see cref="BracketColorScanner"/>）。</summary>
public class BracketColorScannerTests
{
    private static (int Column, int Depth)[] Line(string?[] table, int line) => BracketColorScanner.Decode(table[line]).ToArray();

    [Fact]
    public void NestedBrackets_AreNumberedByDepth_AcrossKinds()
    {
        var table = BracketColorScanner.Build(["f(a[b{c}])"]);
        Assert.Equal([(1, 0), (3, 1), (5, 2), (7, 2), (8, 1), (9, 0)], Line(table, 0));
    }

    [Fact]
    public void DepthCarriesAcrossLines()
    {
        var table = BracketColorScanner.Build(["class C {", "  void M() {", "  }", "}"]);
        Assert.Equal([(8, 0)], Line(table, 0));
        Assert.Equal([(8, 1), (9, 1), (11, 1)], Line(table, 1));
        Assert.Equal([(2, 1)], Line(table, 2));
        Assert.Equal([(0, 0)], Line(table, 3));
    }

    [Fact]
    public void StringsAndComments_AreSkipped()
    {
        var table = BracketColorScanner.Build(["f(\"(\", '[') // )", "/* { */ g()"]);
        Assert.Equal([(1, 0), (10, 0)], Line(table, 0));
        Assert.Equal([(9, 0), (10, 0)], Line(table, 1));
    }

    [Fact]
    public void UnmatchedClosingBracket_IsNotColored()
    {
        var table = BracketColorScanner.Build(["a) (b)"]);
        Assert.Equal([(3, 0), (5, 0)], Line(table, 0));
    }

    [Fact]
    public void LinesWithoutBrackets_AreNull()
        => Assert.Null(BracketColorScanner.Build(["plain text"])[0]);

    [Fact]
    public void EditingAbove_ChangesOnlyTheDepthsBelow()
    {
        var before = BracketColorScanner.Build(["x", "a(b)"]);
        var after = BracketColorScanner.Build(["x(", "a(b)"]);
        Assert.NotEqual(before[1], after[1]);
        Assert.Equal([(1, 1), (3, 1)], Line(after, 1));
    }
}
