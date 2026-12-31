namespace Editor.Core.Syntax.Languages;

public class PythonSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Python";
    public string[] Extensions => [".py", ".pyw"];
    public string? LineCommentPrefix => "#";

    private static readonly HashSet<string> Keywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await",
        "break", "class", "continue", "def", "del", "elif", "else", "except",
        "finally", "for", "from", "global", "if", "import", "in", "is",
        "lambda", "nonlocal", "not", "or", "pass", "raise", "return",
        "try", "while", "with", "yield",
        "print", "range", "len", "type", "str", "int", "float", "list",
        "dict", "set", "tuple", "bool", "bytes", "super", "self"
    ];

    private readonly record struct LineState(bool InTripleDouble, bool InTripleSingle);

    public object InitialState { get; } = new LineState(false, false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (tripleDouble, tripleSingle) = state;
        while (s.More)
        {
            if (s.Continue("\"\"\"", TokenKind.String, ref tripleDouble) ||
                s.Continue("'''", TokenKind.String, ref tripleSingle) ||
                s.LineComment("#") ||
                s.Open("\"\"\"", "\"\"\"", TokenKind.String, ref tripleDouble) ||
                s.Open("'''", "'''", TokenKind.String, ref tripleSingle) ||
                s.Quoted("\"'") || s.Number(leadingDot: false) || s.KeywordOrName(Keywords) ||
                s.Prefixed('@', c => LineScanner.IsWordPart(c) || c == '.', TokenKind.Attribute))
                continue;
            s.Pos++;
        }
        state = new LineState(tripleDouble, tripleSingle);
    }
}
