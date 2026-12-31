namespace Editor.Core.Folds.Languages;

/// <summary>
/// { } ブレース対応言語のフォールド検出。
/// C#、JS/TS、Rust、Go、Java、C/C++ など共通ロジック。
/// C# のみ #region / #endregion も検出する。
/// </summary>
internal class BraceFoldLanguage : IFoldLanguage
{
    public string[] Extensions =>
    [
        ".cs", ".js", ".ts", ".jsx", ".tsx",
        ".rs", ".go", ".java",
        ".c", ".cpp", ".h", ".hpp",
        ".css", ".scss", ".less",
        ".swift", ".kt", ".kts",
    ];

    public IReadOnlyList<(int StartLine, int EndLine)> Detect(string[] lines)
    {
        var result = new List<(int, int)>();
        AddPairFolds(lines, result, "{", "}", singleQuotes: true);
        AddRegionFolds(lines, result);   // #region は C# のみ有効だが他言語で誤検出しても無害
        return result;
    }

    /// <summary>対の括弧（<paramref name="opens"/> と <paramref name="closes"/> の同じ位置どうし）が複数行に渡る範囲を集める。
    /// 文字列と // ・ /* */ の中は飛ばす。</summary>
    internal static void AddPairFolds(string[] lines, List<(int, int)> result, string opens, string closes, bool singleQuotes)
    {
        var stack = new Stack<(char Open, int Line)>();
        bool inBlockComment = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            char quote = '\0';

            for (int j = 0; j < line.Length; j++)
            {
                char c = line[j];
                char next = j + 1 < line.Length ? line[j + 1] : '\0';

                if (inBlockComment)
                {
                    if (c == '*' && next == '/') { inBlockComment = false; j++; }
                    continue;
                }
                if (quote != '\0')
                {
                    if (c == '\\') j++;
                    else if (c == quote) quote = '\0';
                    continue;
                }

                if (c == '/' && next == '/') break;
                if (c == '/' && next == '*') { inBlockComment = true; j++; continue; }
                if (c == '"' || (singleQuotes && c == '\'')) { quote = c; continue; }

                if (opens.Contains(c)) stack.Push((c, i));
                else if (closes.IndexOf(c) is >= 0 and var pair && stack.Count > 0 && stack.Peek().Open == opens[pair])
                {
                    int start = stack.Pop().Line;
                    if (i > start) result.Add((start, i));
                }
            }
        }
    }

    internal static void AddRegionFolds(string[] lines, List<(int, int)> result)
    {
        var stack = new Stack<int>();
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("#region", StringComparison.OrdinalIgnoreCase))
                stack.Push(i);
            else if (trimmed.StartsWith("#endregion", StringComparison.OrdinalIgnoreCase) && stack.Count > 0)
            {
                int start = stack.Pop();
                if (i > start) result.Add((start, i));
            }
        }
    }
}
