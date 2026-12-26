using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Editor.Core.Models;

namespace Editor.Controls.Rendering;

/// <summary>
/// ヤンクした範囲を一瞬光らせる（Neovim の highlight_on_yank・IdeaVim の highlightedyank）。
/// 選択と同じ色で本文の下に敷き、<see cref="YankFlashDuration"/> で消す。キーの入力は止めない。
/// </summary>
public partial class EditorCanvas
{
    /// <summary>光らせておく時間。</summary>
    public static readonly TimeSpan YankFlashDuration = TimeSpan.FromMilliseconds(200);

    private (CursorPosition Start, CursorPosition End, bool Linewise)? _yankFlash;
    private DispatcherTimer? _yankFlashTimer;

    /// <summary>いま光らせている範囲があるか（テスト用）。</summary>
    public bool IsYankFlashVisible => _yankFlash is not null;

    /// <summary>範囲（両端を含む）を光らせる。続けてヤンクしたら新しい範囲に置き換える。</summary>
    public void FlashYank(CursorPosition start, CursorPosition end, bool linewise)
    {
        if (end.Line < start.Line || (end.Line == start.Line && end.Column < start.Column))
            (start, end) = (end, start);
        _yankFlash = (start, end, linewise);
        if (_yankFlashTimer is null)
        {
            _yankFlashTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = YankFlashDuration };
            _yankFlashTimer.Tick += (_, _) => ClearYankFlash();
        }
        _yankFlashTimer.Stop();
        _yankFlashTimer.Start();
        InvalidateVisual();
    }

    /// <summary>光りを消す（時間切れ・本文の編集）。</summary>
    public void ClearYankFlash()
    {
        _yankFlashTimer?.Stop();
        if (_yankFlash is null) return;
        _yankFlash = null;
        InvalidateVisual();
    }

    private void DrawYankFlash(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (_yankFlash is not { } flash || line < flash.Start.Line || line > flash.End.Line) return;

        double left = textLeft;
        double width = RenderSize.Width - textLeft;
        if (!flash.Linewise)
        {
            int startCol = Math.Min(line == flash.Start.Line ? flash.Start.Column : 0, lineText.Length);
            int endCol = Math.Min(line == flash.End.Line ? flash.End.Column + 1 : lineText.Length, lineText.Length);
            left = textLeft + GetVisualX(lineText, startCol) - _scrollOffsetX;
            width = GetVisualX(lineText, endCol) - GetVisualX(lineText, startCol);
            // 行をまたぐヤンクの途中の空行も、光ったと分かるよう 1 文字ぶんは塗る。
            if (width <= 0 && line != flash.End.Line) width = Math.Max(1, _charWidth);
        }
        if (width > 0)
            dc.DrawRectangle(Theme.SelectionBg, null, new Rect(left, y, width, _lineHeight));
    }
}
