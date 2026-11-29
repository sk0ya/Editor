using System.Text;

namespace Editor.Core.Engine;

/// <summary>
/// Vim の正規表現（magic / \v / \m / \M / \V）を .NET の正規表現へ変換する。
/// Ex コマンド（:s / :g / :sort / 範囲の /pat/）が共有する。
/// 既定は Vim と同じ magic：( ) | + ? { } は文字そのもので、\( \) \| \+ \? \= \{ が特殊。
/// </summary>
internal static class VimRegex
{
    public static string ToDotNetPattern(string pattern) => ToDotNetPattern(pattern, out _);

    /// <param name="caseOverride">\c があれば true（大小無視）、\C があれば false（大小区別）、無ければ null。</param>
    public static string ToDotNetPattern(string pattern, out bool? caseOverride, string? lastReplacement = null)
    {
        caseOverride = null;
        if (string.IsNullOrEmpty(pattern))
            return pattern;

        var mode = Mode.Magic;
        var sb = new StringBuilder(pattern.Length + 8);
        int zsAt = -1, zeAt = -1;

        for (int i = 0; i < pattern.Length; i++)
        {
            char ch = pattern[i];
            bool escaped = false;
            if (ch == '\\')
            {
                if (i + 1 >= pattern.Length) { sb.Append(@"\\"); break; }
                char next = pattern[i + 1];
                // 方式の切り替え・大小・\zs \ze・\%( は方式に関係なく \ 付きで効く。
                switch (next)
                {
                    case 'v': mode = Mode.VeryMagic; i++; continue;
                    case 'm': mode = Mode.Magic; i++; continue;
                    case 'M': mode = Mode.Nomagic; i++; continue;
                    case 'V': mode = Mode.VeryNomagic; i++; continue;
                    case 'c': caseOverride = true; i++; continue;
                    case 'C': caseOverride ??= false; i++; continue;
                    case 'z' when i + 2 < pattern.Length && pattern[i + 2] is 's' or 'e':
                        if (pattern[i + 2] == 's') zsAt = sb.Length; else zeAt = sb.Length;
                        i += 2;
                        continue;
                }
                escaped = true;
                ch = next;
                i++;
            }

            // \_x：行の終わり（改行）にも当たる版。\_^ \_$ はどこでも行頭・行末、\_. は改行を含む任意の 1 文字
            if (escaped && ch == '_' && i + 1 < pattern.Length)
            {
                char kind = pattern[i + 1];
                i++;
                switch (kind)
                {
                    case '^': sb.Append('^'); break;
                    case '$': sb.Append('$'); break;
                    case '.': sb.Append(@"[\s\S]"); break;
                    case '[':
                        if (!TryAppendCollection(pattern, ref i, sb, withNewline: true)) sb.Append(@"\[");
                        break;
                    default:
                        var one = new StringBuilder();
                        AppendEscapedClass(one, kind);
                        sb.Append("(?:").Append(one).Append(@"|\n)");
                        break;
                }
                continue;
            }

            if (!escaped && mode == Mode.VeryMagic && ch == '%' && i + 1 < pattern.Length && pattern[i + 1] == '(')
            {
                sb.Append("(?:");
                i++;
                continue;
            }
            if (escaped && ch == '%' && i + 1 < pattern.Length && pattern[i + 1] == '(' && mode != Mode.VeryMagic)
            {
                sb.Append("(?:");
                i++;
                continue;
            }

            // ^ は先頭（\( \| \%( の直後）、$ は末尾（\| \) の直前）でだけ行頭・行末。ほかの位置では文字。
            bool anchorChar = !escaped && ch is '^' or '$' || escaped && mode == Mode.VeryNomagic && ch is '^' or '$';
            if (anchorChar && !IsAnchorPosition(ch, pattern, escaped ? i - 1 : i, i, mode))
            {
                AppendLiteralChar(sb, ch);
                continue;
            }

            if (IsMeta(ch, escaped, mode, i, pattern))
            {
                switch (ch)
                {
                    case '[':
                        if (!TryAppendCollection(pattern, ref i, sb))
                            sb.Append(@"\[");
                        break;
                    case '{':
                        AppendBraceQuantifier(pattern, ref i, sb, mode);
                        break;
                    case '=':
                        sb.Append('?');
                        break;
                    case '<':
                        sb.Append(@"\b(?=\w)");
                        break;
                    case '>':
                        sb.Append(@"\b(?<=\w)");
                        break;
                    case '~':
                        AppendLiteral(sb, lastReplacement ?? "");
                        break;
                    default:
                        sb.Append(ch);
                        break;
                }
                continue;
            }

            if (escaped)
            {
                AppendEscapedClass(sb, ch);
                continue;
            }

            AppendLiteralChar(sb, ch);
        }

        var result = sb.ToString();
        if (zeAt >= 0)
            result = result[..zeAt] + "(?=" + result[zeAt..] + ")";
        if (zsAt >= 0 && zsAt <= (zeAt >= 0 ? zeAt : result.Length))
            result = "(?<=" + result[..zsAt] + ")" + result[zsAt..];
        return result;
    }

    private enum Mode { VeryMagic, Magic, Nomagic, VeryNomagic }

    private static readonly string[] ModeTokens = [@"\v", @"\m", @"\M", @"\V", @"\c", @"\C", @"\zs", @"\ze"];

    private static bool IsAnchorPosition(char ch, string pattern, int tokenStart, int tokenEnd, Mode mode)
    {
        if (ch == '^')
        {
            var before = pattern[..tokenStart];
            bool stripped;
            do
            {
                stripped = false;
                foreach (var t in ModeTokens)
                    if (before.EndsWith(t, StringComparison.Ordinal) && !IsEscapedBackslashAt(before, before.Length - t.Length))
                    { before = before[..^t.Length]; stripped = true; break; }
            } while (stripped);
            if (before.Length == 0) return true;
            return mode == Mode.VeryMagic
                ? before.EndsWith('(') || before.EndsWith('|')
                : before.EndsWith(@"\(") || before.EndsWith(@"\|") || before.EndsWith(@"\%(");
        }

        var after = pattern[(tokenEnd + 1)..];
        bool strippedAfter;
        do
        {
            strippedAfter = false;
            foreach (var t in ModeTokens)
                if (after.StartsWith(t, StringComparison.Ordinal))
                { after = after[t.Length..]; strippedAfter = true; break; }
        } while (strippedAfter);
        if (after.Length == 0) return true;
        return mode == Mode.VeryMagic
            ? after.StartsWith('|') || after.StartsWith(')')
            : after.StartsWith(@"\|") || after.StartsWith(@"\)");
    }

    // before[index] が \ で、それ自体が \\ の後半（文字の \）でないか。
    private static bool IsEscapedBackslashAt(string s, int index)
    {
        int count = 0;
        for (int k = index - 1; k >= 0 && s[k] == '\\'; k--) count++;
        return count % 2 == 1;
    }

    // その方式で ch（\ 付きかどうか）が特殊な意味を持つか。
    private static bool IsMeta(char ch, bool escaped, Mode mode, int index, string pattern)
    {
        switch (mode)
        {
            case Mode.VeryMagic:
                return !escaped && ch is '.' or '*' or '[' or '~' or '(' or ')' or '|' or '+' or '?' or '='
                    or '{' or '<' or '>' or '^' or '$';
            case Mode.Magic:
                if (!escaped) return ch is '.' or '*' or '[' or '~' or '^' or '$';
                return ch is '(' or ')' or '|' or '+' or '?' or '=' or '{' or '<' or '>';
            case Mode.Nomagic:
                if (!escaped) return ch is '^' or '$';
                return ch is '.' or '*' or '[' or '~' or '(' or ')' or '|' or '+' or '?' or '=' or '{' or '<' or '>';
            default: // VeryNomagic: 先頭の ^ と末尾の $ だけはそのまま効く
                if (!escaped)
                    return (ch == '^' && index == 0) || (ch == '$' && index == pattern.Length - 1);
                return ch is '.' or '*' or '[' or '~' or '(' or ')' or '|' or '+' or '?' or '=' or '{' or '<' or '>'
                    or '^' or '$';
        }
    }

    // \s \d \w … と \1〜\9・\n \t など、方式に関係なく \ 付きで意味を持つもの。
    private static void AppendEscapedClass(StringBuilder sb, char ch)
    {
        switch (ch)
        {
            // 行をまたいで探すとき（\n・\_x を含むパターン）も、\_ の付かない項目は改行に当たらない
            case 's': sb.Append(@"[^\S\n]"); break;
            case 'D': sb.Append(@"[^\d\n]"); break;
            case 'W': sb.Append(@"[^\w\n]"); break;
            case 'S' or 'd' or 'w' or 'n' or 't' or 'r':
                sb.Append('\\').Append(ch);
                break;
            case 'b': sb.Append(@"\x08"); break;
            case 'e': sb.Append(@"\x1B"); break;
            case 'a': sb.Append("[A-Za-z]"); break;
            case 'A': sb.Append(@"[^A-Za-z\n]"); break;
            case 'l': sb.Append("[a-z]"); break;
            case 'L': sb.Append(@"[^a-z\n]"); break;
            case 'u': sb.Append("[A-Z]"); break;
            case 'U': sb.Append(@"[^A-Z\n]"); break;
            case 'x': sb.Append("[0-9A-Fa-f]"); break;
            case 'X': sb.Append(@"[^0-9A-Fa-f\n]"); break;
            case 'o': sb.Append("[0-7]"); break;
            case 'O': sb.Append(@"[^0-7\n]"); break;
            case 'h': sb.Append("[A-Za-z_]"); break;
            case 'H': sb.Append(@"[^A-Za-z_\n]"); break;
            case 'i' or 'k' or 'f' or 'p': sb.Append(@"[^\s]"); break;
            case 'I' or 'K' or 'F' or 'P': sb.Append(@"[^\s\d]"); break;
            case >= '1' and <= '9': sb.Append('\\').Append(ch); break;
            default: AppendLiteralChar(sb, ch); break;
        }
    }

    // \{n,m} \{-} \{n} … を .NET の量指定子へ。magic では閉じ括弧は } でも \} でもよい。
    private static void AppendBraceQuantifier(string pattern, ref int i, StringBuilder sb, Mode mode)
    {
        int start = i + 1;
        int close = pattern.IndexOf('}', start);
        if (close < 0) { sb.Append(@"\{"); return; }
        var body = pattern[start..close];
        if (body.EndsWith('\\')) body = body[..^1];
        bool lazy = body.StartsWith('-');
        if (lazy) body = body[1..];
        string quant = body.Length == 0 ? "*" : body.Contains(',')
            ? "{" + (body.StartsWith(',') ? "0" + body : body) + "}"
            : "{" + body + "}";
        sb.Append(quant);
        if (lazy) sb.Append('?');
        i = close;
    }

    private static readonly (string Name, string Set)[] PosixClasses =
    [
        ("[:alpha:]", "A-Za-z"), ("[:digit:]", "0-9"), ("[:alnum:]", "0-9A-Za-z"),
        ("[:lower:]", "a-z"), ("[:upper:]", "A-Z"), ("[:space:]", @"\s"), ("[:blank:]", @" \t"),
        ("[:xdigit:]", "0-9A-Fa-f"), ("[:punct:]", @"!-/:-@\[-`{-~"), ("[:cntrl:]", @"\x00-\x1F\x7F"),
        ("[:print:]", @"\x20-\x7E"), ("[:graph:]", @"\x21-\x7E"),
    ];

    // [...] を写す。閉じ括弧が無ければ false（呼び出し側が文字の [ として扱う）。
    // [^...] は改行に当たらない（Vim と同じ）。\_[...] は改行にも当たる。
    private static bool TryAppendCollection(string pattern, ref int i, StringBuilder sb, bool withNewline = false)
    {
        int j = i + 1;
        var body = new StringBuilder();
        bool negated = false;
        if (j < pattern.Length && pattern[j] == '^') { body.Append('^'); j++; negated = true; }
        if (j < pattern.Length && pattern[j] == ']') { body.Append(@"\]"); j++; }
        while (j < pattern.Length && pattern[j] != ']')
        {
            char c = pattern[j];
            if (c == '[' && j + 1 < pattern.Length && pattern[j + 1] == ':')
            {
                var match = PosixClasses.FirstOrDefault(p =>
                    string.CompareOrdinal(pattern, j, p.Name, 0, p.Name.Length) == 0);
                if (match.Name != null)
                {
                    body.Append(match.Set);
                    j += match.Name.Length;
                    continue;
                }
            }
            if (c == '\\' && j + 1 < pattern.Length)
            {
                char n = pattern[j + 1];
                body.Append(n switch
                {
                    'e' => @"\x1B",
                    't' => @"\t",
                    'r' => @"\r",
                    'n' => @"\n",
                    'd' or 's' or 'w' or 'S' or 'D' or 'W' => "\\" + n,
                    _ => "\\" + n,
                });
                j += 2;
                continue;
            }
            if (c == '[') body.Append(@"\[");
            else body.Append(c);
            j++;
        }
        if (j >= pattern.Length) return false;
        if (negated != withNewline) body.Append(@"\n");   // [^…] は改行を外す・\_[…] は改行を足す
        sb.Append('[').Append(body).Append(']');
        i = j;
        return true;
    }

    private static void AppendLiteral(StringBuilder sb, string text)
    {
        foreach (var c in text) AppendLiteralChar(sb, c);
    }

    private static void AppendLiteralChar(StringBuilder sb, char ch)
    {
        if (IsDotNetRegexMeta(ch))
            sb.Append('\\');
        sb.Append(ch);
    }

    private static bool IsDotNetRegexMeta(char ch) =>
        ch is '\\' or '.' or '^' or '$' or '|' or '?' or '*' or '+' or '(' or ')' or '[' or ']' or '{' or '}';
}
