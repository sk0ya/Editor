using System.Windows.Input;
using Editor.Core.Models;
using Editor.Core.Navigation;

namespace Editor.Controls;

/// <summary>
/// 画面内ジャンプ（PeasyMotion・AceJump・EasyMotion）。<see cref="JumpLabelsRequestedEvent"/>（<c>:JumpWord</c> など、
/// .vimrc の <c>:vsc ツール.InvokePeasyMotion</c>）で、画面に見えている単語の頭に札を出し、札の文字を打つとそこへ飛ぶ。
/// 札の間の打鍵は Vim へ流さない（PreviewKeyDown で使い切る＝日本語 IME が開いていても IME に取られない）。
/// Esc・札に無い文字・スクロール・焦点が外れたら取り消す。
/// </summary>
public partial class VimEditorControl
{
    private sealed class JumpSession
    {
        public required JumpLabelKind Kind { get; init; }
        public required CursorPosition Origin { get; init; }
        public required IReadOnlyList<JumpLabel> All { get; init; }
        public IReadOnlyList<JumpLabel> Remaining { get; set; } = [];
        public string Typed { get; set; } = "";
    }

    private JumpSession? _jumpSession;
    private bool _jumpCancelHooked;

    /// <summary>札を出している最中か（テスト・ホスト用）。</summary>
    public bool IsJumpLabelsActive => _jumpSession is not null;

    /// <summary>いま残っている札（テスト用）。</summary>
    internal IReadOnlyList<JumpLabel> JumpLabelsRemaining => _jumpSession?.Remaining ?? [];

    private void StartJumpLabels(JumpLabelKind kind)
    {
        CancelJumpLabels(silent: true);
        HookJumpCancel();
        var caret = _engine.Cursor;
        var buffer = _engine.CurrentBuffer.Text;
        var targets = new List<CursorPosition>();
        foreach (var (line, start, end) in Canvas.VisibleTextSpans())
        {
            if (kind == JumpLabelKind.LineWord && line != caret.Line) continue;
            if (line >= buffer.LineCount) continue;
            var text = buffer.GetLine(line);
            foreach (var col in JumpLabels.WordStarts(text))
                if (col >= start && col < Math.Max(end, start + 1))
                    targets.Add(new CursorPosition(line, col));
        }
        var labels = JumpLabels.Assign(targets, caret);
        if (labels.Count == 0)
        {
            ActiveStatusBar.UpdateStatus("Jump: no targets on screen");
            return;
        }
        _jumpSession = new JumpSession { Kind = kind, Origin = caret, All = labels, Remaining = labels };
        Canvas.SetJumpLabels(labels);
        ActiveStatusBar.UpdateStatus("Jump: type a label (Esc to cancel)");
    }

    /// <summary>札を出している間の打鍵。扱ったら true（呼び出し側が Handled にする）。</summary>
    internal bool HandleJumpLabelKey(Key actualKey, ModifierKeys modifiers)
    {
        if (_jumpSession is not { } session) return false;
        if (actualKey is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.None)
            return true;   // 修飾キーだけ：待ち続ける
        if (actualKey == Key.Escape || (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            CancelJumpLabels();
            return true;
        }

        var key = GetVimKey(actualKey, (modifiers & ModifierKeys.Shift) != 0);
        if (key is null)
            return false;   // 押し下げでは文字が分からない（Unicode で注入された文字など）——続く文字入力で選ぶ（HandleJumpLabelText）
        if (key.Length != 1)
        {
            CancelJumpLabels();   // 矢印・Enter など
            return true;
        }
        HandleJumpLabelChar(session, key);
        return true;
    }

    /// <summary>文字入力（TextInput）で届いた札の文字。押し下げで扱えなかった分だけここへ来る。</summary>
    internal bool HandleJumpLabelText(string text)
    {
        if (_jumpSession is not { } session) return false;
        foreach (var ch in text)
        {
            if (_jumpSession is null) break;
            HandleJumpLabelChar(session, ch.ToString());
        }
        return true;
    }

    private void HandleJumpLabelChar(JumpSession session, string key)
    {
        session.Typed += key;
        var rest = JumpLabels.Filter(session.Remaining, session.Typed, out var hit);
        if (hit is { } target)
        {
            FinishJump(session, target.Position);
            return;
        }
        if (rest.Count == 0)
        {
            CancelJumpLabels();
            return;
        }
        session.Remaining = rest;
        Canvas.SetJumpLabels(rest, session.Typed);
    }

    private void FinishJump(JumpSession session, CursorPosition target)
    {
        _jumpSession = null;
        Canvas.SetJumpLabels([]);
        ActiveStatusBar.UpdateStatus("");
        ClearSelectionRangeState();
        if (session.Kind == JumpLabelKind.WordSelect)
        {
            ProcessVimEvents(_engine.SetSelection(new Selection(session.Origin, target, SelectionType.Character)));
            return;
        }
        ProcessVimEvents(_engine.JumpTo(target));
    }

    private void CancelJumpLabels(bool silent = false)
    {
        if (_jumpSession is null) return;
        _jumpSession = null;
        Canvas.SetJumpLabels([]);
        if (!silent) ActiveStatusBar.UpdateStatus("");
    }

    private void HookJumpCancel()
    {
        if (_jumpCancelHooked) return;
        _jumpCancelHooked = true;
        // 札は画面の位置に貼ってあるので、動いたら外す。
        Canvas.ScrollChanged += (_, _) => CancelJumpLabels();
        LostKeyboardFocus += (_, e) =>
        {
            if (!IsKeyboardFocusWithin) CancelJumpLabels();
        };
        Canvas.MouseClicked += (_, _) => CancelJumpLabels();
    }
}
