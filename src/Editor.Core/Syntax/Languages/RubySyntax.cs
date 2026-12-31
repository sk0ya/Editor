namespace Editor.Core.Syntax.Languages;

public class RubySyntax : ILineStateSyntaxLanguage
{
    public string Name => "Ruby";
    public string[] Extensions => [".rb"];
    public string? LineCommentPrefix => "#";
    public string? BlockCommentPrefix => "=begin";
    public string? BlockCommentSuffix => "=end";

    private static readonly HashSet<string> Keywords =
    [
        "__ENCODING__", "__LINE__", "__FILE__", "BEGIN", "END", "alias", "and",
        "begin", "break", "case", "class", "def", "defined?", "do", "else",
        "elsif", "end", "ensure", "false", "for", "if", "in", "module", "next",
        "nil", "not", "or", "redo", "rescue", "retry", "return", "self", "super",
        "then", "true", "undef", "unless", "until", "when", "while", "yield",
        "require", "require_relative", "attr_accessor", "attr_reader", "attr_writer",
        "puts", "print", "raise", "new", "lambda", "proc",
    ];

    private readonly record struct LineState(bool InBlockComment);

    public object InitialState { get; } = new LineState(false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        bool begins = s.Line.TrimEnd() == "=begin";
        if (state.InBlockComment || begins)
        {
            s.Rest(TokenKind.Comment);
            state = new LineState(begins || s.Line.TrimEnd() != "=end");
            return;
        }

        while (s.More)
        {
            if (s.LineComment("#") || s.Quoted("\"'`")) continue;

            int start = s.Pos;
            // %w[...] / %i[...] literal arrays (kept as a single string-colored token)
            if (s.Cur == '%' && s.Peek() is 'w' or 'i' or 'W' or 'I' && s.Peek(2) is '[' or '(' or '{' or '<')
            {
                s.Through(s.Peek(2) switch { '[' => "]", '(' => ")", '{' => "}", _ => ">" }, start + 3, TokenKind.String);
                continue;
            }

            // Symbol :name — not a "::" or "? :" context
            if (s.Cur == ':' && (char.IsLetter(s.Peek()) || s.Peek() == '_') && (start == 0 || s.Line[start - 1] != ':'))
            {
                s.Pos++;
                s.While(LineScanner.IsWordPart);
                if (s.More && s.Cur is '?' or '!' or '=') s.Pos++;
                s.Emit(start, TokenKind.String);
                continue;
            }

            if (s.Cur is '@' or '$')   // @foo / @@foo / $foo
            {
                s.Pos += s.Peek() == '@' ? 2 : 1;
                s.While(LineScanner.IsWordPart);
                s.Emit(start, TokenKind.Identifier);
                continue;
            }

            if (s.Number(leadingDot: false)) continue;

            if (s.Word(out start))
            {
                if (s.More && s.Cur is '?' or '!') s.Pos++;
                var word = s.TextFrom(start);
                s.Emit(start, Keywords.Contains(word) ? TokenKind.Keyword
                    : char.IsUpper(word[0]) ? TokenKind.Type
                    : SyntaxHeuristics.ClassifyIdentifier(s.Line, start, s.Pos));
                continue;
            }
            s.Pos++;
        }
    }
}
