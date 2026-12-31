using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Marks;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// Ex コマンドの範囲（:1,$ / :.,+3 / :'a;/end/ / :/foo/,?bar? / :% …）の読み取りと行番号への解決、
/// 正規表現の組み立て。範囲を取るコマンド（:s :g :d :normal :m :t :w …）は全部ここを通る。
/// </summary>
internal class RangeResolver(
    MarkManager markManager,
    Func<TextBuffer>? currentText = null,
    VimOptions? options = null,
    Func<string>? lastSearchPattern = null,
    Func<string>? lastSubstitutePattern = null)
{
    /// <summary>Line 0 (before the first line) — valid as a destination for :m / :t / :put / :read.</summary>
    public const int BeforeFirstLine = -1;

    // ── 読み取り（文字の並びだけを見る） ───────────────────────────────────────

    /// <summary>
    /// cmd の先頭の範囲を切り出す。範囲が無ければ false（range="", cmdStart=0）。
    /// 区切りは , と ;、アドレスは 数字 . $ 'x /pat/ ?pat? \/ \? \&amp; と +N -N の並び。
    /// </summary>
    public static bool TryScanRangePrefix(string cmd, out string range, out int cmdStart)
    {
        range = "";
        cmdStart = 0;
        if (cmd.Length == 0) return false;

        int pos = 0;
        if (cmd[0] == '%')
        {
            pos = 1;
        }
        else
        {
            bool any = false;
            while (true)
            {
                int before = pos;
                ScanAddress(cmd, ref pos);
                if (pos > before) any = true;
                if (pos < cmd.Length && cmd[pos] is ',' or ';')
                {
                    pos++;
                    any = true;
                    continue;
                }
                break;
            }
            if (!any) return false;
        }

        range = cmd[..pos];
        cmdStart = pos;
        return true;
    }

    private static void ScanAddress(string cmd, ref int pos)
    {
        if (pos >= cmd.Length) return;
        char c = cmd[pos];
        if (c is '.' or '$') pos++;
        else if (c == '\'' && pos + 1 < cmd.Length && !char.IsWhiteSpace(cmd[pos + 1])) pos += 2;
        else if (char.IsDigit(c)) { while (pos < cmd.Length && char.IsDigit(cmd[pos])) pos++; }
        else if (c is '/' or '?') pos = SkipPattern(cmd, pos);
        else if (c == '\\' && pos + 1 < cmd.Length && cmd[pos + 1] is '/' or '?' or '&') pos += 2;

        // +N -N（数字なしの + / - は 1）
        while (pos < cmd.Length && cmd[pos] is '+' or '-')
        {
            pos++;
            while (pos < cmd.Length && char.IsDigit(cmd[pos])) pos++;
        }
    }

    // /pat/ または ?pat? の終わりの次の位置。閉じが無ければ末尾まで。
    private static int SkipPattern(string cmd, int pos)
    {
        char delim = cmd[pos];
        int i = pos + 1;
        while (i < cmd.Length)
        {
            if (cmd[i] == '\\' && i + 1 < cmd.Length) { i += 2; continue; }
            if (cmd[i] == delim) return i + 1;
            i++;
        }
        return i;
    }

    // ── 解決 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 範囲を 0 始まりの行へ。range が空なら現在行。行 0 は 1 行目として扱う（:0,3d = :1,3d）。
    /// 逆向き（:5,3）は入れ替える。バッファの外・未設定のマーク・見つからない検索は error を返す。
    /// </summary>
    public bool TryResolve(string range, CursorPosition cursor, out int startLine, out int endLine,
        out string? error, out int addressCount) =>
        TryResolve(range, cursor, out startLine, out endLine, out error, out addressCount, clamp: false);

    /// <param name="clamp">true: バッファの外は E16 にせず端へ寄せる（:999 で最後の行へ移るときなど）。</param>
    public bool TryResolve(string range, CursorPosition cursor, out int startLine, out int endLine,
        out string? error, out int addressCount, bool clamp)
    {
        startLine = endLine = cursor.Line;
        error = null;
        addressCount = 0;
        var buf = currentText?.Invoke();
        int lastLine = Math.Max(0, (buf?.LineCount ?? 1) - 1);

        if (string.IsNullOrEmpty(range)) return true;
        if (range == "%")
        {
            startLine = 0;
            endLine = lastLine;
            addressCount = 2;
            return true;
        }

        var lines = new List<int>();
        int cur = cursor.Line;
        int pos = 0;
        while (true)
        {
            int addrStart = pos;
            ScanAddress(range, ref pos);
            var token = range[addrStart..pos];
            int line;
            if (token.Length == 0)
                line = cur;   // ,5 や 3, の欠けたアドレスは現在行
            else if (!TryResolveAddressToken(token, cur, buf, out line, out error))
                return false;
            lines.Add(line);

            if (pos < range.Length && range[pos] is ',' or ';')
            {
                if (range[pos] == ';') cur = Math.Clamp(line, 0, lastLine);
                pos++;
                if (pos == range.Length) { lines.Add(cur); break; }
                continue;
            }
            break;
        }
        if (pos != range.Length)
        {
            error = "E16: Invalid range";
            return false;
        }

        addressCount = lines.Count;
        if (lines.Count == 1) { startLine = endLine = lines[0]; }
        else { startLine = lines[^2]; endLine = lines[^1]; }

        if (startLine == BeforeFirstLine) startLine = 0;
        if (endLine == BeforeFirstLine) endLine = 0;
        if (startLine > endLine) (startLine, endLine) = (endLine, startLine);
        if (clamp)
        {
            startLine = Math.Clamp(startLine, 0, lastLine);
            endLine = Math.Clamp(endLine, 0, lastLine);
        }
        if (startLine < 0 || endLine > lastLine)
        {
            error = "E16: Invalid range";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 1 つのアドレス（:m / :t / :k / :put の行き先）を解決する。0 は <see cref="BeforeFirstLine"/>。
    /// 空なら現在行。
    /// </summary>
    public bool TryResolveAddress(string address, CursorPosition cursor, out int line, out string? error)
    {
        error = null;
        address = address.Trim();
        line = cursor.Line;
        if (address.Length == 0) return true;
        var buf = currentText?.Invoke();
        int pos = 0;
        ScanAddress(address, ref pos);
        if (pos != address.Length)
        {
            error = "E14: Invalid address";
            return false;
        }
        if (!TryResolveAddressToken(address, cursor.Line, buf, out line, out error))
            return false;
        int lastLine = Math.Max(0, (buf?.LineCount ?? 1) - 1);
        if (line < BeforeFirstLine || line > lastLine)
        {
            error = "E16: Invalid range";
            return false;
        }
        return true;
    }

    private bool TryResolveAddressToken(string token, int cur, TextBuffer? buf, out int line, out string? error)
    {
        error = null;
        line = cur;
        int lastLine = Math.Max(0, (buf?.LineCount ?? 1) - 1);
        int pos = 0;
        char c = token[0];

        if (c == '.') { line = cur; pos = 1; }
        else if (c == '$') { line = lastLine; pos = 1; }
        else if (char.IsDigit(c))
        {
            while (pos < token.Length && char.IsDigit(token[pos])) pos++;
            if (!int.TryParse(token[..pos], out var n)) { error = "E16: Invalid range"; return false; }
            line = n == 0 ? BeforeFirstLine : n - 1;
        }
        else if (c == '\'')
        {
            var mark = markManager.GetMark(token[1]);
            if (mark == null) { error = "E20: Mark not set"; return false; }
            line = mark.Value.Line;
            pos = 2;
        }
        else if (c is '/' or '?')
        {
            int end = SkipPattern(token, 0);
            var body = token[1..end];
            if (body.Length > 0 && body[^1] == c && !EndsWithEscape(body[..^1])) body = body[..^1];
            body = body.Replace("\\" + c, c.ToString());
            if (body.Length == 0) body = lastSearchPattern?.Invoke() ?? "";
            if (!TrySearchLine(body, cur, c == '/', buf, out line, out error)) return false;
            pos = end;
        }
        else if (c == '\\' && token.Length >= 2)
        {
            var pattern = token[1] == '&' ? lastSubstitutePattern?.Invoke() ?? "" : lastSearchPattern?.Invoke() ?? "";
            if (!TrySearchLine(pattern, cur, token[1] != '?', buf, out line, out error)) return false;
            pos = 2;
        }

        // 基点が無いまま +N / -N なら現在行から
        while (pos < token.Length)
        {
            char sign = token[pos];
            if (sign is not ('+' or '-')) { error = "E16: Invalid range"; return false; }
            pos++;
            int numStart = pos;
            while (pos < token.Length && char.IsDigit(token[pos])) pos++;
            int amount = pos > numStart && int.TryParse(token[numStart..pos], out var a) ? a : 1;
            line += sign == '+' ? amount : -amount;
        }
        return true;
    }

    private static bool EndsWithEscape(string s)
    {
        int count = 0;
        for (int k = s.Length - 1; k >= 0 && s[k] == '\\'; k--) count++;
        return count % 2 == 1;
    }

    // /pat/ は現在行の次の行から、?pat? は前の行から行単位で探す（wrapscan なら回り込む）。
    private bool TrySearchLine(string pattern, int cur, bool forward, TextBuffer? buf, out int line, out string? error)
    {
        line = cur;
        error = null;
        if (string.IsNullOrEmpty(pattern)) { error = "E35: No previous regular expression"; return false; }
        if (buf == null) { error = "E16: Invalid range"; return false; }
        var regex = TryBuildRegex(pattern, options?.IgnoreCase == true, out error, options?.SmartCase == true);
        if (regex == null) return false;

        int count = buf.LineCount;
        bool wrap = options?.WrapScan ?? true;
        int start = Math.Clamp(cur, -1, Math.Max(0, count - 1));
        for (int step = 1; step <= count; step++)
        {
            int l = forward ? start + step : start - step;
            if (l >= count || l < 0)
            {
                if (!wrap) break;
                l = ((l % count) + count) % count;
            }
            if (regex.IsMatch(buf.GetLine(l)))
            {
                line = l;
                return true;
            }
        }
        error = $"E486: Pattern not found: {pattern}";
        return false;
    }

    /// <summary>
    /// 互換用：解決できない範囲は startLine/endLine を変えない。
    /// エラーを見たい呼び出しは <see cref="TryResolve"/> を使う（Ex の入口で一度検証している）。
    /// </summary>
    public void ResolveRange(string range, CursorPosition cursor, int lineCount, ref int startLine, ref int endLine)
    {
        if (string.IsNullOrEmpty(range)) { startLine = endLine = cursor.Line; return; }
        if (range == "%") { startLine = 0; endLine = lineCount - 1; return; }
        if (TryResolve(range, cursor, out var s, out var e, out _, out _))
        {
            startLine = s;
            endLine = e;
        }
    }

    // Extract the optional argument after a command verb: "reg ab" → "ab", "marks" → ""
    public static string GetCommandArg(string cmd)
    {
        var idx = cmd.IndexOf(' ');
        return idx >= 0 ? cmd[(idx + 1)..].Trim() : "";
    }

    public static Regex? TryBuildRegex(string pattern, bool ignoreCase, out string? error) =>
        TryBuildRegex(pattern, ignoreCase, out error, smartCase: false);

    /// <summary>
    /// Vim の正規表現から Regex を作る。\c / \C はフラグより優先、smartcase なら大文字を含むとき区別する。
    /// </summary>
    public static Regex? TryBuildRegex(string pattern, bool ignoreCase, out string? error, bool smartCase,
        string? lastReplacement = null, RegexOptions extraOptions = RegexOptions.None)
    {
        error = null;
        try
        {
            var dotnet = VimRegex.ToDotNetPattern(pattern, out var caseOverride, lastReplacement);
            bool ic = caseOverride ?? (ignoreCase && !(smartCase && HasUppercase(pattern)));
            return new Regex(dotnet, (ic ? RegexOptions.IgnoreCase : RegexOptions.None) | extraOptions);
        }
        catch (Exception ex) { error = $"Invalid pattern: {ex.Message}"; return null; }
    }

    /// <summary>
    /// smartcase の「大文字を含む」：\ の後ろの文字（\S・\U・\C …）は数えない（Vim の pat_has_uppercase と同じ）。
    /// </summary>
    public static bool HasUppercase(string pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\')
            {
                // \_x・\%x は 2 文字先まで飛ばす
                if (i + 2 < pattern.Length && pattern[i + 1] is '_' or '%') i += 2; else i++;
                continue;
            }
            if (char.IsUpper(c)) return true;
        }
        return false;
    }
}
