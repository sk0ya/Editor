using System.Windows;
using System.Windows.Media;
using Editor.Core.Navigation;

namespace Editor.Controls.Rendering;

/// <summary>
/// 画面内ジャンプ（PeasyMotion・EasyMotion）の札。飛び先の単語の頭の文字の上に、キャレットと同じ色の札を重ねる
/// （本文はずらさない）。1 文字目を打ったあとは、残った札の残りの文字だけを出す。打鍵を受けるのは VimEditorControl。
/// </summary>
public partial class EditorCanvas
{
    private Dictionary<int, List<JumpLabel>> _jumpLabelsByLine = [];
    private string _jumpTyped = "";

    /// <summary>札を出しているか。</summary>
    public bool HasJumpLabels => _jumpLabelsByLine.Count > 0;

    /// <summary>札を出す（空なら消す）。<paramref name="typed"/> は打ち終えた頭の文字（その分は札から落として描く）。</summary>
    public void SetJumpLabels(IReadOnlyList<JumpLabel> labels, string typed = "")
    {
        _jumpTyped = typed;
        _jumpLabelsByLine = labels
            .GroupBy(l => l.Position.Line)
            .ToDictionary(g => g.Key, g => g.ToList());
        InvalidateVisual();
    }

    /// <summary>いま画面に丸ごと見えている本文の行と、その中で見えている桁の範囲（終わりは含まない）。
    /// 見出し行（sticky lines）の下に隠れた行・折り返しの注釈行・横にはみ出した桁は含めない。</summary>
    public IReadOnlyList<(int Line, int StartColumn, int EndColumn)> VisibleTextSpans()
    {
        var spans = new List<(int, int, int)>();
        if (_lineHeight <= 0 || _lines.Length == 0) return spans;
        MeasureChar();
        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
        double textWidth = RenderSize.Width - gutterWidth - (_showMinimap ? MinimapWidth : 0) - (_showScrollbar ? OverlayRenderer.ScrollbarSize : 0);
        double top = StickyLinesHeight;
        double bottom = RenderSize.Height - (_showScrollbar && !EffectiveWrapLines && TotalContentWidth > RenderSize.Width + 1 ? OverlayRenderer.ScrollbarSize : 0);
        int first = FirstVisibleLine;
        int last = Math.Min(TotalVisualLines - 1, first + _visibleLines + 1);
        for (int vi = first; vi <= last; vi++)
        {
            double y = vi * _lineHeight - _scrollOffsetY;
            if (y < top - 0.5 || y + _lineHeight > bottom + 0.5) continue;
            var segment = GetVisualSegment(vi);
            if (segment.IsVirtualRow || segment.BufferLine >= _lines.Length) continue;
            string text = _lines[segment.BufferLine];
            if (EffectiveWrapLines)
            {
                spans.Add((segment.BufferLine, segment.StartColumn, Math.Min(GetSegmentEndColumn(vi), text.Length)));
                continue;
            }
            SetActiveLine(segment.BufferLine);
            int start = Math.Clamp(VisualXToCol(text, _scrollOffsetX), 0, text.Length);
            int end = Math.Clamp(VisualXToCol(text, _scrollOffsetX + Math.Max(0, textWidth - _charWidth)), 0, text.Length);
            spans.Add((segment.BufferLine, start, Math.Max(start, end)));
        }
        SetActiveLine(-1);
        return spans;
    }

    private void DrawJumpLabels(DrawingContext dc, int line, double y, double textLeft, string lineText, int segStart, int segEnd)
    {
        if (!_jumpLabelsByLine.TryGetValue(line, out var labels)) return;
        foreach (var label in labels)
        {
            int col = label.Position.Column;
            if (col < segStart || col >= Math.Max(segEnd, segStart + 1) || col > lineText.Length) continue;
            string shown = label.Text.Length > _jumpTyped.Length ? label.Text[_jumpTyped.Length..] : label.Text;
            var ft = FormatText(shown, Theme.CursorForeground);
            ft.SetFontWeight(FontWeights.Bold);
            double x = textLeft + GetVisualX(lineText, col) - _scrollOffsetX;
            double width = Math.Max(ft.WidthIncludingTrailingWhitespace, _charWidth) + 2;
            var rect = new Rect(x - 1, y + 1, width, Math.Max(1, _lineHeight - 2));
            dc.DrawRoundedRectangle(Theme.CursorBackground, null, rect, 2, 2);
            dc.DrawText(ft, new Point(x, y + (_lineHeight - ft.Height) / 2));
        }
    }
}
