namespace Editor.Core.Syntax.Languages;

public class CssSyntax : ILineStateSyntaxLanguage
{
    public string Name => "CSS";
    public string[] Extensions => [".css", ".scss", ".less"];
    public string? LineCommentPrefix => null; // CSS uses /* */ block comments
    public string? BlockCommentPrefix => "/*";
    public string? BlockCommentSuffix => "*/";

    private readonly record struct LineState(bool InBlockComment, int BraceDepth);

    public object InitialState { get; } = new LineState(false, 0);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (block, depth) = state;
        while (s.More)
        {
            if (s.Continue("*/", TokenKind.Comment, ref block) || s.Open("/*", "*/", TokenKind.Comment, ref block) ||
                s.LineComment("//") ||   // SCSS/LESS
                s.Prefixed('@', c => char.IsLetterOrDigit(c) || c == '-', TokenKind.Keyword) ||   // @media @import
                s.Prefixed('$', LineScanner.IsDashedWordPart, TokenKind.Attribute) ||             // SCSS variable
                s.Quoted("\"'"))
                continue;

            int start = s.Pos;
            if (s.Cur == '{') depth++;
            else if (s.Cur == '}') depth = Math.Max(0, depth - 1);
            else if (s.Cur == '#')   // #rrggbb（波括弧の中）か id セレクター
            {
                s.Pos++;
                s.While(LineScanner.IsDashedWordPart);
                var body = s.Line.AsSpan((start + 1)..s.Pos);
                bool isHex = depth > 0 && body.Length is 3 or 4 or 6 or 8 &&
                             !body.ContainsAnyExcept("0123456789abcdefABCDEF");
                s.Emit(start, isHex ? TokenKind.Number : TokenKind.Identifier);
                continue;
            }
            else if (char.IsDigit(s.Cur) || (s.Cur == '.' && char.IsDigit(s.Peek())))   // 10px 2.5em 100%
            {
                s.While(c => char.IsDigit(c) || c == '.');
                s.While(c => char.IsLetter(c) || c == '%');
                s.Emit(start, TokenKind.Number);
                continue;
            }
            else if (char.IsLetter(s.Cur) || s.Cur is '_' or '-')   // プロパティ（波括弧の中）かセレクター・値
            {
                s.While(LineScanner.IsDashedWordPart);
                int next = s.Pos;
                while (next < s.Line.Length && s.Line[next] == ' ') next++;
                bool property = depth > 0 && next < s.Line.Length && s.Line[next] == ':' &&
                                (next + 1 >= s.Line.Length || s.Line[next + 1] is ' ' or '\t');
                s.Emit(start, property ? TokenKind.Attribute : TokenKind.Identifier);
                continue;
            }
            else if (s.Cur == ':')   // :hover ::before
            {
                s.Pos += s.Peek() == ':' ? 2 : 1;
                s.While(c => char.IsLetterOrDigit(c) || c == '-');
                if (s.Pos > start + 1) s.Emit(start, TokenKind.Keyword);
                continue;
            }
            s.Pos++;
        }
        state = new LineState(block, depth);
    }
}
