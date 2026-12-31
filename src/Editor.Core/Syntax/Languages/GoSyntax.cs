namespace Editor.Core.Syntax.Languages;

public class GoSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Go";
    public string[] Extensions => [".go"];
    public string? LineCommentPrefix => "//";

    private static readonly HashSet<string> Keywords =
    [
        "break", "case", "chan", "const", "continue", "default", "defer",
        "else", "fallthrough", "for", "func", "go", "goto", "if", "import",
        "interface", "map", "package", "range", "return", "select", "struct",
        "switch", "type", "var",
    ];

    private static readonly HashSet<string> Types =
    [
        "bool", "byte", "complex64", "complex128", "error",
        "float32", "float64",
        "int", "int8", "int16", "int32", "int64",
        "uint", "uint8", "uint16", "uint32", "uint64", "uintptr",
        "rune", "string",
        "true", "false", "nil", "iota",
        "append", "cap", "close", "copy", "delete", "len", "make",
        "new", "panic", "print", "println", "recover",
    ];

    private readonly record struct LineState(bool InBlockComment, bool InRawString);

    public object InitialState { get; } = new LineState(false, false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (block, raw) = state;
        while (s.More)
        {
            if (s.Continue("*/", TokenKind.Comment, ref block) || s.Continue("`", TokenKind.String, ref raw) ||
                s.LineComment("//") || s.Open("/*", "*/", TokenKind.Comment, ref block) ||
                s.Open("`", "`", TokenKind.String, ref raw) || s.Quoted("\"'") ||
                s.Number() || s.KeywordOrIdentifier(Keywords, Types))
                continue;
            s.Pos++;
        }
        state = new LineState(block, raw);
    }
}
