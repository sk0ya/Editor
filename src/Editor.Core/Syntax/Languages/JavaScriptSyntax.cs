namespace Editor.Core.Syntax.Languages;

public class JavaScriptSyntax : ILineStateSyntaxLanguage
{
    public virtual string Name => "JavaScript";
    public virtual string[] Extensions => [".js", ".jsx"];
    public virtual string? LineCommentPrefix => "//";

    protected virtual IReadOnlySet<string> Keywords => JavaScriptKeywords;

    private protected static readonly HashSet<string> JavaScriptKeywords = new()
    {
        "var", "let", "const", "function", "return", "if", "else", "for",
        "while", "do", "break", "continue", "switch", "case", "default",
        "throw", "try", "catch", "finally", "new", "delete", "typeof",
        "instanceof", "in", "of", "class", "extends", "super", "this",
        "import", "export", "from", "async", "await", "yield",
        "null", "undefined", "true", "false", "void", "static", "get", "set",
        "debugger",
    };

    private readonly record struct LineState(bool InBlockComment, bool InTemplateLiteral);

    public object InitialState { get; } = new LineState(false, false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private void Scan(ref LineScanner s, ref LineState state)
    {
        var (block, template) = state;
        while (s.More)
        {
            if (s.Continue("*/", TokenKind.Comment, ref block) || s.Continue("`", TokenKind.String, ref template) ||
                s.LineComment("//") || s.Open("/*", "*/", TokenKind.Comment, ref block) ||
                s.Prefixed('@', LineScanner.IsWordPart, TokenKind.Attribute))
                continue;

            // Template literal (may span lines)
            if (s.Cur == '`')
            {
                int start = s.Pos++;
                while (s.More && s.Cur != '`') s.Pos += s.Cur == '\\' ? 2 : 1;
                if (s.More) s.Pos++;
                else template = true;
                s.Emit(start, TokenKind.String);
                continue;
            }

            if (s.Quoted("\"'") || s.Number()) continue;

            if (char.IsLetter(s.Cur) || s.Cur is '_' or '$')
            {
                int start = s.Pos;
                s.While(c => LineScanner.IsWordPart(c) || c == '$');
                s.Emit(start, Keywords.Contains(s.TextFrom(start)) ? TokenKind.Keyword
                    : SyntaxHeuristics.ClassifyIdentifier(s.Line, start, s.Pos));
                continue;
            }
            s.Pos++;
        }
        state = new LineState(block, template);
    }
}
