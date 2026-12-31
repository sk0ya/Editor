namespace Editor.Core.Syntax.Languages;

public class XmlSyntax : ILineStateSyntaxLanguage
{
    public string Name => "XML";
    public string[] Extensions => [".xml", ".xaml", ".html", ".htm", ".svg", ".csproj", ".sln"];
    public string? LineCommentPrefix => null; // XML uses <!-- --> block comments
    public string? BlockCommentPrefix => "<!--";
    public string? BlockCommentSuffix => "-->";

    private readonly record struct LineState(bool InComment);

    public object InitialState { get; } = new LineState(false);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        bool comment = state.InComment;
        while (s.More)
        {
            if (s.Continue("-->", TokenKind.Comment, ref comment) || s.Open("<!--", "-->", TokenKind.Comment, ref comment))
                continue;

            if (s.Cur == '<')
            {
                s.Pos++;
                if (s.More && s.Cur == '/') s.Pos++;
                int name = s.Pos;
                s.While(c => c is not ('>' or ' ' or '/'));
                if (s.Pos > name) s.Emit(name, TokenKind.Keyword);

                while (s.More && s.Cur != '>')   // Attributes inside tag
                {
                    int start = s.Pos;
                    if (char.IsLetter(s.Cur) || s.Cur == '_')
                    {
                        s.While(c => c is not ('=' or '>' or ' '));
                        s.Emit(start, TokenKind.Attribute);
                    }
                    else if (!s.Quoted("\"'", escape: null)) s.Pos++;
                }
            }
            s.Pos++;
        }
        state = new LineState(comment);
    }
}
