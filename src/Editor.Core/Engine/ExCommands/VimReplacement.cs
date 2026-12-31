using System.Text;
using System.Text.RegularExpressions;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// :s の置換文字列（Vim の書き方）を一致ごとに展開する。
/// &amp; と \0 は一致全体、\1〜\9 はグループ、~ は前回の置換文字列、\r と \n は改行、\t はタブ、
/// \u \l は次の 1 文字、\U \L は \E / \e まで大文字・小文字。\= で始まれば式として評価する。
/// .NET の $ 置換は使わない（$ は文字そのもの）。
/// </summary>
internal sealed class VimReplacement
{
    private abstract record Part;
    private sealed record Literal(string Text) : Part;
    private sealed record Group(int Number) : Part;
    private sealed record CaseOp(char Op) : Part;

    private readonly List<Part> _parts = [];
    private readonly string? _expression;
    private readonly Func<string, string>? _evaluate;

    /// <summary>~ を展開した後の置換文字列（次回の ~ に使う）。</summary>
    public string Expanded { get; }

    public VimReplacement(string replacement, string? previous, bool magic = true,
        Func<string, string>? evaluate = null)
    {
        if (replacement.StartsWith(@"\=", StringComparison.Ordinal))
        {
            _expression = replacement[2..];
            _evaluate = evaluate;
            Expanded = replacement;
            return;
        }

        // ~（magic）/ \~（nomagic）を前回の置換文字列へ
        var sb = new StringBuilder();
        for (int i = 0; i < replacement.Length; i++)
        {
            char c = replacement[i];
            if (c == '\\' && i + 1 < replacement.Length)
            {
                if (replacement[i + 1] == '~' && !magic) { sb.Append(previous ?? ""); i++; continue; }
                sb.Append(c).Append(replacement[i + 1]);
                i++;
                continue;
            }
            if (c == '~' && magic) { sb.Append(previous ?? ""); continue; }
            sb.Append(c);
        }
        Expanded = sb.ToString();

        var lit = new StringBuilder();
        void Flush()
        {
            if (lit.Length > 0) { _parts.Add(new Literal(lit.ToString())); lit.Clear(); }
        }
        var text = Expanded;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '&' && magic) { Flush(); _parts.Add(new Group(0)); continue; }
            if (c != '\\' || i + 1 >= text.Length) { lit.Append(c); continue; }
            char n = text[++i];
            switch (n)
            {
                case >= '0' and <= '9': Flush(); _parts.Add(new Group(n - '0')); break;
                case '&' when !magic: Flush(); _parts.Add(new Group(0)); break;
                case 'r' or 'n': lit.Append('\n'); break;
                case 't': lit.Append('\t'); break;
                case 'u' or 'l' or 'U' or 'L' or 'E' or 'e': Flush(); _parts.Add(new CaseOp(n)); break;
                default: lit.Append(n); break;   // \\ \/ \& \~ など
            }
        }
        Flush();
    }

    public string Expand(Match match)
    {
        if (_expression != null)
        {
            if (_evaluate == null) return "";
            var expr = Regex.Replace(_expression, @"submatch\(\s*(\d)\s*\)", m =>
            {
                var g = int.Parse(m.Groups[1].Value);
                var value = g < match.Groups.Count ? match.Groups[g].Value : "";
                return "'" + value.Replace("'", "''") + "'";
            });
            return _evaluate(expr);
        }

        var sb = new StringBuilder();
        char oneShot = '\0';    // u / l
        char sticky = '\0';     // U / L
        void Append(string s)
        {
            foreach (var ch in s)
            {
                char outCh = ch;
                if (sticky == 'U') outCh = char.ToUpperInvariant(outCh);
                else if (sticky == 'L') outCh = char.ToLowerInvariant(outCh);
                if (oneShot != '\0')
                {
                    outCh = oneShot == 'u' ? char.ToUpperInvariant(outCh) : char.ToLowerInvariant(outCh);
                    oneShot = '\0';
                }
                sb.Append(outCh);
            }
        }

        foreach (var part in _parts)
        {
            switch (part)
            {
                case Literal l: Append(l.Text); break;
                case Group g: Append(g.Number < match.Groups.Count ? match.Groups[g.Number].Value : ""); break;
                case CaseOp { Op: 'u' or 'l' } op: oneShot = op.Op; break;
                case CaseOp { Op: 'U' or 'L' } op: sticky = op.Op; break;
                case CaseOp: sticky = '\0'; break;   // \E \e
            }
        }
        return sb.ToString();
    }
}
