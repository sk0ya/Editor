namespace Editor.Core.Syntax.Languages;

public class PowerShellSyntax : ILineStateSyntaxLanguage
{
    public string Name => "PowerShell";
    public string[] Extensions => [".ps1", ".psm1", ".psd1"];
    public string? LineCommentPrefix => "#";

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "else", "elseif", "switch", "foreach", "for", "while", "do",
        "until", "break", "continue", "return", "function", "filter", "class",
        "enum", "try", "catch", "finally", "throw", "trap", "begin", "process",
        "end", "param", "exit", "in", "not", "and", "or", "using", "module",
    };

    // Comparison / type operators: -eq -ne -like -match etc.
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "ne", "lt", "gt", "le", "ge",
        "like", "notlike", "match", "notmatch",
        "contains", "notcontains", "in", "notin",
        "is", "isnot", "as", "not", "and", "or", "xor",
        "band", "bnot", "bor", "bxor", "shl", "shr",
        "replace", "split", "join", "f",
    };

    private readonly record struct LineState(bool InBlockComment, bool InHereDouble, bool InHereSingle);

    public object InitialState { get; } = new LineState(false, false, false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (block, hereDouble, hereSingle) = state;
        if (hereDouble || hereSingle)
        {
            if (s.More) s.Rest(TokenKind.String);
            if (s.Line.TrimStart() == (hereDouble ? "\"@" : "'@")) state = default;
            return;
        }

        while (s.More)
        {
            if (s.Continue("#>", TokenKind.Comment, ref block) || s.Open("<#", "#>", TokenKind.Comment, ref block) ||
                s.LineComment("#"))
                continue;

            int start = s.Pos;
            if (s.At("@\"") || s.At("@'"))   // Here-string start（この行の残りは中身ではない）
            {
                s.Add(start, 2, TokenKind.String);
                if (s.Peek() == '"') hereDouble = true; else hereSingle = true;
                break;
            }

            if (s.Quoted("\"", escape: '`') || s.QuotedDoubling("'")) continue;

            if (s.Cur == '$')   // $name ${name} $_ $true $false $null
            {
                s.Pos++;
                if (s.More && s.Cur == '{')
                {
                    int end = s.Line.IndexOf('}', s.Pos);
                    s.Pos = end >= 0 ? end + 1 : s.Line.Length;
                }
                else s.While(LineScanner.IsWordPart);
                s.Emit(start, s.TextFrom(start) is "$true" or "$false" or "$null" ? TokenKind.Keyword : TokenKind.Attribute);
                continue;
            }

            if (s.Cur == '[')   // [int] [System.IO.File]
            {
                s.Through("]", s.Pos, TokenKind.Type);
                continue;
            }

            if (s.Cur == '-' && char.IsLetter(s.Peek()))   // -eq -ne -like -match -not
            {
                s.Pos++;
                s.While(char.IsLetter);
                s.Emit(start, Operators.Contains(s.TextFrom(start + 1)) ? TokenKind.Keyword : TokenKind.Operator);
                continue;
            }

            if (s.Number() || s.KeywordOrIdentifier(Keywords, part: LineScanner.IsDashedWordPart)) continue;
            s.Pos++;
        }
        state = new LineState(block, hereDouble, hereSingle);
    }
}
