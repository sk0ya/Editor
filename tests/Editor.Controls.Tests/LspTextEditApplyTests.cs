using Editor.Core.Buffer;
using Editor.Core.Lsp;

namespace Editor.Controls.Tests;

/// <summary>
/// <see cref="VimEditorControl.TryApplyLspTextEdits"/> は全文を組み直さず範囲だけを書き換える。
/// 結果は従来の全文での当て方（<see cref="VimEditorControl.ApplyTextEdits"/>）と同じでなければならず、
/// 取り消し 1 回で戻り、変更の通知は範囲のまま届く。
/// </summary>
public sealed class LspTextEditApplyTests
{
    [Fact]
    public void Range_edits_match_the_whole_text_application_for_random_edits()
    {
        WpfTestHost.Run(() =>
        {
            var random = new Random(20261210);
            var editor = new VimEditorControl();
            for (int round = 0; round < 300; round++)
            {
                var text = RandomText(random);
                editor.SetText(text);
                var edits = RandomEdits(random, text);
                var expected = VimEditorControl.ApplyTextEdits(text, edits);

                Assert.True(editor.TryApplyLspTextEdits(edits, expectedVersion: null, out var error), error);
                Assert.True(expected == editor.Text, Describe(text, edits, expected, editor.Text));
            }
        });
    }

    [Fact]
    public void Edits_are_one_undo_step_and_reported_as_ranges()
    {
        WpfTestHost.Run(() =>
        {
            var editor = new VimEditorControl();
            var original = string.Join("\n", Enumerable.Range(0, 5000).Select(i => $"line {i}"));
            editor.SetText(original);
            var changes = new List<TextBufferChange>();
            editor.TextEdited += (_, e) => changes.Add(e.Change);

            Assert.True(editor.TryApplyLspTextEdits(
            [
                new LspTextEdit(new LspRange(new LspPosition(10, 0), new LspPosition(10, 4)), "LINE"),
                new LspTextEdit(new LspRange(new LspPosition(4000, 5), new LspPosition(4001, 0)), "x\ny\n"),
            ], expectedVersion: null, out _));

            Assert.Equal(2, changes.Count);
            Assert.All(changes, c => Assert.Equal(TextBufferChangeKind.Edit, c.Kind));
            Assert.Equal((4000, 5, 4001, 0), (changes[0].StartLine, changes[0].StartColumn, changes[0].EndLine, changes[0].EndColumn));
            Assert.Equal((10, 0, 10, 4), (changes[1].StartLine, changes[1].StartColumn, changes[1].EndLine, changes[1].EndColumn));
            Assert.StartsWith("LINE 10", editor.Engine.CurrentBuffer.Text.GetLine(10));
            Assert.Equal(5001, editor.Engine.CurrentBuffer.Text.LineCount);

            editor.Engine.ProcessKey("u");
            Assert.Equal(original, editor.Text);
        });
    }

    [Fact]
    public void An_edit_that_changes_nothing_leaves_the_buffer_unmodified()
    {
        WpfTestHost.Run(() =>
        {
            var editor = new VimEditorControl();
            editor.SetText("abc\ndef");
            var version = editor.Engine.CurrentBuffer.Text.Version;

            Assert.True(editor.TryApplyLspTextEdits(
                [new LspTextEdit(new LspRange(new LspPosition(0, 1), new LspPosition(0, 2)), "b")],
                expectedVersion: null, out _));

            Assert.Equal(version, editor.Engine.CurrentBuffer.Text.Version);
            Assert.False(editor.Engine.CurrentBuffer.Text.IsModified);
        });
    }

    [Fact]
    public void A_position_past_the_last_line_means_the_end_of_the_document()
    {
        // 以前は最終行の 0 桁目と読み、終わりが始まりより前になって "bc" が重複していた。
        var edits = new List<LspTextEdit> { new(new LspRange(new LspPosition(1, 2), new LspPosition(9, 0)), "!") };
        Assert.Equal("a\nbc!", VimEditorControl.ApplyTextEdits("a\nbcdef", edits));
        WpfTestHost.Run(() =>
        {
            var editor = new VimEditorControl();
            editor.SetText("a\nbcdef");
            Assert.True(editor.TryApplyLspTextEdits(edits, expectedVersion: null, out _));
            Assert.Equal("a\nbc!", editor.Text);
        });
    }

    private static string Describe(string text, IEnumerable<LspTextEdit> edits, string expected, string actual)
    {
        static string Flat(string s) => s.Replace("\n", "|");
        var list = string.Join(" ; ", edits.Select(e =>
            $"{e.Range.Start.Line},{e.Range.Start.Character}-{e.Range.End.Line},{e.Range.End.Character}='{Flat(e.NewText)}'"));
        return $"{Flat(text)} :: {list} => {Flat(expected)} vs {Flat(actual)}";
    }

    private static string RandomText(Random random)
    {
        var lines = new string[random.Next(1, 8)];
        for (int i = 0; i < lines.Length; i++)
            lines[i] = new string(Enumerable.Range(0, random.Next(0, 7)).Select(_ => (char)('a' + random.Next(4))).ToArray());
        return string.Join("\n", lines);
    }

    // 重ならない編集（LSP の決まり）を、はみ出す座標や同じ位置への挿入も混ぜて作る。
    private static List<LspTextEdit> RandomEdits(Random random, string text)
    {
        var lines = text.Split('\n');
        var points = new List<(int Line, int Column)>();
        for (int i = 0; i < random.Next(1, 5) * 2; i++)
        {
            int line = random.Next(lines.Length);
            points.Add((line, random.Next(lines[line].Length + 1)));
        }
        points.Sort();
        var edits = new List<LspTextEdit>();
        for (int i = 0; i + 1 < points.Count; i += 2)
        {
            var start = points[i];
            var end = points[i + 1];
            // はみ出す座標は最後の編集にだけ（ほかに付けると次の編集と重なる。重なりは LSP では来ない）。
            if (i + 2 == points.Count)
            {
                if (random.Next(6) == 0) end = (end.Line, end.Column + 3);       // 行末を越える
                else if (random.Next(8) == 0) end = (lines.Length + 2, 0);       // 文書の後ろを越える
            }
            var newText = random.Next(3) switch
            {
                0 => "",
                1 => "Z",
                _ => "P\nQ" + (random.Next(2) == 0 ? "\n" : ""),
            };
            edits.Add(new LspTextEdit(
                new LspRange(new LspPosition(start.Line, start.Column), new LspPosition(end.Line, end.Column)), newText));
        }
        // 同じ位置への挿入を二つ（並んだ順が保たれること）。
        if (random.Next(4) == 0 && edits.All(e => e.Range.Start.Line > 0 || e.Range.Start.Character > 0))
        {
            var at = new LspPosition(0, 0);
            edits.Add(new LspTextEdit(new LspRange(at, at), "1"));
            edits.Add(new LspTextEdit(new LspRange(at, at), "2"));
        }
        // 並びは文書順とは限らない。
        return [.. edits.OrderBy(_ => random.Next())];
    }
}
