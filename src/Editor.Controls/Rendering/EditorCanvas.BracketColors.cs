using System.Windows.Media;
using Editor.Core.Editing;

namespace Editor.Controls.Rendering;

/// <summary>
/// 括弧の色分け：<see cref="BracketColorScanner"/> の結果（行ごとの「桁:深さ」）で、括弧の文字だけ色を差し替える。
/// 本文の行配列が変わったときだけ全体を走り直す（40 万文字を超えるファイルでは塗らない＝ガイド線と同じ上限）。
/// </summary>
public partial class EditorCanvas
{
    private bool _rainbowBrackets;
    private BracketGuideSyntax? _rainbowSyntax;
    private string[]? _bracketColorLines;
    private string?[] _bracketColorTable = [];

    /// <summary>括弧の色分けの入切と、括弧を数えるときの言語の目印（コメント・文字列）。</summary>
    public void SetRainbowBrackets(bool show, BracketGuideSyntax? syntax)
    {
        if (show == _rainbowBrackets && Equals(syntax, _rainbowSyntax)) return;
        _rainbowBrackets = show;
        _rainbowSyntax = syntax;
        _bracketColorLines = null;
        InvalidateVisual();
    }

    /// <summary>色分けしているか（テスト用）。</summary>
    public bool IsRainbowBracketsEnabled => _rainbowBrackets;

    private string? BracketColorsForLine(int lineIndex, string lineText)
    {
        if (!_rainbowBrackets || Theme.BracketPairBrushes.Count == 0) return null;
        if (!ReferenceEquals(_bracketColorLines, _lines))
        {
            _bracketColorTable = BracketColorScanner.Build(_lines, _rainbowSyntax);
            _bracketColorLines = _lines;
        }
        // :s のプレビューなど、本文と違う文字を描く行には付けない
        if (lineIndex < 0 || lineIndex >= _lines.Length || !ReferenceEquals(_lines[lineIndex], lineText)) return null;
        return lineIndex < _bracketColorTable.Length ? _bracketColorTable[lineIndex] : null;
    }

    private void ApplyBracketColors(FormattedText ft, string lineText, string? brackets)
    {
        if (brackets is null) return;
        var brushes = Theme.BracketPairBrushes;
        foreach (var (col, depth) in BracketColorScanner.Decode(brackets))
            if (col >= 0 && col < lineText.Length)
                ft.SetForegroundBrush(brushes[depth % brushes.Count], col, 1);
    }
}
