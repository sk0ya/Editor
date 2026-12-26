using Editor.Core.Lsp;

namespace Editor.Core.Tests;

/// <summary>スクロールしても上に残す見出し行（<see cref="StickyScopeBuilder"/>）。</summary>
public class StickyScopeBuilderTests
{
    private static DocumentSymbol Sym(string name, SymbolKind kind, int header, int end, params DocumentSymbol[] children)
        => new(name, kind,
            new LspRange(new LspPosition(header, 0), new LspPosition(end, 1)),
            new LspRange(new LspPosition(header, 4), new LspPosition(header, 4 + name.Length)),
            children.Length == 0 ? null : children);

    // 0: namespace N {          （出さない）
    // 2:   class C {             2..40
    // 4:     void A() {          4..10
    // 12:    void B() {          12..30
    // 14:      local() {         14..20（入れ子の関数）
    private static readonly DocumentSymbol[] Tree =
    [
        Sym("N", SymbolKind.Namespace, 0, 50,
            Sym("C", SymbolKind.Class, 2, 40,
                Sym("A", SymbolKind.Method, 4, 10),
                Sym("B", SymbolKind.Method, 12, 30,
                    Sym("local", SymbolKind.Function, 14, 20)))),
    ];

    [Fact]
    public void TopOfFile_ShowsNothing()
        => Assert.Empty(StickyScopeBuilder.GetHeaderLines(Tree, 0, 3));

    [Fact]
    public void WhileTheClassHeaderIsVisible_ShowsNothing()
        => Assert.Empty(StickyScopeBuilder.GetHeaderLines(Tree, 2, 3));

    [Fact]
    public void InsideAMethod_ShowsClassThenMethod()
        => Assert.Equal([2, 4], StickyScopeBuilder.GetHeaderLines(Tree, 6, 3));

    [Fact]
    public void NestedFunction_ShowsAllThreeLevels()
        => Assert.Equal([2, 12, 14], StickyScopeBuilder.GetHeaderLines(Tree, 16, 3));

    [Fact]
    public void OverTheLimit_KeepsTheInnermost()
        => Assert.Equal([12, 14], StickyScopeBuilder.GetHeaderLines(Tree, 16, 2));

    [Fact]
    public void AtTheClosingLineOfAMethod_DropsIt()
    {
        // 一番上が 9 行目：クラスの見出しで 1 行使い、その直下は 10 行目＝A の閉じ括弧。A は残さない。
        Assert.Equal([2], StickyScopeBuilder.GetHeaderLines(Tree, 9, 3));
        Assert.Equal([2, 4], StickyScopeBuilder.GetHeaderLines(Tree, 8, 3));
    }

    [Fact]
    public void BetweenMethods_ShowsOnlyTheClass()
        => Assert.Equal([2], StickyScopeBuilder.GetHeaderLines(Tree, 11, 3));

    [Fact]
    public void FlatSymbolList_WorksLikeATree()
    {
        DocumentSymbol[] flat =
        [
            Sym("C", SymbolKind.Class, 2, 40),
            Sym("B", SymbolKind.Method, 12, 30),
        ];
        Assert.Equal([2, 12], StickyScopeBuilder.GetHeaderLines(flat, 20, 3));
    }

    [Fact]
    public void ZeroLimit_ShowsNothing()
        => Assert.Empty(StickyScopeBuilder.GetHeaderLines(Tree, 16, 0));
}
