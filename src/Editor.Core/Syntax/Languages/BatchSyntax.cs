namespace Editor.Core.Syntax.Languages;

public class BatchSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Batch";
    public string[] Extensions => [".bat", ".cmd"];
    public string? LineCommentPrefix => "REM";

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "set", "if", "else", "for", "goto", "call", "exit", "pause",
        "start", "cd", "dir", "md", "mkdir", "rd", "rmdir", "copy", "move",
        "del", "ren", "rename", "type", "cls", "color", "title", "prompt",
        "pushd", "popd", "shift", "setlocal", "endlocal", "defined", "not",
        "exist", "equ", "neq", "lss", "leq", "gtr", "geq", "do", "in",
        "errorlevel",
    };

    private readonly record struct LineState;

    public object InitialState { get; } = new LineState();

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        if (s.More && s.Cur == '@')
        {
            s.Add(0, 1, TokenKind.Operator);
            s.Pos++;
        }
        s.While(c => c == ' ');
        if (!s.More) return;

        if (s.Cur == ':')   // :: comment / :label
        {
            s.Rest(s.Peek() == ':' ? TokenKind.Comment : TokenKind.Type);
            return;
        }

        while (s.More)
        {
            int start = s.Pos;
            if (s.Cur == '%')   // %variable% / %1
            {
                s.Pos++;
                if (s.More && char.IsDigit(s.Cur))
                {
                    s.Pos++;
                    s.Emit(start, TokenKind.Attribute);
                }
                else
                {
                    s.Pos = start;
                    s.Through("%", start + 1, TokenKind.Attribute);
                }
                continue;
            }

            if (s.Cur == '!' && s.Line.IndexOf('!', start + 1) >= 0)   // !variable!（遅延展開）
            {
                s.Through("!", start + 1, TokenKind.Attribute);
                continue;
            }

            if (s.Quoted("\"", escape: null) || s.Number(leadingDot: false, c => char.IsDigit(c) || c is '.' or 'x'))
                continue;

            if (s.Word(out start))
            {
                if (s.TextFrom(start).Equals("rem", StringComparison.OrdinalIgnoreCase))
                {
                    s.Pos = start;
                    s.Rest(TokenKind.Comment);
                }
                else s.Emit(start, LineScanner.Classify(s.TextFrom(start), Keywords));
                continue;
            }
            s.Pos++;
        }
    }
}
