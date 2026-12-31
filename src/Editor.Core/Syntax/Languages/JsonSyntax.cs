namespace Editor.Core.Syntax.Languages;

public class JsonSyntax : ILineStateSyntaxLanguage
{
    public string Name => "JSON";
    public string[] Extensions => [".json"];
    public string? LineCommentPrefix => null; // JSON has no comments

    private readonly record struct LineState;

    public object InitialState { get; } = new LineState();

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        while (s.More)
        {
            if (s.SkipQuoted("\"", '\\', out int start))
            {
                int length = s.Pos - start;
                s.While(c => c == ' ');
                s.Add(start, length, s.More && s.Cur == ':' ? TokenKind.Identifier : TokenKind.String);
                continue;
            }

            if (char.IsDigit(s.Cur) || (s.Cur == '-' && char.IsDigit(s.Peek())))
            {
                s.While(c => char.IsDigit(c) || c is '.' or 'e' or 'E' or '+' or '-');
                s.Emit(start, TokenKind.Number);
                continue;
            }

            if (char.IsLetter(s.Cur))   // true / false / null
            {
                s.While(char.IsLetter);
                s.Emit(start, TokenKind.Keyword);
                continue;
            }
            s.Pos++;
        }
    }
}
