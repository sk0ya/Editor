using System.Text;
using System.Text.RegularExpressions;

namespace Editor.Core.Engine.ExCommands;

/// <summary>Command modifiers in front of an Ex command (:silent :noautocmd :keepjumps :vertical …).</summary>
public sealed record ExModifiers(
    bool Silent = false,
    bool SilentErrors = false,
    bool NoAutocmd = false,
    bool KeepJumps = false,
    bool KeepPatterns = false,
    bool Vertical = false)
{
    public static ExModifiers None { get; } = new();
}

/// <summary>
/// Ex のコマンド行を切り分ける：| での区切り（Vim と同じく :g :normal :! :map などは | まで食う）と、
/// 先頭の修飾子。
/// </summary>
public static class ExCommandLine
{
    // | を引数として最後まで取るコマンド（Vim の :help :bar の一覧のうち、このエディタにあるもの）
    private static readonly Regex TakesBar = new(
        @"^(?:g|global|v|vglobal|norm|normal|!|r\s*!|read\s*!|w\s*!|write\s*!|" +
        @"[nvxsoilc]?(?:nore)?map|[nvxsoilc]?unmap|map!|noremap!|" +
        @"[nvxsoilc]?noremap|ab|abbreviate|iab|iabbrev|cab|cabbrev|una|unabbreviate|iuna|iunabbrev|" +
        @"au|autocmd|com|command|exe|execute|cdo|cfdo|ldo|lfdo|bufdo|windo|tabdo|argdo|" +
        @"terminal|term|grep|vimgrep|lgrep|lvimgrep|greplace|grepreplace|creplace)(?:!|\b|$)",
        RegexOptions.Compiled);

    /// <summary>
    /// コマンド行を | で分ける。\| と、| を引数に取るコマンドの後ろは分けない。
    /// :s の中の | は Vim と同じく区切り（\| と書けば文字）。
    /// </summary>
    public static IReadOnlyList<string> SplitBar(string line)
    {
        var parts = new List<string>();
        var rest = line;
        while (true)
        {
            var head = StripForCheck(rest);
            if (TakesBar.IsMatch(head))
            {
                parts.Add(rest);
                break;
            }
            int bar = FindBar(rest, ArgumentStart(rest));
            if (bar < 0)
            {
                parts.Add(rest);
                break;
            }
            parts.Add(rest[..bar]);
            rest = rest[(bar + 1)..];
        }
        return parts;
    }

    // 範囲と修飾子を剥がしたコマンド名の部分（| を取るかの判定用）
    private static string StripForCheck(string text)
    {
        var t = text.TrimStart(' ', '\t', ':');
        var (_, rest) = ParseModifiers(t);
        RangeResolver.TryScanRangePrefix(rest, out _, out var start);
        return rest[start..].TrimStart();
    }

    // | を探し始める位置：範囲（/a|b/ を含みうる）の後ろ。:s ならパターンと置換文字列の後ろ（その中の | は文字）。
    private static int ArgumentStart(string text)
    {
        int pos = 0;
        while (pos < text.Length && text[pos] is ' ' or '\t' or ':') pos++;
        var t = text[pos..];
        var (_, afterMods) = ParseModifiers(t);
        pos += t.Length - afterMods.Length;
        RangeResolver.TryScanRangePrefix(afterMods, out _, out var rangeEnd);
        pos += rangeEnd;
        while (pos < text.Length && text[pos] is ' ' or '\t') pos++;

        int verb = text.AsSpan(pos).StartsWith("substitute") ? 10 : pos < text.Length && text[pos] == 's' ? 1 : 0;
        if (verb == 0 || pos + verb >= text.Length || !SubstituteCommands.IsDelimiter(text[pos + verb])) return pos;
        char delim = text[pos + verb];
        int i = pos + verb + 1;
        for (int section = 0; section < 2 && i <= text.Length; section++)
        {
            while (i < text.Length && text[i] != delim)
                i += text[i] == '\\' && i + 1 < text.Length ? 2 : 1;
            i++;   // 区切り
        }
        return Math.Min(i, text.Length);
    }

    private static int FindBar(string text, int from)
    {
        bool inDoubleQuote = false;
        for (int i = from; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length) { i++; continue; }
            if (c == '\x16' && i + 1 < text.Length) { i++; continue; }   // Ctrl-V |
            if (c == '"' && IsInsideExpression(text, i)) { inDoubleQuote = !inDoubleQuote; continue; }
            if (c == '|' && !inDoubleQuote) return i;
        }
        return -1;
    }

    // :echo "a|b" / :let x = "a|b" の文字列の中の | は区切らない
    private static bool IsInsideExpression(string text, int index)
    {
        var head = text.TrimStart();
        return head.StartsWith("echo", StringComparison.Ordinal) || head.StartsWith("let ", StringComparison.Ordinal)
            || head.StartsWith("call ", StringComparison.Ordinal) || head.StartsWith("if ", StringComparison.Ordinal);
    }

    private static readonly (string Long, int MinLength, string Key)[] ModifierNames =
    [
        ("silent", 3, "silent"),
        ("unsilent", 3, "unsilent"),
        ("noautocmd", 3, "noautocmd"),
        ("keepjumps", 5, "keepjumps"),
        ("keepmarks", 3, "keepmarks"),
        ("keeppatterns", 5, "keeppatterns"),
        ("keepalt", 5, "keepalt"),
        ("lockmarks", 3, "lockmarks"),
        ("vertical", 4, "vertical"),
        ("horizontal", 3, "horizontal"),
        ("aboveleft", 3, "split"),
        ("leftabove", 5, "split"),
        ("belowright", 3, "split"),
        ("rightbelow", 6, "split"),
        ("topleft", 2, "split"),
        ("botright", 2, "split"),
        ("confirm", 4, "confirm"),
        ("browse", 3, "browse"),
        ("hide", 3, "hide"),
    ];

    /// <summary>先頭の修飾子を剥がす。修飾子の後ろが無い（:silent だけ）ときは剥がさない。</summary>
    public static (ExModifiers Modifiers, string Command) ParseModifiers(string command)
    {
        var mods = ExModifiers.None;
        var rest = command.TrimStart(' ', '\t', ':');
        while (true)
        {
            int wordEnd = 0;
            while (wordEnd < rest.Length && char.IsLetter(rest[wordEnd])) wordEnd++;
            if (wordEnd == 0) break;
            var word = rest[..wordEnd];
            bool bang = wordEnd < rest.Length && rest[wordEnd] == '!';
            int afterWord = wordEnd + (bang ? 1 : 0);
            if (afterWord >= rest.Length || !char.IsWhiteSpace(rest[afterWord])) break;
            var match = ModifierNames.FirstOrDefault(m =>
                word.Length >= m.MinLength && m.Long.StartsWith(word, StringComparison.Ordinal));
            if (match.Long == null) break;
            mods = match.Key switch
            {
                "silent" => mods with { Silent = true, SilentErrors = mods.SilentErrors || bang },
                "unsilent" => mods with { Silent = false, SilentErrors = false },
                "noautocmd" => mods with { NoAutocmd = true },
                "keepjumps" => mods with { KeepJumps = true },
                "keeppatterns" => mods with { KeepPatterns = true },
                "vertical" => mods with { Vertical = true },
                _ => mods,
            };
            rest = rest[afterWord..].TrimStart();
        }
        return (mods, rest);
    }

    /// <summary>修飾子と範囲を剥がしたコマンド名（先頭の英字の並び）。</summary>
    public static string CommandName(string command)
    {
        var (_, rest) = ParseModifiers(command);
        RangeResolver.TryScanRangePrefix(rest, out _, out var start);
        var body = rest[start..].TrimStart();
        var sb = new StringBuilder();
        foreach (var c in body)
        {
            if (!char.IsLetter(c)) break;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
