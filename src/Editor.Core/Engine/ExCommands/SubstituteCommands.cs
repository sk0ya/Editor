using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// Handles :s (substitute) / :&amp; / :&amp;&amp; / :~, :g/:v (global), :sort, and :retab.
/// Search-history read/write is delegated back to the owning ExCommandProcessor since it's
/// shared with other commands (e.g. the incremental substitute preview).
/// </summary>
internal class SubstituteCommands(
    BufferManager bufferManager,
    VimOptions options,
    RangeResolver rangeResolver,
    Func<string> getLastSearchPattern,
    Action<string> addSearchHistory)
{
    private static readonly Regex NumericSortRegex = new(@"-?\d+", RegexOptions.Compiled);

    /// <summary>The last :s pattern (for :&amp;, \&amp; addresses and :s with an empty pattern).</summary>
    public string LastPattern { get; private set; } = "";
    /// <summary>The last :s replacement with ~ expanded (for ~ in the next replacement and :~).</summary>
    public string? LastReplacement { get; private set; }
    private string _lastFlags = "";

    /// <summary>
    /// Runs one Ex line for :g. The engine sets this so :g/pat/normal … and other engine-level
    /// commands work; without it :g only supports :s.
    /// </summary>
    public Func<string, CursorPosition, ExResult>? NestedExecute { get; set; }

    /// <summary>Evaluates a \= replacement expression.</summary>
    public Func<string, string>? Evaluate { get; set; }

    public bool TryHandle(string cmd, string range, CursorPosition cursor, out ExResult result)
    {
        // :s/pat/rep/flags  :substitute#pat#rep#  :s [flags] [count]
        if (TryParseSubstitute(cmd, out var sub, out var parseError))
        {
            result = parseError != null ? new ExResult(false, parseError) : ExecuteSubstitute(sub!, range, cursor);
            return true;
        }

        // :& [&][flags] [count] — repeat last :s ; :&& keeps the flags ; :~ uses the last search pattern
        if (cmd.Length > 0 && cmd[0] is '&' or '~')
        {
            result = ExecuteRepeat(cmd, range, cursor);
            return true;
        }

        // :g/pattern/cmd  :g!/pattern/cmd  :v/pattern/cmd  :global  :vglobal
        if (IsGlobalCommand(cmd, out bool globalInverse, out string globalRest))
        {
            result = ExecuteGlobal(globalRest, globalInverse, range, cursor);
            return true;
        }

        // :[range]sort[!] [i] [n] [r] [/pat/]
        if (cmd == "sort" || (cmd.StartsWith("sort") && cmd.Length > 4 && cmd[4] is ' ' or '!'))
        {
            result = ExecuteSort(cmd, range, cursor);
            return true;
        }

        // :[range]retab[!] [N]
        if (cmd == "retab" || cmd.StartsWith("retab ") || cmd.StartsWith("retab!"))
        {
            result = ExecuteRetab(cmd, range, cursor);
            return true;
        }

        result = default!;
        return false;
    }

    // ── :s の読み取り ─────────────────────────────────────────────────────

    internal sealed record SubstituteSpec(string? Pattern, string? Replacement, string Flags, int Count);

    /// <summary>区切りに使える文字：英数字・空白・" | \ 以外。</summary>
    internal static bool IsDelimiter(char c) =>
        !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && c is not ('"' or '|' or '\\');

    internal static bool TryParseSubstitute(string cmd, out SubstituteSpec? spec, out string? error)
    {
        spec = null;
        error = null;
        int verbLen;
        if (cmd.StartsWith("substitute", StringComparison.Ordinal)) verbLen = 10;
        else if (cmd.StartsWith('s')) verbLen = 1;
        else return false;

        var rest = cmd[verbLen..];
        if (rest.Length == 0 || char.IsWhiteSpace(rest[0]))
        {
            // :s / :s g / :s 3 — 前回のパターンと置換で（フラグは引き継がない）
            if (rest.Trim().Length > 0 && !IsFlagsAndCount(rest.Trim())) return false;
            ParseFlagsAndCount(rest.Trim(), out var f, out var n, out error);
            spec = new SubstituteSpec(null, null, f, n);
            return true;
        }
        if (!IsDelimiter(rest[0])) return false;

        char delim = rest[0];
        int i = 1;
        var pattern = ReadUntil(rest, ref i, delim, unescapeDelimiter: false);
        string replacement = "";
        string tail = "";
        if (i < rest.Length)
        {
            i++; // delimiter
            replacement = ReadUntil(rest, ref i, delim, unescapeDelimiter: true);
            if (i < rest.Length) tail = rest[(i + 1)..];
        }
        ParseFlagsAndCount(tail.Trim(), out var flags, out var count, out error);
        if (delim != '/') pattern = pattern.Replace("\\" + delim, delim.ToString());
        spec = new SubstituteSpec(pattern, replacement, flags, count);
        return true;
    }

    private static string ReadUntil(string s, ref int i, char delim, bool unescapeDelimiter)
    {
        var sb = new System.Text.StringBuilder();
        while (i < s.Length && s[i] != delim)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                if (unescapeDelimiter && s[i + 1] == delim) sb.Append(delim);
                else sb.Append(s[i]).Append(s[i + 1]);
                i += 2;
                continue;
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    private static bool IsFlagsAndCount(string s) => Regex.IsMatch(s, @"^&?[cegiInp#lr]*\s*\d*$");

    private static void ParseFlagsAndCount(string s, out string flags, out int count, out string? error)
    {
        error = null;
        count = 0;
        var m = Regex.Match(s, @"^(&?[cegiInp#lr]*)\s*(\d*)\s*$");
        if (!m.Success)
        {
            flags = "";
            error = "E488: Trailing characters: " + s;
            return;
        }
        flags = m.Groups[1].Value;
        if (m.Groups[2].Value.Length > 0 && (!int.TryParse(m.Groups[2].Value, out count) || count <= 0))
            error = "E939: Positive count required";
    }

    // ── :s の実行 ────────────────────────────────────────────────────────

    private ExResult ExecuteRepeat(string cmd, string range, CursorPosition cursor)
    {
        bool useSearchPattern = cmd[0] == '~';
        var rest = cmd[1..].Trim();
        bool keepFlags = rest.StartsWith('&');
        if (keepFlags) rest = rest[1..];
        ParseFlagsAndCount(rest.Trim(), out var flags, out var count, out var error);
        if (error != null) return new ExResult(false, error);
        if (keepFlags) flags = _lastFlags.Replace("&", "") + flags;
        var pattern = useSearchPattern ? getLastSearchPattern() : null;
        return ExecuteSubstitute(new SubstituteSpec(pattern, null, flags, count), range, cursor);
    }

    internal ExResult ExecuteSubstitute(SubstituteSpec spec, string range, CursorPosition cursor)
    {
        var flags = spec.Flags;
        if (flags.StartsWith('&')) flags = _lastFlags.Replace("&", "") + flags[1..];

        string pattern;
        string replacementText;
        bool repeat = spec.Replacement == null;
        if (repeat)
        {
            // :s / :& — 前回の置換を繰り返す（:~ は検索パターンで）
            if (LastReplacement == null || string.IsNullOrEmpty(LastPattern))
                return new ExResult(false, "E35: No previous regular expression");
            pattern = spec.Pattern ?? LastPattern;
            replacementText = LastReplacement;
        }
        else
        {
            pattern = string.IsNullOrEmpty(spec.Pattern) ? getLastSearchPattern() : spec.Pattern!;
            replacementText = spec.Replacement!;
        }
        if (string.IsNullOrEmpty(pattern))
            return new ExResult(false, "E35: No previous regular expression");

        bool ignoreCase = flags.Contains('i') || (!flags.Contains('I') && options.IgnoreCase);
        bool smartCase = !flags.Contains('i') && !flags.Contains('I') && options.SmartCase;
        var regex = RangeResolver.TryBuildRegex(pattern, ignoreCase, out var patternError, smartCase, LastReplacement);
        if (regex == null) return new ExResult(false, patternError);

        // 繰り返しでは ~ は展開済みなので、もう一度展開しない
        var replacement = repeat
            ? new VimReplacement(EscapeTilde(replacementText), null, evaluate: Evaluate)
            : new VimReplacement(replacementText, LastReplacement, evaluate: Evaluate);

        LastPattern = pattern;
        LastReplacement = repeat ? replacementText : replacement.Expanded;
        _lastFlags = flags;
        addSearchHistory(pattern);

        var buf = bufferManager.Current.Text;
        if (!rangeResolver.TryResolve(range, cursor, out var startLine, out var endLine, out var rangeError, out _))
            return new ExResult(false, rangeError);
        if (spec.Count > 0)
        {
            startLine = endLine;
            endLine = Math.Min(buf.LineCount - 1, startLine + spec.Count - 1);
        }

        bool global = flags.Contains('g');
        bool reportOnly = flags.Contains('n');
        bool noError = flags.Contains('e');

        if (flags.Contains('c') && !reportOnly)
        {
            var session = new SubstituteConfirmSession(buf, regex, replacement, global, startLine, endLine, pattern);
            if (!session.MoveNext())
                return noError ? new ExResult(true) : new ExResult(false, $"E486: Pattern not found: {pattern}");
            return new ExResult(true) { Continuation = session };
        }

        int matches = 0, changedLines = 0, lastChanged = -1;
        for (int l = startLine; l <= endLine && l < buf.LineCount; l++)
        {
            var line = buf.GetLine(l);
            if (reportOnly)
            {
                int n = global ? regex.Matches(line).Count : (regex.IsMatch(line) ? 1 : 0);
                matches += n;
                if (n > 0) changedLines++;
                continue;
            }
            int lineMatches = 0;
            var newLine = regex.Replace(line, m => { lineMatches++; return replacement.Expand(m); }, global ? -1 : 1);
            if (lineMatches == 0) continue;
            matches += lineMatches;
            changedLines++;
            int added = ReplaceLineWithBreaks(buf, l, newLine);
            lastChanged = l + added;
            l += added;
            endLine += added;
        }

        if (matches == 0)
            return noError ? new ExResult(true) : new ExResult(false, $"E486: Pattern not found: {pattern}");
        if (reportOnly)
            return new ExResult(true, $"{matches} match(es) on {changedLines} line(s)");

        return new ExResult(true, $"{matches} substitution(s) made", TextModified: true)
        {
            Cursor = new CursorPosition(lastChanged, FirstNonBlank(buf.GetLine(lastChanged))),
        };
    }

    private static string EscapeTilde(string s) => s.Replace("~", "\\~");

    /// <summary>置換結果に改行（\r）があれば行を分ける。増えた行数を返す。</summary>
    internal static int ReplaceLineWithBreaks(TextBuffer buf, int line, string newText)
    {
        if (!newText.Contains('\n'))
        {
            buf.ReplaceLine(line, newText);
            return 0;
        }
        var parts = newText.Split('\n');
        buf.ReplaceLine(line, parts[0]);
        buf.InsertLines(line, parts[1..]);
        return parts.Length - 1;
    }

    internal static int FirstNonBlank(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] is ' ' or '\t') i++;
        return i < line.Length ? i : 0;
    }

    // ── :g ──────────────────────────────────────────────────────────────

    private static bool IsGlobalCommand(string cmd, out bool inverse, out string rest)
    {
        inverse = false;
        rest = "";
        if (cmd.StartsWith("global!", StringComparison.Ordinal))      { inverse = true;  rest = cmd[7..]; return true; }
        if (cmd.StartsWith("global", StringComparison.Ordinal))        { inverse = false; rest = cmd[6..]; return true; }
        if (cmd.StartsWith("vglobal", StringComparison.Ordinal))       { inverse = true;  rest = cmd[7..]; return true; }
        if (cmd.Length >= 2 && cmd[0] == 'g' && cmd[1] == '!')        { inverse = true;  rest = cmd[2..]; return true; }
        if (cmd.Length >= 2 && cmd[0] == 'g' && IsDelimiter(cmd[1]))  { inverse = false; rest = cmd[1..]; return true; }
        if (cmd.Length >= 2 && cmd[0] == 'v' && IsDelimiter(cmd[1]))  { inverse = true;  rest = cmd[1..]; return true; }
        return false;
    }

    private static readonly HashSet<string> PrintCommands =
        new(StringComparer.Ordinal) { "p", "print", "#", "nu", "number", "l", "list", "P", "Print" };

    private ExResult ExecuteGlobal(string rest, bool inverse, string range, CursorPosition cursor)
    {
        rest = rest.TrimStart();
        if (rest.Length == 0 || !IsDelimiter(rest[0]))
            return new ExResult(false, "E148: Regular expression missing from global");

        char delim = rest[0];
        int i = 1;
        string pattern = ReadUntil(rest, ref i, delim, unescapeDelimiter: false);
        if (delim != '/') pattern = pattern.Replace("\\" + delim, delim.ToString());
        string subCmd = i < rest.Length ? rest[(i + 1)..].Trim() : "";
        if (string.IsNullOrEmpty(subCmd)) subCmd = "p";
        if (string.IsNullOrEmpty(pattern)) pattern = getLastSearchPattern();
        if (string.IsNullOrEmpty(pattern)) return new ExResult(false, "E35: No previous regular expression");

        var regex = RangeResolver.TryBuildRegex(pattern, options.IgnoreCase, out var patternError, options.SmartCase);
        if (regex == null) return new ExResult(false, patternError);
        addSearchHistory(pattern);

        var buf = bufferManager.Current.Text;
        int startLine = 0, endLine = buf.LineCount - 1;
        // :g defaults to whole file; only restrict when an explicit range was given
        if (!string.IsNullOrEmpty(range) &&
            !rangeResolver.TryResolve(range, cursor, out startLine, out endLine, out var rangeError, out _))
            return new ExResult(false, rangeError);

        var matchingLines = new List<int>();
        for (int l = startLine; l <= endLine && l < buf.LineCount; l++)
        {
            bool matches = regex.IsMatch(buf.GetLine(l));
            if (matches != inverse)
                matchingLines.Add(l);
        }

        if (matchingLines.Count == 0)
            return new ExResult(false, $"Pattern not found: {pattern}");

        // ── delete（速い道：まとめて消す） ───────────────────────────────────
        if (subCmd is "d" or "delete" or "d!" or "delete!")
        {
            for (int k = matchingLines.Count - 1; k >= 0; )
            {
                int hi = k;
                while (k > 0 && matchingLines[k - 1] == matchingLines[k] - 1) k--;
                buf.DeleteLines(matchingLines[k], matchingLines[hi]);
                k--;
            }
            int after = Math.Clamp(matchingLines[^1] - matchingLines.Count + 1, 0, Math.Max(0, buf.LineCount - 1));
            return new ExResult(true, $"{matchingLines.Count} line(s) deleted", TextModified: true)
            {
                Cursor = new CursorPosition(after, FirstNonBlank(buf.GetLine(after))),
            };
        }

        // ── print ────────────────────────────────────────────────────────────
        if (PrintCommands.Contains(subCmd))
        {
            bool numbered = subCmd is "#" or "nu" or "number";
            var lines = matchingLines.Select(l => numbered ? $"{l + 1,3} {buf.GetLine(l)}" : buf.GetLine(l));
            return new ExResult(true, string.Join("\n", lines))
            {
                Cursor = new CursorPosition(matchingLines[^1], FirstNonBlank(buf.GetLine(matchingLines[^1]))),
            };
        }

        return ExecuteGlobalCommand(matchingLines, subCmd, buf);
    }

    // 印を付けた行ごとに subCmd を実行する。前の実行で行が増減したら残りの印をずらし、消えた行は飛ばす。
    private ExResult ExecuteGlobalCommand(List<int> marked, string subCmd, TextBuffer buf)
    {
        var execute = NestedExecute;
        bool isSubstitute = TryParseSubstitute(subCmd, out var subSpec, out _);
        int totalSubs = 0;
        bool modified = false;
        int lastLine = marked[0];
        var messages = new List<string>();
        var pending = new List<int>(marked);

        for (int k = 0; k < pending.Count; k++)
        {
            int line = pending[k];
            if (line < 0 || line >= buf.LineCount) continue;
            var before = buf.Snapshot();
            var cursor = new CursorPosition(line, 0);
            ExResult res;
            if (execute != null) res = execute(subCmd, cursor);
            else if (isSubstitute) res = ExecuteSubstitute(subSpec!, "", cursor);
            else return new ExResult(false, $"Not supported in :global: {subCmd}");

            if (!res.Success)
            {
                if (isSubstitute && res.Message?.StartsWith("E486", StringComparison.Ordinal) == true)
                    continue;   // その行に一致が無いだけ
                return new ExResult(false, res.Message, TextModified: modified);
            }
            if (isSubstitute && res.TextModified) totalSubs++;
            if (!isSubstitute && res.Message is { Length: > 0 } msg) messages.Add(msg);
            modified |= res.TextModified;
            lastLine = res.Cursor?.Line ?? line;

            if (!ReferenceEquals(bufferManager.Current.Text, buf)) break;   // 別のバッファへ移った
            ShiftPending(pending, k + 1, before, buf.Snapshot());
        }

        lastLine = Math.Clamp(lastLine, 0, Math.Max(0, buf.LineCount - 1));
        var message = isSubstitute
            ? (totalSubs > 0 ? $"{totalSubs} substitution(s) made" : "No matches")
            : messages.Count > 0 ? string.Join("\n", messages) : null;
        return new ExResult(true, message, TextModified: true)
        {
            Cursor = new CursorPosition(lastLine, FirstNonBlank(buf.GetLine(lastLine))),
        };
    }

    // 変化した区間（前後の共通部分を除いた所）から、残りの印を付け直す。行数が変わらない書き換えなら印はそのまま。
    private static void ShiftPending(List<int> pending, int from, string[] before, string[] after)
    {
        int delta = after.Length - before.Length;
        if (delta == 0) return;
        int max = Math.Min(before.Length, after.Length);
        int prefix = 0;
        while (prefix < max && before[prefix] == after[prefix]) prefix++;
        int suffix = 0;
        while (suffix < max - prefix && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix]) suffix++;
        int changedEndOld = before.Length - suffix;   // 古い [prefix, changedEndOld) が置き換わった
        for (int k = from; k < pending.Count; k++)
        {
            int l = pending[k];
            if (l < prefix) continue;
            pending[k] = l >= changedEndOld ? l + delta : -1;
        }
    }

    private ExResult ExecuteSort(string cmd, string range, CursorPosition cursor)
    {
        // Extract "!" from the command verb itself (like :grep! does), not from the flag list
        var arg = cmd.Length > 4 ? cmd[4..].TrimStart() : "";
        bool reverse = arg.StartsWith('!');
        if (reverse) arg = arg[1..].TrimStart();

        bool ignoreCase = false, numeric = false, sortOnMatch = false, unique = false;
        while (arg.Length > 0 && arg[0] is 'i' or 'n' or 'r' or 'u')
        {
            switch (arg[0])
            {
                case 'i': ignoreCase = true; break;
                case 'n': numeric = true; break;
                case 'r': sortOnMatch = true; break;
                case 'u': unique = true; break;
            }
            arg = arg[1..].TrimStart();
        }

        System.Text.RegularExpressions.Regex? keyRegex = null;
        if (arg.StartsWith('/'))
        {
            var closeSlash = arg.IndexOf('/', 1);
            var pat = closeSlash > 0 ? arg[1..closeSlash] : arg[1..];
            if (!string.IsNullOrEmpty(pat))
            {
                keyRegex = RangeResolver.TryBuildRegex(pat, ignoreCase, out var patErr, smartCase: false);
                if (keyRegex == null) return new ExResult(false, patErr);
            }
        }

        var buf = bufferManager.Current.Text;
        int startLine = 0, endLine = buf.LineCount - 1;
        if (!string.IsNullOrEmpty(range))
            rangeResolver.ResolveRange(range, cursor, buf.LineCount, ref startLine, ref endLine);
        if (startLine > endLine) return new ExResult(false, "Invalid range");

        // GetLines clamps indices internally
        var lines = buf.GetLines(startLine, endLine);

        string SortKey(string line)
        {
            if (keyRegex == null) return line;
            var m = keyRegex.Match(line);
            if (!m.Success) return "";
            return sortOnMatch ? m.Value : line[(m.Index + m.Length)..];
        }

        long NumKey(string line) { var m = NumericSortRegex.Match(SortKey(line)); return m.Success ? long.Parse(m.Value) : 0L; }

        string[] result;
        if (numeric)
        {
            result = reverse
                ? [.. lines.OrderByDescending(NumKey)]
                : [.. lines.OrderBy(NumKey)];
        }
        else
        {
            var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            result = reverse
                ? [.. lines.OrderByDescending(SortKey, comparer)]
                : [.. lines.OrderBy(SortKey, comparer)];
        }

        if (unique)
        {
            var keyComparer = ignoreCase && !numeric ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var deduped = new List<string>(result.Length);
            string? prevKey = null;
            for (int i = 0; i < result.Length; i++)
            {
                var key = numeric ? NumKey(result[i]).ToString() : SortKey(result[i]);
                if (i > 0 && keyComparer.Equals(key, prevKey))
                    continue;
                deduped.Add(result[i]);
                prevKey = key;
            }
            result = [.. deduped];
        }

        for (int i = 0; i < result.Length; i++)
            buf.ReplaceLine(startLine + i, result[i]);
        if (result.Length < lines.Length)
            buf.DeleteLines(startLine + result.Length, endLine);

        return new ExResult(true, $"{result.Length} line(s) sorted", TextModified: true);
    }

    private ExResult ExecuteRetab(string cmd, string range, CursorPosition cursor)
    {
        // retab[!] [N]: convert tabs<->spaces
        // retab  → expand tabs to spaces using tabstop
        // retab! → compress spaces to tabs where possible
        bool toTabs = cmd.StartsWith("retab!");
        string rest = cmd[(toTabs ? 6 : 5)..].Trim();
        int tabWidth = rest.Length > 0 && int.TryParse(rest, out int n) && n > 0 ? n : options.TabStop;

        var buf = bufferManager.Current.Text;
        int startLine = 0, endLine = buf.LineCount - 1;
        // 範囲なしはファイル全体（Vim の :retab と同じ）
        if (!string.IsNullOrEmpty(range))
            rangeResolver.ResolveRange(range, cursor, buf.LineCount, ref startLine, ref endLine);

        for (int i = startLine; i <= endLine; i++)
        {
            var line = buf.GetLine(i);
            string newLine;
            if (toTabs)
            {
                // Replace runs of spaces with tabs
                var sb = new System.Text.StringBuilder();
                int col = 0;
                int j = 0;
                while (j < line.Length)
                {
                    if (line[j] == ' ')
                    {
                        int spaceStart = j;
                        while (j < line.Length && line[j] == ' ') { j++; col++; }
                        int spaces = j - spaceStart;
                        int tabs = spaces / tabWidth;
                        int rem = spaces % tabWidth;
                        sb.Append('\t', tabs);
                        sb.Append(' ', rem);
                    }
                    else if (line[j] == '\t')
                    {
                        sb.Append('\t');
                        col = (col / tabWidth + 1) * tabWidth;
                        j++;
                    }
                    else
                    {
                        sb.Append(line[j]);
                        col++;
                        j++;
                    }
                }
                newLine = sb.ToString();
            }
            else
            {
                // Expand tabs to spaces
                var sb = new System.Text.StringBuilder();
                int col = 0;
                foreach (char ch in line)
                {
                    if (ch == '\t')
                    {
                        int spaces = tabWidth - (col % tabWidth);
                        sb.Append(' ', spaces);
                        col += spaces;
                    }
                    else
                    {
                        sb.Append(ch);
                        col++;
                    }
                }
                newLine = sb.ToString();
            }
            buf.ReplaceLine(i, newLine);
        }

        int count = endLine - startLine + 1;
        return new ExResult(true, $"Retabbed {count} line(s)", TextModified: true);
    }
}
