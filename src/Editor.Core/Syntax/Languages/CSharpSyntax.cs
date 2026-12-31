namespace Editor.Core.Syntax.Languages;

public class CSharpSyntax : ILineStateSyntaxLanguage
{
    public string Name => "C#";
    public string[] Extensions => [".cs"];
    public string? LineCommentPrefix => "//";

    private static readonly HashSet<string> Keywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
        "checked", "class", "const", "continue", "decimal", "default", "delegate",
        "do", "double", "else", "enum", "event", "explicit", "extern", "false",
        "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit",
        "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
        "new", "null", "object", "operator", "out", "override", "params", "private",
        "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
        "short", "sizeof", "stackalloc", "static", "string", "struct", "switch",
        "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "unsafe", "ushort", "using", "var", "virtual", "void", "volatile", "while",
        "async", "await", "record", "init", "with", "get", "set", "value", "yield",
        "when", "from", "select", "where", "orderby", "group", "join", "into",
        "let", "on", "equals", "by", "ascending", "descending", "dynamic",
        "nameof", "global", "nint", "nuint", "not", "and", "or", "required",
        "file", "scoped", "managed", "unmanaged"
    ];

    private readonly record struct LineState(bool InBlockComment);

    public object InitialState { get; } = new LineState(false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        bool block = state.InBlockComment;
        while (s.More)
        {
            if (s.Continue("*/", TokenKind.Comment, ref block) ||
                s.LineComment("//") || s.Open("/*", "*/", TokenKind.Comment, ref block) ||
                (s.Pos == 0 && s.Cur == '#' && s.Rest(TokenKind.Preprocessor)) ||
                s.QuotedDoubling("@\"") || s.Quoted("\"'") || s.Number() || s.KeywordOrName(Keywords))
                continue;
            s.Pos++;
        }
        state = new LineState(block);
    }
}
