namespace Editor.Core.Syntax;

/// <summary>
/// 1行を左から読んで字句を並べる道具。言語ごとの違い（何がコメントで、何が文字列か）だけを
/// <see cref="Languages"/> の各クラスに書けるよう、読み進め方はここへ集める。
/// <c>bool</c> を返すメソッドは「いまの位置がそれなら読んで字句を足し、true」。
/// </summary>
internal ref struct LineScanner(string line)
{
    private readonly List<SyntaxToken> _tokens = [];

    public readonly string Line = line;
    public int Pos;

    public readonly bool More => Pos < Line.Length;
    public readonly char Cur => Line[Pos];
    /// <summary>いまの位置から <paramref name="offset"/> 文字先。行の外なら <c>'\0'</c>。</summary>
    public readonly char Peek(int offset = 1) => Pos + offset < Line.Length ? Line[Pos + offset] : '\0';
    public readonly bool At(string text) => 
        Pos < Line.Length && Line[Pos] == text[0] && Line.AsSpan(Pos).StartsWith(text);
    public readonly string TextFrom(int start) => Line[start..Pos];

    public static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_';
    public static bool IsDashedWordPart(char c) => IsWordPart(c) || c == '-';

    public delegate void Scan<TState>(ref LineScanner scanner, ref TState state);

    /// <summary><see cref="ILineStateSyntaxLanguage.TokenizeLine"/> の実装。</summary>
    public static SyntaxToken[] Run<TState>(string line, ref object state, Scan<TState> scan)
        where TState : struct, IEquatable<TState>
    {
        var scanner = new LineScanner(line);
        var current = (TState)state;
        scan(ref scanner, ref current);
        LineStateTokenizer.Advance(ref state, current);
        return [.. scanner._tokens];
    }

    public readonly void Add(int start, int length, TokenKind kind) => _tokens.Add(new SyntaxToken(start, length, kind));
    /// <summary><paramref name="start"/> からいまの位置の手前までを1つの字句にする。</summary>
    public readonly void Emit(int start, TokenKind kind) => Add(start, Pos - start, kind);

    public void While(Func<char, bool> part)
    {
        while (More && part(Cur)) Pos++;
    }

    // 語と数値は行の大半を占めるので、既定の形はデリゲートを通さずに読む
    private void WhileWordPart(bool orDot = false)
    {
        while (More && (IsWordPart(Cur) || (orDot && Cur == '.'))) Pos++;
    }

    /// <summary>行の残り全部。</summary>
    public bool Rest(TokenKind kind)
    {
        int start = Pos;
        Pos = Line.Length;
        Emit(start, kind);
        return true;
    }

    public bool LineComment(string prefix) => At(prefix) && Rest(TokenKind.Comment);

    /// <summary>前の行から続いている範囲を、<paramref name="close"/> か行末まで。</summary>
    public bool Continue(string close, TokenKind kind, ref bool inside)
    {
        if (!inside) return false;
        inside = !Through(close, Pos, kind);
        return true;
    }

    /// <summary><paramref name="open"/> で始まる範囲。行内で閉じなければ <paramref name="inside"/> が立つ。</summary>
    public bool Open(string open, string close, TokenKind kind, ref bool inside)
    {
        if (!At(open)) return false;
        inside = !Through(close, Pos + open.Length, kind);
        return true;
    }

    /// <summary>いまの位置から <paramref name="close"/>（<paramref name="searchFrom"/> 以降で探す）まで。
    /// 見つからなければ行末までで、false。</summary>
    public bool Through(string close, int searchFrom, TokenKind kind)
    {
        int start = Pos;
        int end = searchFrom <= Line.Length ? Line.IndexOf(close, searchFrom, StringComparison.Ordinal) : -1;
        Pos = end >= 0 ? end + close.Length : Line.Length;
        Emit(start, kind);
        return end >= 0;
    }

    /// <summary><paramref name="quotes"/> のどれかで始まり、同じ文字で閉じる文字列。</summary>
    public bool Quoted(string quotes, char? escape = '\\')
    {
        if (!SkipQuoted(quotes, escape, out int start)) return false;
        Emit(start, TokenKind.String);
        return true;
    }

    /// <summary><see cref="Quoted"/> と同じ範囲を読むだけで、字句は足さない。</summary>
    public bool SkipQuoted(string quotes, char? escape, out int start)
    {
        start = Pos;
        if (!quotes.Contains(Cur)) return false;
        char quote = Line[Pos++];
        while (More && Cur != quote)
        {
            if (Cur == escape) Pos++;
            Pos++;
        }
        if (More) Pos++;
        return true;
    }

    /// <summary>引用符を2つ重ねて書く流儀（SQL・PowerShell の <c>'it''s'</c>、C# の <c>@"…"</c>）の文字列。</summary>
    public bool QuotedDoubling(string open)
    {
        if (!At(open)) return false;
        char quote = open[^1];
        int start = Pos;
        Pos += open.Length;
        while (More && (Cur != quote || Peek() == quote))
            Pos += Cur == quote ? 2 : 1;
        if (More) Pos++;
        Emit(start, TokenKind.String);
        return true;
    }

    public bool Number(bool leadingDot = true, Func<char, bool>? part = null)
    {
        if (!char.IsDigit(Cur) && !(leadingDot && Cur == '.' && char.IsDigit(Peek()))) return false;
        int start = Pos;
        if (part is null) WhileWordPart(orDot: true);
        else While(part);
        Emit(start, TokenKind.Number);
        return true;
    }

    /// <summary>識別子を読むだけ（種類は呼び手が <see cref="Emit"/> で決める）。</summary>
    public bool Word(out int start, Func<char, bool>? part = null)
    {
        start = Pos;
        if (!char.IsLetter(Cur) && Cur != '_') return false;
        if (part is null) WhileWordPart();
        else While(part);
        return true;
    }

    /// <summary>予約語なら Keyword、組み込みの型なら Type、それ以外は前後の文字から見当をつける。</summary>
    public bool KeywordOrName(IReadOnlySet<string> keywords, IReadOnlySet<string>? types = null, Func<char, bool>? part = null)
    {
        if (!Word(out int start, part)) return false;
        var word = TextFrom(start);
        Emit(start, keywords.Contains(word) ? TokenKind.Keyword
            : types?.Contains(word) == true ? TokenKind.Type
            : SyntaxHeuristics.ClassifyIdentifier(Line, start, Pos));
        return true;
    }

    /// <summary>予約語・型の表だけで決める（表に無ければ Identifier）。</summary>
    public bool KeywordOrIdentifier(IReadOnlySet<string> keywords, IReadOnlySet<string>? types = null, Func<char, bool>? part = null)
    {
        if (!Word(out int start, part)) return false;
        Emit(start, Classify(TextFrom(start), keywords, types));
        return true;
    }

    public static TokenKind Classify(string word, IReadOnlySet<string> keywords, IReadOnlySet<string>? types = null) =>
        keywords.Contains(word) ? TokenKind.Keyword
        : types?.Contains(word) == true ? TokenKind.Type
        : TokenKind.Identifier;

    /// <summary>印の1文字と、それに続く語（<c>@decorator</c>・<c>$name</c> など）。</summary>
    public bool Prefixed(char prefix, Func<char, bool> part, TokenKind kind)
    {
        if (Cur != prefix) return false;
        int start = Pos++;
        While(part);
        Emit(start, kind);
        return true;
    }
}
