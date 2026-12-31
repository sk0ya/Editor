namespace Editor.Core.Syntax.Languages;

public class SqlSyntax : ILineStateSyntaxLanguage
{
    public string Name => "SQL";
    public string[] Extensions => [".sql"];
    public string? LineCommentPrefix => "--";

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "from", "where", "join", "on", "as", "inner", "left", "right",
        "full", "outer", "cross", "group", "by", "order", "having", "limit",
        "offset", "distinct", "all", "union", "intersect", "except",
        "insert", "into", "values", "update", "set", "delete",
        "create", "table", "view", "index", "trigger", "procedure", "function",
        "drop", "alter", "add", "column", "rename", "modify",
        "primary", "foreign", "key", "references", "unique", "not", "null",
        "default", "check", "constraint", "auto_increment", "identity",
        "and", "or", "in", "between", "like", "is", "exists", "any", "some",
        "case", "when", "then", "else", "end", "if", "begin", "commit",
        "rollback", "transaction", "savepoint", "grant", "revoke",
        "with", "recursive", "over", "partition", "rows", "range",
        "count", "sum", "avg", "min", "max", "coalesce", "nullif", "cast",
        "asc", "desc", "true", "false", "null",
    };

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
                s.LineComment("--") || s.Open("/*", "*/", TokenKind.Comment, ref block) || s.QuotedDoubling("'"))
                continue;

            if (s.Cur is '`' or '[')   // `ident` / [ident]
            {
                s.Through(s.Cur == '`' ? "`" : "]", s.Pos + 1, TokenKind.Identifier);
                continue;
            }

            if (s.Number(part: c => char.IsDigit(c) || c is '.' or 'e' or 'E' or '+' or '-') ||
                s.KeywordOrIdentifier(Keywords))
                continue;
            s.Pos++;
        }
        state = new LineState(block);
    }
}
