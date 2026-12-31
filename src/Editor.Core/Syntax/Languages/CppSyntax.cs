namespace Editor.Core.Syntax.Languages;

public class CppSyntax : ILineStateSyntaxLanguage
{
    public string Name => "C/C++";
    public string[] Extensions => [".c", ".cpp", ".cc", ".cxx", ".h", ".hpp", ".hh"];
    public string? LineCommentPrefix => "//";

    private static readonly HashSet<string> Keywords =
    [
        // C keywords
        "auto", "break", "case", "char", "const", "continue", "default", "do",
        "double", "else", "enum", "extern", "float", "for", "goto", "if",
        "inline", "int", "long", "register", "restrict", "return", "short",
        "signed", "sizeof", "static", "struct", "switch", "typedef", "union",
        "unsigned", "void", "volatile", "while",
        // C++ keywords
        "alignas", "alignof", "and", "and_eq", "asm", "bitand", "bitor",
        "bool", "catch", "class", "compl", "concept", "consteval", "constexpr",
        "constinit", "co_await", "co_return", "co_yield", "decltype", "delete",
        "dynamic_cast", "explicit", "export", "false", "friend", "mutable",
        "namespace", "new", "noexcept", "not", "not_eq", "nullptr", "operator",
        "or", "or_eq", "override", "final", "private", "protected", "public",
        "reinterpret_cast", "requires", "static_assert", "static_cast",
        "template", "this", "thread_local", "throw", "true", "try", "typeid",
        "typename", "using", "virtual", "xor", "xor_eq",
    ];

    private static readonly HashSet<string> Types =
    [
        "int8_t", "int16_t", "int32_t", "int64_t",
        "uint8_t", "uint16_t", "uint32_t", "uint64_t",
        "size_t", "ptrdiff_t", "ssize_t", "off_t",
        "string", "wstring", "vector", "map", "set", "unordered_map",
        "unordered_set", "list", "deque", "queue", "stack", "pair",
        "shared_ptr", "unique_ptr", "weak_ptr", "optional", "variant",
        "nullptr_t", "max_align_t",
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
                Preprocessor(ref s) || s.Quoted("\"'") || s.Number() || s.KeywordOrIdentifier(Keywords, Types))
                continue;
            s.Pos++;
        }
        state = new LineState(block);
    }

    /// <summary><c>#include</c>・<c>#define</c>・<c>#ifdef</c> など。残りの行は include 先だけ色を付ける。</summary>
    private static bool Preprocessor(ref LineScanner s)
    {
        if (s.Pos != 0 || !s.Line.TrimStart().StartsWith('#')) return false;

        int hash = s.Line.IndexOf('#');
        s.Pos = hash + 1;
        s.While(char.IsLetter);
        s.Emit(hash, TokenKind.Preprocessor);
        AddTarget(ref s, '<', '>');
        AddTarget(ref s, '"', '"');
        s.Pos = s.Line.Length;
        return true;

        static void AddTarget(ref LineScanner s, char open, char close)
        {
            int start = s.Line.IndexOf(open, s.Pos);
            int end = start >= 0 ? s.Line.IndexOf(close, start + 1) : -1;
            if (end >= 0) s.Add(start, end + 1 - start, TokenKind.String);
        }
    }
}
