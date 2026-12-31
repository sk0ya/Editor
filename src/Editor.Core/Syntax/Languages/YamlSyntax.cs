namespace Editor.Core.Syntax.Languages;

public class YamlSyntax : ILineStateSyntaxLanguage
{
    public string Name => "YAML";
    public string[] Extensions => [".yml", ".yaml"];
    public string? LineCommentPrefix => "#";

    private static readonly HashSet<string> BoolNull = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "yes", "no", "on", "off", "null", "~",
    };

    private readonly record struct LineState;

    public object InitialState { get; } = new LineState();

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        s.While(c => c == ' ');
        if (!s.More) return;

        if (s.At("---") || s.At("..."))   // Document markers
        {
            s.Rest(TokenKind.Operator);
            return;
        }

        if (s.Cur == '-' && (s.Pos + 1 >= s.Line.Length || s.Peek() == ' '))   // List item marker
        {
            s.Add(s.Pos++, 1, TokenKind.Type);
            s.While(c => c == ' ');
        }

        while (s.More)
        {
            if (s.LineComment("#") ||
                s.Prefixed('&', NotSpace, TokenKind.Attribute) ||   // Anchor
                s.Prefixed('*', NotSpace, TokenKind.Attribute) ||   // Alias
                s.Prefixed('!', NotSpace, TokenKind.Attribute))     // Tag: !!type / !tag
                continue;

            bool atEnd = s.Pos + 1 >= s.Line.Length;
            if (s.Cur is '|' or '>' && (atEnd || char.IsWhiteSpace(s.Peek())))   // Block scalar indicators
            {
                s.Add(s.Pos++, 1, TokenKind.Operator);
                continue;
            }

            if (s.SkipQuoted("\"", '\\', out int start) || s.SkipQuoted("'", null, out start))
            {
                int length = s.Pos - start;
                s.While(c => c == ' ');
                s.Add(start, length, AtKeyColon(ref s) ? TokenKind.Identifier : TokenKind.String);
                continue;
            }

            if (char.IsDigit(s.Cur) || (s.Cur is '-' or '+' && char.IsDigit(s.Peek())))
            {
                s.While(c => LineScanner.IsWordPart(c) || c is '.' or '-' or ':' or '+');
                s.Emit(start, TokenKind.Number);
                continue;
            }

            // Bare key or value: ':'（後ろが空白か行末ならキー）か '#' の手前まで
            if (char.IsLetter(s.Cur) || s.Cur == '_')
            {
                s.While(c => c is not (':' or '#'));
                var word = s.TextFrom(start).TrimEnd(' ');
                s.Add(start, word.Length, AtKeyColon(ref s) ? TokenKind.Identifier
                    : BoolNull.Contains(word.Trim()) ? TokenKind.Keyword : TokenKind.Text);
                continue;
            }
            s.Pos++;
        }
    }

    private static bool NotSpace(char c) => !char.IsWhiteSpace(c);

    private static bool AtKeyColon(ref LineScanner s) =>
        s.More && s.Cur == ':' && (s.Pos + 1 >= s.Line.Length || s.Peek() == ' ');
}
