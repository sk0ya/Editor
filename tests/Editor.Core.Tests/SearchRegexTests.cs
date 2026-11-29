using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Tests;

/// <summary>
/// / と ? の検索を Vim のパターン（正規表現）で：\(…\)・\|・\&lt;…\&gt;・\v・\c、位置の指定（/e など）、* の \&lt;語\&gt;。
/// </summary>
public class SearchRegexTests
{
    private static VimEngine Engine(string text, int line = 0, int col = 0)
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText(text);
        engine.SetCursorPosition(new CursorPosition(line, col));
        return engine;
    }

    private static IReadOnlyList<VimEvent> Search(VimEngine engine, string typed, char kind = '/')
    {
        engine.ProcessKey(kind.ToString());
        foreach (var ch in typed) engine.ProcessKey(ch.ToString());
        return engine.ProcessKey("Return");
    }

    private static IReadOnlyList<VimEvent> Keys(VimEngine engine, string keys)
    {
        var events = new List<VimEvent>();
        foreach (var ch in keys) events.AddRange(engine.ProcessKey(ch.ToString()));
        return events;
    }

    private static string? LastStatus(IReadOnlyList<VimEvent> events) =>
        events.OfType<StatusMessageEvent>().LastOrDefault()?.Message;

    [Theory]
    [InlineData(@"o\+b", 1, 1)]               // \+
    [InlineData(@"b.r ", 1, 3)]               // . は任意の 1 文字（foobar の bar）
    [InlineData(@"\<bar\>", 2, 0)]            // 語の境目：foobar の bar には当たらない
    [InlineData(@"x\|bar\>", 1, 3)]           // \|（foobar の bar）
    [InlineData(@"^bar", 2, 0)]               // ^ は行頭だけ
    [InlineData(@"\v(ba)r$", 2, 0)]           // very magic（行末の bar）
    [InlineData(@"[0-9]\{2}", 3, 1)]          // 範囲と回数
    [InlineData(@"foo\zsbar", 1, 3)]          // \zs から先へ着く
    public void Slash_reads_the_pattern_as_a_vim_regex(string pattern, int line, int col)
    {
        var engine = Engine("start\nfoobar b-r\nbar\nx42");
        Search(engine, pattern);
        Assert.Equal(new CursorPosition(line, col), engine.Cursor);
    }

    [Fact]
    public void Question_mark_searches_backward_with_a_regex()
    {
        var engine = Engine("a1\nb\na22\nc", line: 3);
        Search(engine, @"a\d\+", '?');
        Assert.Equal(new CursorPosition(2, 0), engine.Cursor);
        Keys(engine, "n");
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);
        Keys(engine, "N");
        Assert.Equal(new CursorPosition(2, 0), engine.Cursor);
    }

    [Fact]
    public void Highlight_count_and_lengths_follow_the_regex()
    {
        var engine = Engine("ab abbb\nabb");
        var events = Search(engine, @"ab\+");
        var changed = events.OfType<SearchResultChangedEvent>().Last();
        Assert.Equal(3, changed.MatchCount);
        var matches = engine.FindSearchMatches(engine.SearchPattern);
        Assert.Equal([2, 4, 3], matches.Select(m => m.Length));
    }

    [Fact]
    public void Case_follows_ignorecase_smartcase_and_backslash_c()
    {
        var engine = Engine("x\nFoo\nfoo");
        engine.Options.IgnoreCase = true;
        engine.Options.SmartCase = true;
        Search(engine, "foo");                    // 小文字だけ：大小を見ない
        Assert.Equal(1, engine.Cursor.Line);
        engine.SetCursorPosition(new CursorPosition(0, 0));
        Search(engine, @"\Sfoo");                 // \S の S は大文字に数えない
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);   // 当たらず動かない
        Search(engine, "Foo");
        Assert.Equal(1, engine.Cursor.Line);
        Keys(engine, "n");
        Assert.Equal(1, engine.Cursor.Line);      // 大文字を含む：大小を見る（foo には当たらない）
        engine.SetCursorPosition(new CursorPosition(0, 0));
        Search(engine, @"\CFOO");
        Assert.Equal(0, engine.Cursor.Line);
    }

    [Fact]
    public void Offset_e_lands_on_the_match_end_and_n_keeps_it()
    {
        var engine = Engine("foo bar foo bar");
        Search(engine, "bar/e");
        Assert.Equal(new CursorPosition(0, 6), engine.Cursor);
        Keys(engine, "n");
        Assert.Equal(new CursorPosition(0, 14), engine.Cursor);
    }

    [Theory]
    [InlineData("bar/e-1", 0, 5)]
    [InlineData("bar/s+1", 0, 5)]
    [InlineData("bar/b", 0, 4)]
    [InlineData("bar/+1", 1, 0)]
    public void Offsets_move_from_the_match(string typed, int line, int col)
    {
        var engine = Engine("foo bar\nnext");
        Search(engine, typed);
        Assert.Equal(new CursorPosition(line, col), engine.Cursor);
    }

    [Fact]
    public void Escaped_slash_is_part_of_the_pattern()
    {
        var engine = Engine("x\na/b");
        Search(engine, @"a\/b");
        Assert.Equal(new CursorPosition(1, 0), engine.Cursor);
    }

    [Fact]
    public void Empty_slash_repeats_the_last_pattern()
    {
        var engine = Engine("a1 a2 a3");
        Search(engine, @"a\d");
        Assert.Equal(3, engine.Cursor.Column);
        Search(engine, "");
        Assert.Equal(6, engine.Cursor.Column);
    }

    [Fact]
    public void Not_found_and_broken_patterns_say_so_and_stay()
    {
        var engine = Engine("abc");
        Assert.StartsWith("E486", LastStatus(Search(engine, "zzz")));
        Assert.StartsWith("E486", LastStatus(Search(engine, @"\(")));
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);
    }

    [Fact]
    public void Star_searches_the_whole_word_only()
    {
        var engine = Engine("foo foobar foo.x");
        Keys(engine, "*");
        Assert.Equal(new CursorPosition(0, 11), engine.Cursor);
        Assert.Equal(@"\<foo\>", engine.SearchPattern);
    }

    [Fact]
    public void Gn_selects_the_whole_regex_match()
    {
        var engine = Engine("x abbb y");
        Search(engine, @"ab\+");
        Keys(engine, "dgn");
        Assert.Equal("x  y", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void Host_highlight_stays_literal()
    {
        var engine = Engine("a.b axb");
        engine.SetSearchHighlight("a.b");
        Assert.Single(engine.FindSearchMatches(engine.SearchPattern));
        Keys(engine, "n");
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);   // axb には行かない（一周して元の所）
    }

    // ── 行をまたぐ（\n・\_x）────────────────────────────────────────────

    [Theory]
    [InlineData(@"b\nc", 1, 1)]                 // 行末の b と次の行頭の c
    [InlineData(@"b\n\s*c", 1, 1)]              // 字下げをはさんでも
    [InlineData(@"{\_s*}", 3, 3)]               // 空の { } が行をまたぐ
    [InlineData(@"x\_.\{-}z", 5, 0)]            // \_. は改行も含む（最短）
    [InlineData(@"\_^c", 2, 0)]                 // \_^ はどこでも行頭
    [InlineData(@"\n\n", 5, 1)]                 // 空行の手前
    public void Patterns_with_newline_match_across_lines(string pattern, int line, int col)
    {
        var engine = Engine("start\nab\nc\nfn {\n}\nx1\n\ny2\nz");
        if (pattern == @"b\n\s*c") engine.SetText("start\nab\n   c");
        Search(engine, pattern);
        Assert.Equal(new CursorPosition(line, col), engine.Cursor);
    }

    [Fact]
    public void Plain_items_do_not_match_the_newline()
    {
        // [^x]・\s・\S は改行に当たらない（\_ を付けたときだけ）
        var engine = Engine("x\na\nb");
        Assert.StartsWith("E486", LastStatus(Search(engine, @"a[^x]b\|\nq")));
        Assert.StartsWith("E486", LastStatus(Search(engine, @"a\sb\|\nq")));
        Assert.StartsWith("E486", LastStatus(Search(engine, @"a\Sb\|\nq")));
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);
        Search(engine, @"a\_[^x]b");
        Assert.Equal(new CursorPosition(1, 0), engine.Cursor);
        engine.SetCursorPosition(new CursorPosition(0, 0));
        Search(engine, @"a\_sb");
        Assert.Equal(new CursorPosition(1, 0), engine.Cursor);
    }

    [Fact]
    public void Newline_at_line_end_steps_with_n_and_N()
    {
        var engine = Engine("ab\ncd\nef");
        Search(engine, @"\n");
        Assert.Equal(new CursorPosition(0, 1), engine.Cursor);   // 改行は行末の文字の上に寄る
        Keys(engine, "n");
        Assert.Equal(new CursorPosition(1, 1), engine.Cursor);   // 同じ改行に留まらない
        Keys(engine, "n");
        Assert.Equal(new CursorPosition(0, 1), engine.Cursor);   // 一周
        Keys(engine, "N");
        Assert.Equal(new CursorPosition(1, 1), engine.Cursor);
    }

    [Fact]
    public void Multi_line_count_highlight_pieces_and_gn()
    {
        var engine = Engine("foo(\n  bar)\nfoo(\n  baz)");
        var events = Search(engine, @"(\n\s*ba");
        Assert.Equal(2, events.OfType<SearchResultChangedEvent>().Last().MatchCount);
        var matches = engine.FindSearchMatches(engine.SearchPattern);
        var pieces = SearchMatcher.SplitByLine(engine.CurrentBuffer.Text, matches);
        Assert.Equal(
            [new SearchMatch(0, 3, 1), new SearchMatch(1, 0, 4), new SearchMatch(2, 3, 1), new SearchMatch(3, 0, 4)],
            pieces);

        Search(engine, @"(\n\s*bar/e");
        Assert.Equal(new CursorPosition(1, 4), engine.Cursor);   // e は終わる行の桁

        engine.SetCursorPosition(new CursorPosition(0, 0));
        Search(engine, @"o(\n\s*");
        Keys(engine, "dgn");
        Assert.Equal("fobar)\nfoo(\n  baz)", engine.CurrentBuffer.Text.GetText());
    }

    [Fact]
    public void Incremental_search_skips_an_unfinished_pattern()
    {
        var engine = Engine("x\n(a)");
        engine.Options.IncrSearch = true;
        engine.ProcessKey("/");
        engine.ProcessKey("\\");
        engine.ProcessKey("(");                   // \( だけでは読めない：動かない
        Assert.Equal(new CursorPosition(0, 0), engine.Cursor);
        engine.ProcessKey("a");
        engine.ProcessKey("\\");
        engine.ProcessKey(")");
        Assert.Equal(new CursorPosition(1, 1), engine.Cursor);
    }
}
