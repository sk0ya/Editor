using System.Windows;
using Editor.Controls.Themes;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Controls.Tests;

/// <summary>
/// コマンドラインの見せ方：入力欄のキャレット、複数行のメッセージの一覧、履歴窓（q:）、:highlight の色。
/// </summary>
public sealed class CommandLineUiTests
{
    private static void Keys(VimEditorControl editor, string keys)
    {
        foreach (var ch in keys) editor.ProcessKey(ch.ToString(), false, false, false);
    }

    // UI スレッドのままディスパッチャを一巡させる（別スレッドから戻ってくる続きを処理する）
    private static void PumpOnce()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Thread.Sleep(20);
    }

    [Fact]
    public void Caret_is_shown_where_the_cursor_is()
        => WithEditor((editor, bar) =>
        {
            Keys(editor, ":ab");
            Assert.Equal(3, bar.CurrentCommandCursor);           // ":ab|"
            editor.ProcessKey("Left", false, false, false);
            Assert.Equal(2, bar.CurrentCommandCursor);           // ":a|b"
            Assert.Equal(":ab", bar.CurrentCommandLineText);
            Keys(editor, "X");
            Assert.Equal(":aXb", bar.CurrentCommandLineText);
        });

    [Fact]
    public void Multi_line_message_opens_the_list_and_Enter_closes_it()
        => WithEditor((editor, bar) =>
        {
            Keys(editor, ":%p");
            editor.ProcessKey("Return", false, false, false);
            Assert.True(bar.IsMessageOpen);
            Assert.Contains("abc", bar.CurrentMessage);

            editor.ProcessKey("Return", false, false, false);
            Assert.False(bar.IsMessageOpen);
            Assert.Equal(VimMode.Normal, editor.Engine.Mode);
        });

    [Fact]
    public void Other_key_closes_the_list_and_still_works()
        => WithEditor((editor, bar) =>
        {
            Keys(editor, ":reg");
            editor.ProcessKey("Return", false, false, false);
            Assert.True(bar.IsMessageOpen);

            Keys(editor, ":");
            Assert.False(bar.IsMessageOpen);
            Assert.Equal(VimMode.Command, editor.Engine.Mode);
        });

    [Fact]
    public void Command_window_edits_history_and_runs_the_line()
        => WithEditor((editor, bar) =>
        {
            Keys(editor, ":2d");
            editor.ProcessKey("Return", false, false, false);   // "ほげ" だけが残る
            editor.SetText("a\nb\nc");

            Keys(editor, "q:");
            Assert.True(editor.IsCommandWindowOpen);
            Assert.Contains("2d", bar.CurrentCommandWindowText);

            // 最後の空の行から 1 つ上（2d）へ、3 に直して実行
            Keys(editor, "k");
            Keys(editor, "r3");
            editor.ProcessKey("Return", false, false, false);

            Assert.False(editor.IsCommandWindowOpen);
            Assert.False(bar.IsCommandWindowOpen);
            Assert.Equal("a\nb", editor.Text);

            // nnoremap : ; があっても q: で開く（q の後の 1 文字には割り当てを当てない）
            editor.Engine.Config.ParseCommand("nnoremap : ;");
            Keys(editor, "q:");
            Assert.True(editor.IsCommandWindowOpen, "q: with ':' remapped");
        });

    [Fact]
    public void Command_window_closes_with_ctrl_c_and_colon_q()
        => WithEditor((editor, bar) =>
        {
            Keys(editor, "q:");
            editor.ProcessKey("c", true, false, false);
            Assert.False(editor.IsCommandWindowOpen);

            Keys(editor, "q:");
            Keys(editor, ":q");
            editor.ProcessKey("Return", false, false, false);
            Assert.False(editor.IsCommandWindowOpen);
            Assert.False(bar.IsCommandWindowOpen);
            Assert.Equal("ほげ\nabc", editor.Text);
        });

    [Fact]
    public void Highlight_overrides_the_theme_colour_and_survives_a_theme_change()
        => WithEditor((editor, _) =>
        {
            Keys(editor, ":hi Search guibg=#123456");
            editor.ProcessKey("Return", false, false, false);
            Assert.Equal("#FF123456", ((System.Windows.Media.SolidColorBrush)editor.EffectiveTheme.SearchHighlightBg).Color.ToString());

            editor.SetTheme(EditorTheme.Nord);
            Assert.Equal("#FF123456", ((System.Windows.Media.SolidColorBrush)editor.EffectiveTheme.SearchHighlightBg).Color.ToString());
            Assert.Same(EditorTheme.Nord, editor.Theme);

            Keys(editor, ":hi clear");
            editor.ProcessKey("Return", false, false, false);
            Assert.Same(EditorTheme.Nord.SearchHighlightBg, editor.EffectiveTheme.SearchHighlightBg);
        });

    [Fact]
    public void Location_list_from_lvimgrep_steps_through_this_file()
        => WithEditor((editor, bar) =>
        {
            editor.SetText("x\nfoo 1\ny\nfoo 2");
            Keys(editor, ":lvimgrep /foo/");
            editor.ProcessKey("Return", false, false, false);
            Assert.Equal(1, editor.Engine.Cursor.Line);
            Keys(editor, ":lnext");
            editor.ProcessKey("Return", false, false, false);
            Assert.Equal(3, editor.Engine.Cursor.Line);
            Keys(editor, ":lnext");
            editor.ProcessKey("Return", false, false, false);
            Assert.Contains("E553", bar.CurrentStatus);
            Keys(editor, ":lopen");
            editor.ProcessKey("Return", false, false, false);
            Assert.Contains("foo 2", bar.CurrentMessage);
        });

    [Fact]
    public void Shell_filter_runs_off_the_ui_thread_and_comes_back()
        => WithEditor((editor, bar) =>
        {
            editor.SetText("b\na");
            Keys(editor, ":%!sort");
            editor.ProcessKey("Return", false, false, false);
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (editor.Text != "a\nb" && DateTime.UtcNow < deadline)
                PumpOnce();
            Assert.Equal("a\nb", editor.Text);
            Assert.Contains("filtered", bar.CurrentStatus);
        });

    private static void WithEditor(Action<VimEditorControl, VimStatusBar> action)
        => WpfTestHost.Run(() =>
        {
            var bar = new VimStatusBar();
            var editor = new VimEditorControl();
            var panel = new System.Windows.Controls.StackPanel();
            panel.Children.Add(editor);
            panel.Children.Add(bar);
            Window? window = null;
            try
            {
                window = WpfTestHost.Load(panel);
                editor.SetSharedStatusBar(bar);
                editor.SyncStatusBar();
                editor.SetText("ほげ\nabc");
                editor.VimEnabled = true;
                // ユーザーの vimrc（nnoremap ; : など）に左右されない
                editor.Engine.Config.NormalMaps.Clear();
                editor.Engine.Config.VisualMaps.Clear();
                action(editor, bar);
            }
            finally
            {
                try { window?.Close(); }
                finally
                {
                    if (window != null) window.Content = null;
                    editor.Dispose();
                }
            }
        });
}
