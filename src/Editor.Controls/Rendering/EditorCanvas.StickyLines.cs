using System.Windows;
using System.Windows.Media;

namespace Editor.Controls.Rendering;

/// <summary>
/// スクロールしても上に残す見出し行（sticky lines）。どの行を出すかはホストが
/// <see cref="StickyHeaderProvider"/> で答え（<see cref="Editor.Core.Lsp.StickyScopeBuilder"/>）、
/// ここは本文の上の層に、行番号と色付きの本文ごと重ねて描くだけ。押すとその宣言へ飛ぶ。
/// </summary>
public partial class EditorCanvas
{
    private IReadOnlyList<int> _stickyLines = [];

    /// <summary>画面の一番上に出ているバッファの行から、見出しにする行を上から順に返す。null なら出さない。</summary>
    public Func<int, IReadOnlyList<int>>? StickyHeaderProvider { get; set; }

    /// <summary>見出し行が押された（引数はその宣言のバッファ行）。</summary>
    public event Action<int>? StickyLineClicked;

    /// <summary>いま描いている見出し行の数（テスト用）。</summary>
    public int StickyLineCount => _stickyLines.Count;

    private void DrawStickyLines(DrawingContext over, GlyphMetrics metrics, int firstVisualLine, double textLeft,
        double gutterWidth, double baseOffsetX, Size size,
        (int Bp, int Bulb, int Test, int LineNum, double Fold) gutter)
    {
        _stickyLines = [];
        if (StickyHeaderProvider is null || _lineHeight <= 0 || _lines.Length == 0)
            return;
        // 少しでもスクロールした行が上端にかかっていれば、それが「一番上の行」。
        int topLine = GetVisualSegment(firstVisualLine).BufferLine;
        var lines = StickyHeaderProvider(topLine);
        if (lines.Count == 0)
            return;

        // カーソルの行を隠さない（見出しの下に潜ったら、見出しの方を減らす）。
        int rows = lines.Count;
        double cursorY = GetCursorPixelPosition().Y;
        if (cursorY >= 0 && cursorY < rows * _lineHeight)
            rows = Math.Max(0, (int)Math.Floor(cursorY / _lineHeight + 1e-6)); // 割り算の誤差で 1 行減らさない
        // 画面の半分を超えて覆わない。
        rows = Math.Min(rows, Math.Max(0, (int)(size.Height / _lineHeight / 2)));
        if (rows == 0)
            return;
        _stickyLines = rows == lines.Count ? lines : lines.Take(rows).ToList();

        for (int i = 0; i < _stickyLines.Count; i++)
        {
            int line = _stickyLines[i];
            if (line < 0 || line >= _lines.Length) continue;
            double y = i * _lineHeight;
            string text = _lines[line];

            over.DrawRectangle(Theme.Background, null, new Rect(0, y, size.Width, _lineHeight));
            over.DrawRectangle(Theme.LineNumberBg, null, new Rect(0, y, size.Width, _lineHeight));
            // 本文と見分けがつくよう、文字の色をごく薄く重ねる（明色のテーマでは地と行番号の地が同じ色）。
            over.DrawRectangle(StickyTint(), null, new Rect(0, y, size.Width, _lineHeight));
            if (_showLineNumbers)
            {
                GutterRenderer.DrawLineNumberAndFold(over, Theme, metrics, line, y,
                    _blameColWidth, gutter.Bp, gutter.Bulb, gutter.Test, gutter.LineNum, gutter.Fold,
                    _cursor.Line, _relativeNumber, _lineNumberWidth,
                    _closedFoldStarts, _openFoldStarts, hoveredFoldLine: -1, _gitDiff,
                    labelFor: _lineNumberLabel);
            }

            if (size.Width <= textLeft || text.Length == 0) continue;
            var rowClip = new RectangleGeometry(new Rect(textLeft, y, size.Width - textLeft, _lineHeight));
            rowClip.Freeze();
            over.PushClip(rowClip);
            try
            {
                SetActiveLine(line);
                _scrollOffsetX = baseOffsetX;
                if (IsCacheableLineText(line, text))
                {
                    var drawing = GetLineTextDrawing(line, text, 0);
                    over.PushTransform(new TranslateTransform(textLeft - _scrollOffsetX, y + (_lineHeight - drawing.Height) / 2));
                    over.DrawDrawing(drawing.Drawing);
                    over.Pop();
                }
                else
                {
                    DrawLineText(over, line, text, y, textLeft);
                }
            }
            finally
            {
                over.Pop();
                _scrollOffsetX = baseOffsetX;
            }
        }

        // 本文との境目。
        double bottom = _stickyLines.Count * _lineHeight;
        var pen = new Pen(Theme.IndentGuideBrush, 1);
        pen.Freeze();
        over.DrawLine(pen, new Point(0, bottom - 0.5), new Point(size.Width, bottom - 0.5));
    }

    private Brush? _stickyTint;
    private Brush? _stickyTintSource;

    private Brush StickyTint()
    {
        if (_stickyTint is not null && ReferenceEquals(_stickyTintSource, Theme.Foreground))
            return _stickyTint;
        var fg = Theme.Foreground is SolidColorBrush solid ? solid.Color : Colors.Gray;
        var tint = new SolidColorBrush(Color.FromArgb(0x12, fg.R, fg.G, fg.B));
        tint.Freeze();
        _stickyTintSource = Theme.Foreground;
        return _stickyTint = tint;
    }

    /// <summary>見出し行の上の押下なら、その宣言へ飛ばして true。</summary>
    private bool TryClickStickyLine(Point point)
    {
        if (_stickyLines.Count == 0 || _lineHeight <= 0 || point.Y < 0) return false;
        if (_showMinimap && point.X >= RenderSize.Width - MinimapWidth) return false;
        int row = (int)(point.Y / _lineHeight);
        if (row >= _stickyLines.Count) return false;
        StickyLineClicked?.Invoke(_stickyLines[row]);
        return true;
    }

    /// <summary>見出し行が覆っている高さ（その下の本文は隠れている）。</summary>
    internal double StickyLinesHeight => _stickyLines.Count * _lineHeight;
}
