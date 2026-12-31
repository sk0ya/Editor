namespace Editor.Core.Syntax.Languages;

public class ShellSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Shell";
    public string[] Extensions => [".sh", ".bash", ".zsh", ".fish"];
    public string? LineCommentPrefix => "#";

    private static readonly HashSet<string> Keywords =
    [
        "if", "then", "else", "elif", "fi", "for", "while", "until",
        "do", "done", "case", "esac", "in", "select", "function",
        "return", "exit", "break", "continue", "shift",
        "export", "local", "readonly", "declare", "typeset", "unset",
        "source", "alias", "unalias", "set", "shopt",
        "echo", "printf", "read", "test", "true", "false",
    ];

    private readonly record struct LineState(bool InHereDoc, string HereDocEnd);

    public object InitialState { get; } = new LineState(false, "");

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        if (state.InHereDoc)
        {
            bool end = s.Line.Trim() == state.HereDocEnd;
            if (end || s.More) s.Rest(end ? TokenKind.Keyword : TokenKind.String);
            if (end) state = state with { InHereDoc = false };
            return;
        }

        while (s.More)
        {
            if ((s.Pos == 0 && s.At("#!") && s.Rest(TokenKind.Preprocessor)) || s.LineComment("#"))
                continue;

            int start = s.Pos;
            if (s.At("<<"))   // <<EOF / <<'EOF' / <<-EOF
            {
                s.Pos += 2;
                if (s.More && s.Cur == '-') s.Pos++;
                s.While(c => c == ' ');
                char quote = s.More && s.Cur is '\'' or '"' ? s.Line[s.Pos++] : '\0';
                int delimiter = s.Pos;
                while (s.More && (quote != '\0' ? s.Cur != quote : !char.IsWhiteSpace(s.Cur))) s.Pos++;
                var name = s.TextFrom(delimiter);
                if (quote != '\0' && s.More) s.Pos++;
                state = new LineState(name.Length > 0, name);
                s.Emit(start, TokenKind.String);
                continue;
            }

            if (s.Quoted("\"") || s.Quoted("'", escape: null)) continue;

            if (s.Cur == '$')   // $var ${var} $(...) $1 $@
            {
                s.Pos++;
                if (s.More && s.Cur == '{')
                {
                    int end = s.Line.IndexOf('}', s.Pos);
                    s.Pos = end >= 0 ? end + 1 : s.Line.Length;
                }
                else if (s.More && s.Cur == '(')
                {
                    int depth = 0;
                    do
                    {
                        if (s.Cur == '(') depth++;
                        else if (s.Cur == ')') depth--;
                        s.Pos++;
                    } while (s.More && depth > 0);
                }
                else s.While(LineScanner.IsWordPart);
                s.Emit(start, TokenKind.Attribute);
                continue;
            }

            if (s.KeywordOrIdentifier(Keywords, part: LineScanner.IsDashedWordPart) ||
                s.Number(leadingDot: false, c => char.IsDigit(c) || c == '.'))
                continue;
            s.Pos++;
        }
    }
}
