namespace Editor.Controls;

/// <summary>補完・スニペット・検索が使う「語」（英数字・_・CJK 等の文字）の切り出し。</summary>
internal static class WordText
{
    public static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    /// <summary><paramref name="column"/> の直前まで続く語の始まり。語が無ければ <paramref name="column"/>。</summary>
    public static int StartBefore(string line, int column)
    {
        while (column > 0 && IsWordChar(line[column - 1])) column--;
        return column;
    }
}
