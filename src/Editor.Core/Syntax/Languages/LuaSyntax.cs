namespace Editor.Core.Syntax.Languages;

public class LuaSyntax : ILineStateSyntaxLanguage
{
    public string Name => "Lua";
    public string[] Extensions => [".lua"];
    public string? LineCommentPrefix => "--";
    public string? BlockCommentPrefix => "--[[";
    public string? BlockCommentSuffix => "]]";

    private static readonly HashSet<string> Keywords =
    [
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function",
        "goto", "if", "in", "local", "nil", "not", "or", "repeat", "return",
        "then", "true", "until", "while",
    ];

    private static readonly HashSet<string> Builtins =
    [
        "string", "table", "math", "io", "os", "coroutine", "pairs", "ipairs",
        "print", "require", "pcall", "xpcall", "type", "tostring", "tonumber",
        "setmetatable", "getmetatable", "rawget", "rawset", "rawequal", "select",
        "unpack", "assert", "error", "self",
    ];

    private readonly record struct LineState(int LongStringLevel, int LongCommentLevel);

    public object InitialState { get; } = new LineState(-1, -1);

    public LineTokens[] Tokenize(string[] lines) => LineStateTokenizer.TokenizeAll(this, lines);

    public SyntaxToken[] TokenizeLine(string line, ref object state) => LineScanner.Run<LineState>(line, ref state, Scan);

    private static void Scan(ref LineScanner s, ref LineState state)
    {
        var (stringLevel, commentLevel) = state;
        if (s.More && commentLevel >= 0)
            LongBracket(ref s, 0, TokenKind.Comment, ref commentLevel);
        if (s.More && stringLevel >= 0)
            LongBracket(ref s, 0, TokenKind.String, ref stringLevel);

        while (s.More)
        {
            // Line comment or long comment --[[ ... ]]
            if (s.At("--"))
            {
                commentLevel = OpenLevel(s.Line, s.Pos + 2);
                if (commentLevel >= 0) LongBracket(ref s, 4 + commentLevel, TokenKind.Comment, ref commentLevel);
                else s.Rest(TokenKind.Comment);
                continue;
            }

            // Long string [[ ... ]] / [=[ ... ]=]
            if (OpenLevel(s.Line, s.Pos) is >= 0 and var level)
            {
                stringLevel = level;
                LongBracket(ref s, 2 + level, TokenKind.String, ref stringLevel);
                continue;
            }

            if (s.Quoted("\"'") || s.Number() || s.KeywordOrName(Keywords, Builtins)) continue;
            s.Pos++;
        }
        state = new LineState(stringLevel, commentLevel);
    }

    /// <summary>長い括弧の中身を <c>]=*]</c> か行末まで読む。閉じたら <paramref name="level"/> は -1。</summary>
    private static void LongBracket(ref LineScanner s, int openLength, TokenKind kind, ref int level)
    {
        if (s.Through("]" + new string('=', level) + "]", s.Pos + openLength, kind)) level = -1;
    }

    /// <summary><paramref name="pos"/> から <c>[=*[</c> が始まるならその <c>=</c> の数、違えば -1。</summary>
    private static int OpenLevel(string line, int pos)
    {
        if (pos >= line.Length || line[pos] != '[') return -1;
        int level = 0;
        while (pos + 1 + level < line.Length && line[pos + 1 + level] == '=') level++;
        return pos + 1 + level < line.Length && line[pos + 1 + level] == '[' ? level : -1;
    }
}
