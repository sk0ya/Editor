namespace Editor.Core.Syntax.Languages;

public class RustSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Rust";
    public string[] Extensions => [".rs"];
    public string? LineCommentPrefix => "//";

    private static readonly HashSet<string> Keywords =
    [
        "as", "async", "await", "break", "const", "continue", "crate", "dyn",
        "else", "enum", "extern", "false", "fn", "for", "if", "impl", "in",
        "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return",
        "self", "Self", "static", "struct", "super", "trait", "true", "type",
        "unsafe", "use", "where", "while",
    ];

    private static readonly HashSet<string> Types =
    [
        "u8", "u16", "u32", "u64", "u128", "usize",
        "i8", "i16", "i32", "i64", "i128", "isize",
        "f32", "f64", "bool", "char", "str",
        "String", "Vec", "Option", "Result", "Box", "Rc", "Arc",
        "HashMap", "HashSet", "BTreeMap", "BTreeSet",
        "Some", "None", "Ok", "Err",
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
                Attribute(ref s) || RawString(ref s) || s.Quoted("\"") || LifetimeOrChar(ref s))
                continue;

            // 0x・0b・0o の後ろは小数点を含まない（0x1f.count_ones()）
            bool radix = s.Cur == '0' && s.Peek() is 'x' or 'X' or 'b' or 'B' or 'o' or 'O';
            if (s.Number(leadingDot: false, radix ? LineScanner.IsWordPart : null)) continue;

            if (s.Word(out int start))
            {
                if (s.More && s.Cur == '!')   // Macro call: name!
                {
                    s.Pos++;
                    s.Emit(start, TokenKind.Attribute);
                }
                else
                {
                    s.Emit(start, LineScanner.Classify(s.TextFrom(start), Keywords, Types));
                }
                continue;
            }
            s.Pos++;
        }
        state = new LineState(block);
    }

    /// <summary><c>#[...]</c> / <c>#![...]</c></summary>
    private static bool Attribute(ref LineScanner s)
    {
        if (s.Cur != '#') return false;
        int open = s.Line.IndexOf('[', s.Pos);
        int close = open >= 0 ? s.Line.IndexOf(']', open) : -1;
        if (close < 0) return false;
        int start = s.Pos;
        s.Pos = close + 1;
        s.Emit(start, TokenKind.Attribute);
        return true;
    }

    /// <summary><c>r"..."</c> / <c>r#"..."#</c></summary>
    private static bool RawString(ref LineScanner s)
    {
        if (s.Cur != 'r') return false;
        int hashes = 0;
        while (s.Peek(1 + hashes) == '#') hashes++;
        if (s.Peek(1 + hashes) != '"') return false;
        s.Through("\"" + new string('#', hashes), s.Pos + hashes + 2, TokenKind.String);
        return true;
    }

    /// <summary>ライフタイム <c>'a</c> か、文字 <c>'a'</c>・<c>'\n'</c>。</summary>
    private static bool LifetimeOrChar(ref LineScanner s)
    {
        if (s.Cur != '\'') return false;
        if (!char.IsLetter(s.Peek()) && s.Peek() != '_') return s.Quoted("'");
        int start = s.Pos++;
        s.While(LineScanner.IsWordPart);
        bool isChar = s.More && s.Cur == '\'';
        if (isChar) s.Pos++;
        s.Emit(start, isChar ? TokenKind.String : TokenKind.Attribute);
        return true;
    }
}
