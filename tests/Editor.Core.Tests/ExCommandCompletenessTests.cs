using System.IO;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Extensibility;
using Editor.Core.Marks;
using Editor.Core.Models;

namespace Editor.Core.Tests;

/// <summary>
/// Vim のコマンドモードで足りていなかったもの（範囲・:s・:g・行の編集・バッファ・引数リスト・入力欄の編集…）。
/// </summary>
public class ExCommandCompletenessTests
{
    private static VimEngine Engine(string text, int line = 0)
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText(text);
        if (line > 0) engine.SetCursorPosition(new CursorPosition(line, 0));
        return engine;
    }

    private static IReadOnlyList<VimEvent> Ex(VimEngine engine, string cmd)
    {
        engine.ProcessKey(":");
        foreach (var ch in cmd)
            engine.ProcessKey(ch.ToString());
        return engine.ProcessKey("Return");
    }

    private static string Text(VimEngine engine) => engine.CurrentBuffer.Text.GetText();

    private static string? LastStatus(IReadOnlyList<VimEvent> events) =>
        events.OfType<StatusMessageEvent>().LastOrDefault()?.Message;

    // ── 範囲 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("1,$s/a/X/", "X\nX\nX\nX\nX")]
    [InlineData(".,+2s/a/X/", "a\nX\nX\nX\na")]
    [InlineData("2;+1s/a/X/", "a\nX\nX\na\na")]
    [InlineData("$-1,$s/a/X/", "a\na\na\nX\nX")]
    [InlineData("-,.s/a/X/", "X\nX\na\na\na")]
    public void Range_Addresses_FollowVim(string cmd, string expected)
    {
        var engine = Engine("a\na\na\na\na", line: 1);
        Ex(engine, cmd);
        Assert.Equal(expected, Text(engine));
    }

    [Fact]
    public void Range_PatternAddresses_SearchFromCurrentLine()
    {
        var engine = Engine("x\nbegin\nb\nc\nend\ny");
        Ex(engine, "/begin/+1,/end/-1d");
        Assert.Equal("x\nbegin\nend\ny", Text(engine));
    }

    [Fact]
    public void Range_OutsideBuffer_IsE16_ButGotoClampsToLastLine()
    {
        var engine = Engine("a\nb\nc");
        var events = Ex(engine, "1,9d");
        Assert.Contains("E16", LastStatus(events));
        Assert.Equal("a\nb\nc", Text(engine));

        Ex(engine, "99");
        Assert.Equal(2, engine.Cursor.Line);
    }

    [Fact]
    public void Goto_RelativeAndPattern()
    {
        var engine = Engine("a\nb\nc\nd\ne");
        Ex(engine, ".+3");
        Assert.Equal(3, engine.Cursor.Line);
        Ex(engine, "?b?");
        Assert.Equal(1, engine.Cursor.Line);
    }

    [Fact]
    public void Range_VisualMarks_WorkWithNormal()
    {
        var engine = Engine("a\nb\nc");
        engine.ProcessKey("V");
        engine.ProcessKey("j");
        engine.ProcessKey("Escape");
        Ex(engine, "'<,'>normal A!");
        Assert.Equal("a!\nb!\nc", Text(engine));
    }

    // ── 範囲付き :w ───────────────────────────────────────────────────────

    [Fact]
    public void RangedWrite_WritesOnlyThoseLines_AndDoesNotRenameBuffer()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(dir.FullName, "part.txt");
            var engine = Engine("one\ntwo\nthree");
            Ex(engine, $"2,3w {target}");
            Assert.Equal("two\nthree\n", File.ReadAllText(target));
            Assert.Null(engine.CurrentBuffer.FilePath);

            var again = Ex(engine, $"1w {target}");
            Assert.Contains("E13", LastStatus(again));

            Ex(engine, $"1w >> {target}");
            Assert.Equal("two\nthree\none\n", File.ReadAllText(target));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RangedWrite_ToOwnFile_NeedsBang()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var own = Path.Combine(dir.FullName, "own.txt");
            File.WriteAllText(own, "one\ntwo\n");
            var engine = Engine("one\ntwo");
            engine.CurrentBuffer.FilePath = own;
            var events = Ex(engine, "1w");
            Assert.Contains("E140", LastStatus(events));
            Assert.Equal("one\ntwo\n", File.ReadAllText(own));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void WriteQuit_RequestsSaveThenCloseAfterWrite()
    {
        var engine = Engine("a");
        engine.CurrentBuffer.FilePath = Path.Combine(Path.GetTempPath(), "wq-test.txt");
        var events = Ex(engine, "wq");
        var save = events.OfType<SaveRequestedEvent>().Single();
        var close = events.OfType<WindowCloseRequestedEvent>().Single();
        Assert.True(events.ToList().IndexOf(save) < events.ToList().IndexOf(close));
        Assert.True(close.AfterWrite);
    }

    [Fact]
    public void Quit_WithChanges_IsE37()
    {
        var engine = Engine("a");
        engine.ProcessKey("x");
        var events = Ex(engine, "q");
        Assert.Contains("E37", LastStatus(events));
        Assert.DoesNotContain(events, e => e is WindowCloseRequestedEvent);
    }

    // ── :s ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(@"s/\(foo\)bar/\1-\1/", "foo-foo baz")]
    [InlineData(@"s/foo/[&]/", "[foo]bar baz")]
    [InlineData(@"s/\<baz\>/\U&/", "foobar BAZ")]
    [InlineData(@"s/\w\+/\u&/g", "Foobar Baz")]
    [InlineData(@"s#bar#/#", "foo/ baz")]
    [InlineData(@"s/ /\r/", "foobar\nbaz")]
    [InlineData(@"s/o\{2}/0/", "f0bar baz")]
    [InlineData(@"s/\vo{2}/0/", "f0bar baz")]
    [InlineData(@"s/a/$1/", "foob$1r baz")]
    [InlineData(@"s/foo\zsbar/X/", "fooX baz")]
    [InlineData(@"s/FOO/x/i", "xbar baz")]
    public void Substitute_VimPatternAndReplacement(string cmd, string expected)
    {
        var engine = Engine("foobar baz");
        Ex(engine, cmd);
        Assert.Equal(expected, Text(engine));
    }

    [Fact]
    public void Substitute_NotFound_IsE486_UnlessE()
    {
        var engine = Engine("abc");
        Assert.Contains("E486", LastStatus(Ex(engine, "s/zzz/y/")));
        Assert.DoesNotContain("E486", LastStatus(Ex(engine, "s/zzz/y/e")) ?? "");
    }

    [Fact]
    public void Substitute_N_CountsWithoutChanging()
    {
        var engine = Engine("aa\na\nb");
        var events = Ex(engine, "%s/a//gn");
        Assert.Equal("aa\na\nb", Text(engine));
        Assert.Contains("3 match", LastStatus(events));
    }

    [Fact]
    public void Substitute_Count_StartsAtLastLineOfRange()
    {
        var engine = Engine("a\na\na\na");
        Ex(engine, "s/a/b/ 2");
        Assert.Equal("b\nb\na\na", Text(engine));
    }

    [Fact]
    public void Ampersand_RepeatsLastSubstitute_AndDoubleKeepsFlags()
    {
        var engine = Engine("a a\na a\na a");
        Ex(engine, "s/a/b/g");
        engine.ProcessKey("j");
        Ex(engine, "&&");            // && はフラグ（g）も引き継ぐ
        engine.ProcessKey("j");
        Ex(engine, "&");             // & はフラグを引き継がない
        Assert.Equal("b b\nb b\nb a", Text(engine));
    }

    [Fact]
    public void Tilde_InReplacement_IsPreviousReplacement()
    {
        var engine = Engine("x\ny");
        Ex(engine, "s/x/AB/");
        engine.ProcessKey("j");
        Ex(engine, "s/y/~C/");
        Assert.Equal("AB\nABC", Text(engine));
    }

    [Fact]
    public void Substitute_Confirm_AsksForEachMatch()
    {
        var engine = Engine("a a a");
        var events = Ex(engine, "s/a/b/gc");
        Assert.Contains("replace with b", LastStatus(events));
        engine.ProcessKey("y");
        engine.ProcessKey("n");
        engine.ProcessKey("y");
        Assert.Equal("b a b", Text(engine));
        Assert.True(engine.PendingInput is PendingInputState.None);

        // 確認しながらの置換は 1 回の u で戻る
        engine.ProcessKey("u");
        Assert.Equal("a a a", Text(engine));
    }

    [Fact]
    public void Substitute_Confirm_AllAndQuit()
    {
        var engine = Engine("a\na\na");
        Ex(engine, "%s/a/b/c");
        engine.ProcessKey("n");
        engine.ProcessKey("a");
        Assert.Equal("a\nb\nb", Text(engine));

        var engine2 = Engine("a\na");
        Ex(engine2, "%s/a/b/c");
        engine2.ProcessKey("q");
        Assert.Equal("a\na", Text(engine2));
    }

    [Fact]
    public void Substitute_MovesCursorToLastSubstitutedLine()
    {
        var engine = Engine("x\n  a\nx\n  a\nx");
        Ex(engine, "%s/a/b/");
        Assert.Equal(new CursorPosition(3, 2), engine.Cursor);
    }

    // ── :g ────────────────────────────────────────────────────────────────

    [Fact]
    public void Global_Normal_RunsOnEachMatchingLine()
    {
        var engine = Engine("todo a\nok\ntodo b");
        Ex(engine, "g/todo/normal A;");
        Assert.Equal("todo a;\nok\ntodo b;", Text(engine));
        engine.ProcessKey("u");
        Assert.Equal("todo a\nok\ntodo b", Text(engine));
    }

    [Fact]
    public void Global_MoveToTop_ReversesMatchingLines()
    {
        var engine = Engine("1\n2\n3");
        Ex(engine, "g/^/m0");
        Assert.Equal("3\n2\n1", Text(engine));
    }

    [Fact]
    public void Global_CopyToEnd_And_DeleteFollowingLine()
    {
        var engine = Engine("k1\nv1\nk2\nv2");
        Ex(engine, "g/^k/t$");
        Assert.Equal("k1\nv1\nk2\nv2\nk1\nk2", Text(engine));

        var engine2 = Engine("k1\nv1\nk2\nv2");
        Ex(engine2, "g/^k/+1d");
        Assert.Equal("k1\nk2", Text(engine2));
    }

    [Fact]
    public void Global_Join_JoinsPairs()
    {
        var engine = Engine("a\n1\nb\n2");
        Ex(engine, "g/^[a-z]/j");
        Assert.Equal("a 1\nb 2", Text(engine));
    }

    // ── 行の編集 ─────────────────────────────────────────────────────────

    [Fact]
    public void Delete_RangeRegisterAndCount()
    {
        var engine = Engine("a\nb\nc\nd");
        Ex(engine, "2d x 2");
        Assert.Equal("a\nd", Text(engine));
        Ex(engine, "1put x");
        Assert.Equal("a\nb\nc\nd", Text(engine));
    }

    [Fact]
    public void Join_DefaultsToNextLine_AndBangKeepsSpaces()
    {
        var engine = Engine("a  \n  b\nc\nd");
        Ex(engine, "j");
        Assert.Equal("a b\nc\nd", Text(engine));
        Ex(engine, "2,3j!");
        Assert.Equal("a b\ncd", Text(engine));
    }

    [Fact]
    public void Shift_IndentsByShiftwidth()
    {
        var engine = Engine("a\nb\nc");
        Ex(engine, "set sw=4");
        Ex(engine, "1,2>");
        Ex(engine, "2>>");
        Assert.Equal("    a\n            b\nc", Text(engine));
        Ex(engine, "2<");
        Assert.Equal("    a\n        b\nc", Text(engine));
    }

    [Fact]
    public void MoveAndCopy_AcceptGluedAddresses()
    {
        var engine = Engine("a\nb\nc");
        Ex(engine, "3m0");
        Assert.Equal("c\na\nb", Text(engine));
        Ex(engine, "1t.");
        Assert.Equal("c\nc\na\nb", Text(engine));
        Ex(engine, "1m$");
        Assert.Equal("c\na\nb\nc", Text(engine));
    }

    [Fact]
    public void Print_And_Number_ShowLines()
    {
        var engine = Engine("x\ny");
        Assert.Equal("x\ny", LastStatus(Ex(engine, "%p")));
        Assert.Contains("  2 y", LastStatus(Ex(engine, "2#")));
        Assert.Equal("2", LastStatus(Ex(engine, "=")));
    }

    [Fact]
    public void Mark_SetsMarkOnLine()
    {
        var engine = Engine("a\nb\nc");
        Ex(engine, "3ka");
        Ex(engine, "'ad");
        Assert.Equal("a\nb", Text(engine));
        Ex(engine, "1mark b");
        Ex(engine, "'bd");
        Assert.Equal("b", Text(engine));
    }

    // ── | と修飾子 ───────────────────────────────────────────────────────

    [Fact]
    public void Bar_RunsCommandsInOrder()
    {
        var engine = Engine("a\nb");
        Ex(engine, "s/a/x/ | 2s/b/y/");
        Assert.Equal("x\ny", Text(engine));
    }

    [Fact]
    public void Bar_InsideSubstitutePattern_IsPartOfThePattern()
    {
        var engine = Engine("cat dog");
        Ex(engine, @"s/\v(cat|dog)/pet/g");
        Assert.Equal("pet pet", Text(engine));
    }

    [Fact]
    public void Silent_SuppressesMessages_AndBangAlsoErrors()
    {
        var engine = Engine("a");
        var quiet = Ex(engine, "silent echo 'hi'");
        Assert.DoesNotContain(quiet, e => e is StatusMessageEvent { Message: "hi" });
        var quietError = Ex(engine, "silent! s/zzz/y/");
        Assert.DoesNotContain(quietError, e => e is StatusMessageEvent { Message: var m } && m.Contains("E486"));
    }

    // ── バッファ（ホストの一覧） ─────────────────────────────────────────────

    private sealed class FakeWorkbench : IEditorWorkbench
    {
        public List<WorkbenchBuffer> List { get; } =
        [
            new(1, "a.txt", @"C:\w\a.txt", false, true, false, 1),
            new(2, "b.cs", @"C:\w\b.cs", true, false, true, 10),
            new(3, "c.cs", @"C:\w\src\c.cs", false, false, false, 3),
        ];
        public List<string> Calls { get; } = [];
        public IReadOnlyList<WorkbenchBuffer> Buffers => List;
        public string? ActivateBuffer(int number) { Calls.Add($"activate {number}"); return null; }
        public string? NewBuffer() { Calls.Add("new"); return null; }
        public string? CloseBuffer(int? number, bool force) { Calls.Add($"close {number?.ToString() ?? "current"} {force}"); return null; }
        public string? SaveAll(bool onlyModified) { Calls.Add("saveall"); return null; }
        public string? CloseAll(bool force, bool afterWrite) { Calls.Add($"closeall {force} {afterWrite}"); return null; }
        public string? RunInBuffers(IReadOnlyList<string>? paths, string command) { Calls.Add($"run {(paths == null ? "all" : string.Join(",", paths))} {command}"); return null; }
    }

    [Fact]
    public void Buffers_UseHostList()
    {
        var engine = Engine("x");
        var wb = new FakeWorkbench();
        engine.Workbench = wb;

        var ls = LastStatus(Ex(engine, "ls"));
        Assert.Contains("1 %a", ls);
        Assert.Contains("2 #  +", ls);

        Ex(engine, "b 3");
        Ex(engine, "b b.cs");
        Ex(engine, "b#");
        Ex(engine, "bn");
        Ex(engine, "blast");
        Assert.Equal(["activate 3", "activate 2", "activate 2", "activate 2", "activate 3"], wb.Calls);

        Assert.Contains("E89", LastStatus(Ex(engine, "bd 2")));
        Ex(engine, "bd! 2");
        Ex(engine, "bufdo s/a/b/");
        Assert.Contains("close 2 True", wb.Calls);
        Assert.Contains("run all s/a/b/", wb.Calls);
    }

    [Fact]
    public void Buffers_AmbiguousName_IsE93()
    {
        var engine = Engine("x");
        engine.Workbench = new FakeWorkbench();
        Assert.Contains("E93", LastStatus(Ex(engine, "b .cs")));
        Assert.Contains("E94", LastStatus(Ex(engine, "b nothing")));
    }

    [Fact]
    public void QuitAll_RefusesWhenHostHasModifiedBuffer()
    {
        var engine = Engine("x");
        engine.Workbench = new FakeWorkbench();
        var events = Ex(engine, "qa");
        Assert.Contains("E162", LastStatus(events));
        var forced = Ex(engine, "qa!");
        Assert.True(forced.OfType<QuitRequestedEvent>().Single().Force);
        var wqa = Ex(engine, "wqa");
        Assert.True(wqa.OfType<QuitRequestedEvent>().Single().AfterWrite);
    }

    [Fact]
    public void WindowCommands_BecomeHostRequests()
    {
        var engine = Engine("x");
        Assert.Equal(WindowCommandKind.Only, Ex(engine, "only").OfType<WindowCommandRequestedEvent>().Single().Kind);
        Assert.Equal(WindowNavDir.Left, Ex(engine, "wincmd h").OfType<WindowNavRequestedEvent>().Single().Dir);
        var resize = Ex(engine, "vertical resize +5").OfType<WindowCommandRequestedEvent>().Single();
        Assert.Equal((WindowCommandKind.IncreaseWidth, 5), (resize.Kind, resize.Count));
        Assert.True(Ex(engine, "vertical split").OfType<SplitRequestedEvent>().Single().Vertical);
        Assert.Equal(WindowCommandKind.Close, Ex(engine, "close").OfType<WindowCommandRequestedEvent>().Single().Kind);
    }

    // ── 引数リスト ───────────────────────────────────────────────────────

    [Fact]
    public void ArgList_ExpandsGlobAndSteps()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var n in new[] { "a.txt", "b.txt", "c.md" }) File.WriteAllText(Path.Combine(dir.FullName, n), n);
            var engine = Engine("x");
            engine.WorkingDirectory = dir.FullName;

            var open = Ex(engine, "args *.txt").OfType<OpenFileRequestedEvent>().Single();
            Assert.EndsWith("a.txt", open.FilePath);
            Assert.Equal("[a.txt] b.txt", LastStatus(Ex(engine, "args")));
            Assert.EndsWith("b.txt", Ex(engine, "next").OfType<OpenFileRequestedEvent>().Single().FilePath);
            Assert.Contains("E165", LastStatus(Ex(engine, "next")));
            Assert.EndsWith("a.txt", Ex(engine, "first").OfType<OpenFileRequestedEvent>().Single().FilePath);
        }
        finally { dir.Delete(true); }
    }

    // ── quickfix の追加分 ─────────────────────────────────────────────────

    [Fact]
    public void QuickfixGoto_IsZeroBased_AndRangeCountWorks()
    {
        var engine = Engine("x");
        Assert.Equal(-1, Ex(engine, "cc").OfType<QuickfixGotoEvent>().Single().Index);
        Assert.Equal(2, Ex(engine, "cc 3").OfType<QuickfixGotoEvent>().Single().Index);
        Assert.Equal(4, Ex(engine, "5cc").OfType<QuickfixGotoEvent>().Single().Index);
    }

    [Theory]
    [InlineData("cfirst", false, ListCommandKind.First)]
    [InlineData("clast", false, ListCommandKind.Last)]
    [InlineData("cnfile", false, ListCommandKind.NextFile)]
    [InlineData("cpfile", false, ListCommandKind.PreviousFile)]
    [InlineData("colder", false, ListCommandKind.Older)]
    [InlineData("cnewer", false, ListCommandKind.Newer)]
    [InlineData("lfirst", true, ListCommandKind.First)]
    [InlineData("llast", true, ListCommandKind.Last)]
    public void ListCommands_BecomeRequests(string cmd, bool location, ListCommandKind kind)
    {
        var engine = Engine("x");
        var evt = Ex(engine, cmd).OfType<ListCommandRequestedEvent>().Single();
        Assert.Equal((location, kind), (evt.LocationList, evt.Kind));
    }

    [Fact]
    public void Cdo_CarriesTheCommand()
    {
        var engine = Engine("x");
        var evt = Ex(engine, "cdo s/a/b/ | update").OfType<ListCommandRequestedEvent>().Single();
        Assert.Equal(ListCommandKind.Do, evt.Kind);
        Assert.Equal("s/a/b/ | update", evt.Argument);
    }

    // ── シェル（UI スレッドの外で） ─────────────────────────────────────────

    [Fact]
    public void Filter_IsRequested_AndAppliedWhenTextUnchanged()
    {
        var engine = Engine("b\na\nc");
        var request = Ex(engine, "1,2!sort").OfType<ShellCommandRequestedEvent>().Single().Request;
        Assert.Equal(ShellCommandMode.Filter, request.Mode);
        Assert.Equal("b\na\n", request.Input);
        Assert.Equal("b\na\nc", Text(engine));   // まだ当てていない

        engine.CompleteShellCommand(request, "a\nb\n", null);
        Assert.Equal("a\nb\nc", Text(engine));
        engine.ProcessKey("u");
        Assert.Equal("b\na\nc", Text(engine));
    }

    [Fact]
    public void Filter_Output_IsDroppedWhenTextChangedMeanwhile()
    {
        var engine = Engine("b\na");
        var request = Ex(engine, "%!sort").OfType<ShellCommandRequestedEvent>().Single().Request;
        engine.ProcessKey("x");
        var events = engine.CompleteShellCommand(request, "a\nb\n", null);
        Assert.Equal("\na", Text(engine));
        Assert.Contains(events, e => e is StatusMessageEvent { Message: var m } && m.StartsWith("E:"));
    }

    // ── :cd は作業フォルダーだけ ────────────────────────────────────────────

    [Fact]
    public void Cd_DoesNotTouchProcessDirectory()
    {
        var before = Directory.GetCurrentDirectory();
        var engine = Engine("x");
        Ex(engine, $"cd {Path.GetTempPath()}");
        Assert.Equal(before, Directory.GetCurrentDirectory());
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()), engine.WorkingDirectory);
    }

    // ── その他 ───────────────────────────────────────────────────────────

    [Fact]
    public void UserCommand_ExpandsArgsAndRange()
    {
        var engine = Engine("a\nb\nc");
        Ex(engine, "command! -range -nargs=1 Wrap <line1>,<line2>s/^/<args>/");
        Ex(engine, "2,3Wrap >");
        Assert.Equal("a\n>b\n>c", Text(engine));
        Assert.Contains("Wrap", LastStatus(Ex(engine, "command")));
        Ex(engine, "delcommand Wrap");
        Assert.Contains("E492", LastStatus(Ex(engine, "Wrap x")));
    }

    [Fact]
    public void Highlight_StoresAndLists()
    {
        var engine = Engine("x");
        var events = Ex(engine, "hi Search guibg=#ff0000 gui=bold");
        Assert.Equal("Search", events.OfType<HighlightChangedEvent>().Single().Group);
        Assert.Equal("#ff0000", engine.Config.Highlights.Resolve("Search")!.Background);
        Assert.Contains("guibg=#ff0000", LastStatus(Ex(engine, "hi Search")));
        Ex(engine, "hi link IncSearch Search");
        Assert.Equal("#ff0000", engine.Config.Highlights.Resolve("IncSearch")!.Background);
        Ex(engine, "hi clear");
        Assert.Null(engine.Config.Highlights.Resolve("Search"));
    }

    [Fact]
    public void FileType_IsRequestedFromSetfAndSetFt()
    {
        var engine = Engine("x");
        Assert.Equal("python", Ex(engine, "setf python").OfType<FileTypeRequestedEvent>().Single().FileType);
        Assert.Equal("rust", Ex(engine, "set ft=rust").OfType<FileTypeRequestedEvent>().Single().FileType);
    }

    [Fact]
    public void Redo_RedoesLastUndo()
    {
        var engine = Engine("abc");
        engine.ProcessKey("x");
        engine.ProcessKey("u");
        Ex(engine, "redo");
        Assert.Equal("bc", Text(engine));
    }

    [Fact]
    public void Messages_KeepsHistory()
    {
        var engine = Engine("x");
        Ex(engine, "echo 'one'");
        Ex(engine, "s/zzz/y/");
        var messages = LastStatus(Ex(engine, "messages"));
        Assert.Contains("one", messages);
        Assert.Contains("E486", messages);
    }

    [Fact]
    public void Help_ListsAndExplains()
    {
        var engine = Engine("x");
        Assert.Contains(":[範囲]s/pat/rep/", LastStatus(Ex(engine, "help")));
        Assert.Contains("ヤンク", LastStatus(Ex(engine, "help y")));
        Assert.Contains("E149", LastStatus(Ex(engine, "help nosuchthing")));
    }

    [Fact]
    public void StartInsert_EntersInsertMode()
    {
        var engine = Engine("abc");
        Ex(engine, "startinsert!");
        Assert.Equal(VimMode.Insert, engine.Mode);
        Assert.Equal(3, engine.Cursor.Column);
    }

    [Fact]
    public void Unlet_RemovesVariable()
    {
        var engine = Engine("x");
        Ex(engine, "let g:foo = 'bar'");
        Ex(engine, "unlet g:foo");
        Assert.Contains("E108", LastStatus(Ex(engine, "unlet g:foo")));
    }

    // ── 入力欄の編集 ─────────────────────────────────────────────────────

    [Fact]
    public void CommandLine_CursorMovesAndInsertsInTheMiddle()
    {
        var engine = Engine("aaa");
        engine.ProcessKey(":");
        foreach (var c in "s/a/c/") engine.ProcessKey(c.ToString());
        engine.ProcessKey("Left");                 // s/a/c|/
        engine.ProcessKey("Left");                 // s/a/|c/
        engine.ProcessKey("b");                    // s/a/b|c/
        var events = engine.ProcessKey("Home");
        var shown = events.OfType<CommandLineChangedEvent>().Last();
        Assert.Equal(":s/a/bc/", shown.Text);
        Assert.Equal(1, shown.Cursor);
        engine.ProcessKey("%");
        engine.ProcessKey("Return");
        Assert.Equal("bcaa", Text(engine));   // g なしなので各行の最初だけ
    }

    [Fact]
    public void CommandLine_CtrlW_CtrlU_Delete()
    {
        var engine = Engine("x");
        engine.ProcessKey(":");
        foreach (var c in "echo foo bar") engine.ProcessKey(c.ToString());
        engine.ProcessKey("w", ctrl: true);
        Assert.Equal("echo foo ", engine.CommandLine);
        engine.ProcessKey("Home");
        engine.ProcessKey("Delete");
        Assert.Equal("cho foo ", engine.CommandLine);
        engine.ProcessKey("End");
        engine.ProcessKey("Left");
        engine.ProcessKey("u", ctrl: true);
        Assert.Equal(" ", engine.CommandLine);
    }

    [Fact]
    public void CommandLine_CtrlR_InsertsRegisterAndWordUnderCursor()
    {
        var engine = Engine("hello world");
        engine.ProcessKey("y");
        engine.ProcessKey("w");
        engine.ProcessKey(":");
        engine.ProcessKey("r", ctrl: true);
        engine.ProcessKey("\"");
        Assert.Equal("hello ", engine.CommandLine);
        engine.ProcessKey("r", ctrl: true);
        engine.ProcessKey("w", ctrl: true);
        Assert.Equal("hello hello", engine.CommandLine);
    }

    [Fact]
    public void CommandLine_UpRecallsOnlyMatchingHistory()
    {
        var engine = Engine("x");
        Ex(engine, "set nu");
        Ex(engine, "echo 1");
        Ex(engine, "set ic");
        engine.ProcessKey(":");
        engine.ProcessKey("e");
        engine.ProcessKey("Up");
        Assert.Equal("echo 1", engine.CommandLine);
        engine.ProcessKey("Up");
        Assert.Equal("echo 1", engine.CommandLine);   // それより古い echo は無い
        engine.ProcessKey("Down");
        Assert.Equal("e", engine.CommandLine);
        engine.ProcessKey("p", ctrl: true);
        Assert.Equal("set ic", engine.CommandLine);
    }

    [Fact]
    public void CommandLine_CtrlC_Cancels()
    {
        var engine = Engine("x");
        engine.ProcessKey(":");
        engine.ProcessKey("d");
        engine.ProcessKey("c", ctrl: true);
        Assert.Equal(VimMode.Normal, engine.Mode);
        Assert.Equal("x", Text(engine));
    }

    [Fact]
    public void NormalMaps_AreNotAppliedToCommandContinuations()
    {
        // nnoremap : ; / nnoremap j gj があっても、q: の : や dj の j は割り当てない（Vim と同じ）
        var config = new VimConfig();
        config.ParseCommand("nnoremap : ;");
        config.ParseCommand("nnoremap ; :");
        config.ParseCommand("nnoremap j gj");
        var engine = new VimEngine(config);
        engine.SetText("a\nb\nc\nd");

        engine.ProcessKey("q");
        Assert.Single(engine.ProcessKey(":").OfType<CommandWindowRequestedEvent>());

        engine.ProcessKey("d");
        engine.ProcessKey("j");
        Assert.Equal("c\nd", Text(engine));

        // 回数の後は割り当てる（3; は 3: と同じく範囲付きのコマンドライン）
        engine.ProcessKey("2");
        engine.ProcessKey(";");
        Assert.Equal(VimMode.Command, engine.Mode);
    }

    [Fact]
    public void CommandWindow_IsRequestedWithHistory_AndChosenLineRuns()
    {
        var engine = Engine("a\nb");
        Ex(engine, "echo 1");
        Ex(engine, "echo 2");
        engine.ProcessKey("q");
        var request = engine.ProcessKey(":").OfType<CommandWindowRequestedEvent>().Single();
        Assert.Equal(':', request.Kind);
        Assert.Equal(["echo 1", "echo 2"], request.History);

        engine.ExecuteCommandWindowLine(':', "2d");
        Assert.Equal("a", Text(engine));

        engine.ProcessKey(":");
        engine.ProcessKey("x");
        var fromCtrlF = engine.ProcessKey("f", ctrl: true).OfType<CommandWindowRequestedEvent>().Single();
        Assert.Equal("x", fromCtrlF.Current);
        Assert.Equal(VimMode.Normal, engine.Mode);
    }

    // ── 分割の略し方 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("sp", false, null)]
    [InlineData("spl", false, null)]
    [InlineData("split a.txt", false, "a.txt")]
    [InlineData("new", false, null)]
    [InlineData("vs", true, null)]
    [InlineData("vsp", true, null)]
    [InlineData("vspli b.txt", true, "b.txt")]
    [InlineData("vne", true, null)]
    [InlineData("vnew", true, null)]
    [InlineData("vert sp", true, null)]
    public void Split_accepts_every_vim_abbreviation(string cmd, bool vertical, string? file)
    {
        var split = Ex(Engine("x"), cmd).OfType<SplitRequestedEvent>().Single();
        Assert.Equal(vertical, split.Vertical);
        Assert.Equal(file, split.FilePath);
    }
}
