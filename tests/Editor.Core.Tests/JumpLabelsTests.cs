using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Models;
using Editor.Core.Navigation;

namespace Editor.Core.Tests;

/// <summary>画面内ジャンプ（PeasyMotion・EasyMotion）の札の決め方と、Ex コマンド・.vimrc の :vsc からの入口。</summary>
public class JumpLabelsTests
{
    [Theory]
    [InlineData("foo bar", new[] { 0, 4 })]
    [InlineData("  a.b(c)", new[] { 2, 4, 6 })]
    [InlineData("    }", new[] { 4 })]              // 記号だけの行は最初の文字
    [InlineData("/// <b>x</b>", new[] { 5, 7, 10 })]
    [InlineData("", new int[0])]
    [InlineData("   ", new int[0])]
    [InlineData("日本語 text", new[] { 0, 4 })]
    public void WordStarts(string text, int[] expected)
        => Assert.Equal(expected, JumpLabels.WordStarts(text).ToArray());

    [Fact]
    public void Assign_GivesTheNearestTargetsTheFirstKeys_AndSkipsTheCaret()
    {
        var caret = new CursorPosition(5, 4);
        var targets = new[] { new CursorPosition(9, 0), new CursorPosition(5, 4), new CursorPosition(5, 10), new CursorPosition(4, 0) };
        var labels = JumpLabels.Assign(targets, caret, "asd");
        Assert.Equal(3, labels.Count);
        Assert.Equal(new JumpLabel(new CursorPosition(5, 10), "a"), labels[0]);  // 同じ行
        Assert.Equal(new JumpLabel(new CursorPosition(4, 0), "s"), labels[1]);   // 1 行上
        Assert.Equal(new JumpLabel(new CursorPosition(9, 0), "d"), labels[2]);
    }

    [Fact]
    public void Assign_UsesTwoLetterLabels_WhenThereAreMoreTargetsThanKeys()
    {
        var targets = Enumerable.Range(0, 5).Select(i => new CursorPosition(i + 1, 0));   // 行が違うので重ならない
        var labels = JumpLabels.Assign(targets, CursorPosition.Zero, "ab");
        Assert.Equal(["aa", "ab", "ba", "bb"], labels.Select(l => l.Text).ToArray());   // 2×2 を超えた 5 つ目は札なし
    }

    [Fact]
    public void Assign_DropsTargetsThatWouldOverlapThePreviousLabel()
    {
        // 同じ行の 0・1・3 桁：1 文字の札でも 1 桁目は 0 桁目の札とくっつくので落とす
        var targets = new[] { new CursorPosition(1, 0), new CursorPosition(1, 1), new CursorPosition(1, 3) };
        var labels = JumpLabels.Assign(targets, CursorPosition.Zero, "asd");
        Assert.Equal([0, 3], labels.Select(l => l.Position.Column).OrderBy(c => c).ToArray());
    }

    [Fact]
    public void Filter_NarrowsByThePrefix_AndReportsTheHit()
    {
        var labels = JumpLabels.Assign(Enumerable.Range(0, 5).Select(i => new CursorPosition(i + 1, 0)), CursorPosition.Zero, "ab");
        var rest = JumpLabels.Filter(labels, "b", out var none);
        Assert.Null(none);
        Assert.Equal(["ba", "bb"], rest.Select(l => l.Text).ToArray());
        JumpLabels.Filter(labels, "ba", out var hit);
        Assert.Equal(new CursorPosition(3, 0), hit!.Value.Position);
        Assert.Empty(JumpLabels.Filter(labels, "x", out _));
    }

    [Theory]
    [InlineData("ツール.InvokePeasyMotion", JumpLabelKind.Word)]
    [InlineData("Tools.InvokePeasyMotion", JumpLabelKind.Word)]
    [InlineData("ツール.InvokePeasyMotionTextSelect", JumpLabelKind.WordSelect)]
    [InlineData("ツール.InvokePeasyMotionLineJumpToWordBegining", JumpLabelKind.LineWord)]
    public void PeasyMotionCommandNames(string name, JumpLabelKind kind)
        => Assert.Equal(kind, JumpLabels.FromPeasyMotionCommand(name));

    [Fact]
    public void OtherVisualStudioCommands_AreNotJumps()
        => Assert.Null(JumpLabels.FromPeasyMotionCommand("編集.定義へ移動"));

    [Theory]
    [InlineData("JumpWord", JumpLabelKind.Word)]
    [InlineData("JumpSelect", JumpLabelKind.WordSelect)]
    [InlineData("JumpLine", JumpLabelKind.LineWord)]
    [InlineData("vsc ツール.InvokePeasyMotion", JumpLabelKind.Word)]
    [InlineData("vsc ツール.InvokePeasyMotionTextSelect", JumpLabelKind.WordSelect)]
    public void ExCommands_RequestJumpLabels(string command, JumpLabelKind kind)
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText("foo bar baz");
        var events = engine.ExecuteExCommand(command);
        Assert.Equal(kind, Assert.Single(events.OfType<JumpLabelsRequestedEvent>()).Kind);
    }

    [Fact]
    public void VimrcMapping_s_ToPeasyMotion_RequestsJumpLabels()
    {
        var engine = new VimEngine(new VimConfig());
        engine.SetText("foo bar baz");
        engine.ExecuteExCommand("nnoremap s :vsc ツール.InvokePeasyMotion<CR>");
        var events = engine.ProcessKey("s");
        Assert.Equal(JumpLabelKind.Word, Assert.Single(events.OfType<JumpLabelsRequestedEvent>()).Kind);
    }

    [Fact]
    public void OtherVsc_StillReportsAnUnknownCommand()
    {
        var engine = new VimEngine(new VimConfig());
        var events = engine.ExecuteExCommand("vsc 編集.定義へ移動");
        Assert.Empty(events.OfType<JumpLabelsRequestedEvent>());
    }
}
