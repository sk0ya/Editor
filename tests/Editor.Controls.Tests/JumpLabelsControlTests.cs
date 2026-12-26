using System.Windows.Input;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Controls.Tests;

/// <summary>画面内ジャンプ：札を出す・札の文字で飛ぶ・選択して飛ぶ・取り消す・ジャンプの記録で戻る。</summary>
public sealed class JumpLabelsControlTests
{
    private static Key KeyOf(char c) => (Key)Enum.Parse(typeof(Key), c.ToString().ToUpperInvariant());

    private static void Type(VimEditorControl editor, string label)
    {
        foreach (var c in label)
            Assert.True(editor.HandleJumpLabelKey(KeyOf(c), ModifierKeys.None));
    }

    [Fact]
    public void JumpWord_ShowsLabels_AndTypingOneJumpsThere()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("alpha beta gamma\ndelta epsilon");
            editor.ExecuteCommand("JumpWord");
            Assert.True(editor.IsJumpLabelsActive);
            Assert.True(editor.Canvas.HasJumpLabels);

            var target = editor.JumpLabelsRemaining.Single(l => l.Position == new CursorPosition(1, 6));
            Type(editor, target.Text);

            Assert.False(editor.IsJumpLabelsActive);
            Assert.False(editor.Canvas.HasJumpLabels);
            Assert.Equal(new CursorPosition(1, 6), editor.Engine.Cursor);

            // ジャンプの記録に積んであるので '' で戻れる
            editor.ProcessKey("'", false, false, false);
            editor.ProcessKey("'", false, false, false);
            Assert.Equal(0, editor.Engine.Cursor.Line);
        }));
    }

    [Fact]
    public void JumpSelect_SelectsFromTheCaretToTheTarget()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("alpha beta gamma");
            editor.ExecuteCommand("JumpSelect");
            var target = editor.JumpLabelsRemaining.Single(l => l.Position.Column == 11);
            Type(editor, target.Text);
            Assert.Equal(VimMode.Visual, editor.Engine.Mode);
            Assert.Equal(new CursorPosition(0, 11), editor.Engine.Cursor);
        }));
    }

    [Fact]
    public void JumpLine_OnlyLabelsTheCaretLine()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("one two\nthree four");
            editor.ExecuteCommand("JumpLine");
            Assert.All(editor.JumpLabelsRemaining, l => Assert.Equal(0, l.Position.Line));
            Assert.Single(editor.JumpLabelsRemaining);   // 「two」だけ（キャレットの one は除く）
        }));
    }

    [Fact]
    public void EscapeOrAnUnknownKey_Cancels_WithoutMoving()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("alpha beta gamma");
            editor.ExecuteCommand("JumpWord");
            Assert.True(editor.HandleJumpLabelKey(Key.Escape, ModifierKeys.None));
            Assert.False(editor.IsJumpLabelsActive);
            Assert.Equal(CursorPosition.Zero, editor.Engine.Cursor);

            editor.ExecuteCommand("JumpWord");
            Assert.True(editor.HandleJumpLabelKey(Key.D9, ModifierKeys.None));   // 札に無い文字
            Assert.False(editor.IsJumpLabelsActive);
            Assert.Equal(CursorPosition.Zero, editor.Engine.Cursor);
        }));
    }

    [Fact]
    public void LabelsTypedAsTextInput_AlsoJump()
    {
        // 押し下げで文字が分からない打鍵（Unicode で注入された文字など）は文字入力の側で札を選ぶ
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("alpha beta gamma");
            editor.ExecuteCommand("JumpWord");
            Assert.False(editor.HandleJumpLabelKey(Key.OemClear, ModifierKeys.None));
            var target = editor.JumpLabelsRemaining.Single(l => l.Position.Column == 6);
            Assert.True(editor.HandleJumpLabelText(target.Text));
            Assert.Equal(new CursorPosition(0, 6), editor.Engine.Cursor);
            Assert.Equal(VimMode.Normal, editor.Engine.Mode);
        }));
    }

    [Fact]
    public void VimrcPeasyMotionMapping_StartsTheJump()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("alpha beta gamma");
            editor.ExecuteCommand("nnoremap s :vsc ツール.InvokePeasyMotion<CR>");
            editor.ProcessKey("s", false, false, false);
            Assert.True(editor.IsJumpLabelsActive);
        }));
    }
}
