namespace Editor.Core.Syntax.Languages;

public class TomlSyntax : ILineStateSyntaxLanguage
{
    public string Name => "TOML";
    public string[] Extensions => [".toml"];
    public string? LineCommentPrefix => "#";

    private readonly record struct LineState(bool InMultiLineDouble, bool InMultiLineSingle);

    public object InitialState { get; } = new LineState(false, false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (multiDouble, multiSingle) = state;
        if (s.Continue("\"\"\"", TokenKind.String, ref multiDouble) ||
            s.Continue("'''", TokenKind.String, ref multiSingle))
            state = new LineState(multiDouble, multiSingle);

        s.While(char.IsWhiteSpace);

        // Section header: [table] or [[array]]（後ろのコメントは下で拾う）
        if (s.More && s.Cur == '[')
        {
            string close = s.Peek() == '[' ? "]]" : "]";
            s.Through(close, s.Pos + close.Length, TokenKind.Keyword);
        }

        while (s.More)
        {
            if (s.LineComment("#") ||
                s.Open("\"\"\"", "\"\"\"", TokenKind.String, ref multiDouble) ||
                s.Open("'''", "'''", TokenKind.String, ref multiSingle) ||
                s.Quoted("\"") || s.Quoted("'", escape: null))
                continue;

            int start = s.Pos;
            // Number (including dates: 2023-01-01, times: 12:00:00)
            if (char.IsDigit(s.Cur) || (s.Cur is '-' or '+' && char.IsDigit(s.Peek())))
            {
                s.While(c => char.IsDigit(c) ||
                    c is '.' or '_' or '-' or ':' or 'T' or 'Z' or 'e' or 'E' or '+' or 'x' or 'o' or 'b');
                s.Emit(start, TokenKind.Number);
                continue;
            }

            if (s.Word(out start, LineScanner.IsDashedWordPart))
            {
                bool isKey = s.Line.AsSpan(s.Pos).TrimStart(' ').StartsWith("=");
                s.Emit(start, s.TextFrom(start) is "true" or "false" or "nan" or "inf" ? TokenKind.Keyword
                    : isKey ? TokenKind.Identifier : TokenKind.Text);
                continue;
            }
            s.Pos++;
        }
        state = new LineState(multiDouble, multiSingle);
    }
}
