using System.Text;

namespace Editor.Core.Editing;

/// <summary>
/// 括弧の色分け（VS Code の Bracket Pair Colorization・Rider の Rainbow Brackets）：<c>( ) [ ] { }</c> を入れ子の深さで塗り分ける。
/// 文字列とコメントの中は数えない（括弧のガイド線 <see cref="BracketGuideScanner"/> と同じ判定）。種類を問わず 1 本の積み重ねで
/// 深さを数え、閉じ括弧は対応する開き括弧と同じ深さ。対応の取れない閉じ括弧には色を付けない。
/// <para>結果は行ごとの「桁:深さ」の短い文字列。上の行の編集で深さが変わった行だけ値が変わるので、描く側は値の比較で
/// 作り置きの絵を使い回せる（参照で比べると、打鍵のたびに見えている全行を描き直すことになる）。</para>
/// </summary>
internal static class BracketColorScanner
{
    /// <summary>行ごとの色分け（その行に色を付ける括弧が無ければ null）。大きすぎるファイルでは全部 null。</summary>
    public static string?[] Build(string[] lines, BracketGuideSyntax? syntax = null)
    {
        var result = new string?[lines.Length];
        if (lines.Length == 0 || BracketGuideScanner.ExceedsCharacterLimit(lines)) return result;
        syntax ??= BracketGuideSyntax.CFamily;
        char lineCommentHead = syntax.LineComment is { Length: > 0 } lc ? lc[0] : '\0';
        char blockCommentHead = syntax.BlockCommentStart is { Length: > 0 } bc && syntax.BlockCommentEnd is { Length: > 0 } ? bc[0] : '\0';

        var stack = new List<char>();   // 開き括弧に対応する閉じ括弧
        bool inBlockComment = false;
        var sb = new StringBuilder();
        for (int l = 0; l < lines.Length; l++)
        {
            string line = lines[l];
            sb.Clear();
            int i = 0;
            while (i < line.Length)
            {
                if (inBlockComment)
                {
                    int end = syntax.BlockCommentEnd is { Length: > 0 } be ? line.IndexOf(be, i, StringComparison.Ordinal) : -1;
                    if (end < 0) break;
                    i = end + syntax.BlockCommentEnd!.Length;
                    inBlockComment = false;
                    continue;
                }
                char c = line[i];
                if (c == lineCommentHead && BracketGuideScanner.Matches(line, i, syntax.LineComment)) break;
                if (c == blockCommentHead && BracketGuideScanner.Matches(line, i, syntax.BlockCommentStart))
                {
                    i += syntax.BlockCommentStart!.Length;
                    inBlockComment = true;
                    continue;
                }
                if ((c == '"' && syntax.DoubleQuote) || (c == '\'' && syntax.SingleQuote))
                {
                    i = BracketGuideScanner.SkipQuoted(line, i, c);
                    continue;
                }
                char close = c switch { '{' => '}', '(' => ')', '[' => ']', _ => '\0' };
                if (close != '\0')
                {
                    Append(sb, i, stack.Count);
                    if (stack.Count < BracketGuideScanner.MaxDepth) stack.Add(close);
                }
                else if (c is '}' or ')' or ']')
                {
                    int match = stack.LastIndexOf(c);
                    if (match >= 0)
                    {
                        // 対応しない内側の括弧（書きかけ）は捨てる——ガイド線と同じ
                        Append(sb, i, match);
                        stack.RemoveRange(match, stack.Count - match);
                    }
                }
                i++;
            }
            result[l] = sb.Length == 0 ? null : sb.ToString();
        }
        return result;
    }

    /// <summary><see cref="Build"/> の 1 行ぶんを読み戻す。</summary>
    public static IEnumerable<(int Column, int Depth)> Decode(string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) yield break;
        foreach (var part in encoded.Split(','))
        {
            int colon = part.IndexOf(':');
            if (colon > 0 && int.TryParse(part.AsSpan(0, colon), out var col) && int.TryParse(part.AsSpan(colon + 1), out var depth))
                yield return (col, depth);
        }
    }

    private static void Append(StringBuilder sb, int column, int depth)
    {
        if (sb.Length > 0) sb.Append(',');
        sb.Append(column).Append(':').Append(depth);
    }
}
