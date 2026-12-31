using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Marks;
using Editor.Core.Models;
using Editor.Core.Registers;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// 行を相手にする Ex コマンド：:d :y :pu :j :&gt; :&lt; :p :# :nu :l :k :mark :m :t :co :=。
/// どれも [range] と（Vim と同じく）末尾の [count] を取る。
/// </summary>
internal class LineEditCommands(
    BufferManager bufferManager,
    VimOptions options,
    MarkManager markManager,
    RegisterManager? registerManager,
    RangeResolver rangeResolver)
{
    public bool TryHandle(string cmd, string range, CursorPosition cursor, out ExResult result)
    {
        result = default!;

        // :[range]d[elete] [x] [count]
        if (TryVerb(cmd, ["delete", "d"], out var rest, allowGlued: true))
        {
            result = Delete(rest, range, cursor);
            return true;
        }

        // :[range]y[ank] [x] [count]
        if (TryVerb(cmd, ["yank", "ya", "y"], out rest, allowGlued: true))
        {
            result = Yank(rest, range, cursor);
            return true;
        }

        // :[line]pu[t][!] [x]
        if (TryVerb(cmd, ["put", "pu"], out rest, allowBang: true, allowGlued: true))
        {
            bool above = rest.StartsWith('!');
            if (above) rest = rest[1..].Trim();
            result = Put(rest, range, cursor, above);
            return true;
        }

        // :[range]j[oin][!] [count]
        if (TryVerb(cmd, ["join", "j"], out rest, allowBang: true))
        {
            bool keepSpaces = rest.StartsWith('!');
            if (keepSpaces) rest = rest[1..].Trim();
            result = Join(rest, range, cursor, keepSpaces);
            return true;
        }

        // :[range]> [count]  :[range]>>> …  :[range]< [count]
        if (cmd.Length > 0 && cmd[0] is '>' or '<')
        {
            result = Shift(cmd, range, cursor);
            return true;
        }

        // :[range]p[rint] :P :l[ist] :nu[mber] :# [count]
        if (TryVerb(cmd, ["print", "p", "Print", "P", "list", "l", "number", "nu", "#"], out rest, out var printVerb))
        {
            result = Print(printVerb, rest, range, cursor);
            return true;
        }

        // :[range]k{a-z} / :[range]ma[rk] {a-z}
        if (TryVerb(cmd, ["mark", "ma"], out rest))
        {
            result = Mark(rest, range, cursor);
            return true;
        }
        if (cmd.Length == 2 && cmd[0] == 'k' && (char.IsLetter(cmd[1]) || cmd[1] is '\'' or '`'))
        {
            result = Mark(cmd[1..], range, cursor);
            return true;
        }
        if (cmd.Length >= 3 && cmd[0] == 'k' && cmd[1] == ' ')
        {
            result = Mark(cmd[2..].Trim(), range, cursor);
            return true;
        }

        // :[range]m[ove] {address}  :[range]t {address}  :[range]co[py] {address}
        if (TryVerb(cmd, ["move", "m"], out rest, allowGlued: true, gluedAddress: true))
        {
            result = Move(rest, range, cursor);
            return true;
        }
        if (TryVerb(cmd, ["copy", "co", "t"], out rest, allowGlued: true, gluedAddress: true))
        {
            result = Copy(rest, range, cursor);
            return true;
        }

        // :[range]= — 行番号
        if (cmd == "=")
        {
            var buf = bufferManager.Current.Text;
            if (string.IsNullOrEmpty(range))
                result = new ExResult(true, buf.LineCount.ToString());
            else if (rangeResolver.TryResolve(range, cursor, out _, out var end, out var err, out _))
                result = new ExResult(true, (end + 1).ToString());
            else
                result = new ExResult(false, err);
            return true;
        }

        return false;
    }

    // 動詞の後ろ（空白か、glued なら記号・数字が直に続いてもよい）を rest に返す。
    private static bool TryVerb(string cmd, string[] verbs, out string rest, bool allowBang = false,
        bool allowGlued = false, bool gluedAddress = false)
        => TryVerb(cmd, verbs, out rest, out _, allowBang, allowGlued, gluedAddress);

    private static bool TryVerb(string cmd, string[] verbs, out string rest, out string matched, bool allowBang = false,
        bool allowGlued = false, bool gluedAddress = false)
    {
        foreach (var v in verbs)
        {
            if (!cmd.StartsWith(v, StringComparison.Ordinal)) continue;
            var after = cmd[v.Length..];
            if (after.Length == 0 || char.IsWhiteSpace(after[0]) || (allowBang && after[0] == '!') ||
                (allowGlued && !char.IsLetter(after[0])) || v == "#")
            {
                rest = after.Trim();
                matched = v;
                return true;
            }
        }
        rest = "";
        matched = "";
        return false;
    }

    // 「[x] [count]」— レジスタ名と回数
    private static void ParseRegisterAndCount(string rest, out char register, out int count, out string? error)
    {
        register = '"';
        count = 0;
        error = null;
        rest = rest.Trim();
        if (rest.Length > 0 && !char.IsDigit(rest[0]))
        {
            register = rest[0];
            rest = rest[1..].Trim();
        }
        if (rest.Length > 0 && (!int.TryParse(rest, out count) || count <= 0))
            error = rest.All(char.IsDigit) ? "E939: Positive count required" : $"E488: Trailing characters: {rest}";
    }

    private bool ResolveWithCount(string range, CursorPosition cursor, int count, out int start, out int end, out string? error)
    {
        if (!rangeResolver.TryResolve(range, cursor, out start, out end, out error, out _)) return false;
        if (count > 0)
        {
            start = end;
            end = Math.Min(bufferManager.Current.Text.LineCount - 1, start + count - 1);
        }
        return true;
    }

    private static int FirstNonBlank(string line) => SubstituteCommands.FirstNonBlank(line);

    // ── :d ──
    private ExResult Delete(string rest, string range, CursorPosition cursor)
    {
        ParseRegisterAndCount(rest, out var reg, out var count, out var error);
        if (error != null) return new ExResult(false, error);
        if (!ResolveWithCount(range, cursor, count, out var start, out var end, out error)) return new ExResult(false, error);
        var buf = bufferManager.Current.Text;
        var lines = buf.GetLines(start, end);
        registerManager?.SetDelete(reg, new Register(string.Join("\n", lines), RegisterType.Line));
        buf.DeleteLines(start, end);   // 全部消すと空行が 1 つ残る（Vim と同じ）
        int line = Math.Min(start, buf.LineCount - 1);
        return new ExResult(true, lines.Length > 2 ? $"{lines.Length} fewer lines" : null, TextModified: true)
        {
            Cursor = new CursorPosition(line, FirstNonBlank(buf.GetLine(line))),
        };
    }

    // ── :y ──
    private ExResult Yank(string rest, string range, CursorPosition cursor)
    {
        ParseRegisterAndCount(rest, out var reg, out var count, out var error);
        if (error != null) return new ExResult(false, error);
        if (!ResolveWithCount(range, cursor, count, out var start, out var end, out error)) return new ExResult(false, error);
        if (registerManager == null) return new ExResult(false, "No register manager available");
        var lines = bufferManager.Current.Text.GetLines(start, end);
        registerManager.SetYank(reg, new Register(string.Join("\n", lines), RegisterType.Line));
        return new ExResult(true, $"{lines.Length} line(s) yanked");
    }

    // ── :pu ──
    private ExResult Put(string rest, string range, CursorPosition cursor, bool above)
    {
        if (registerManager == null) return new ExResult(false, "No register manager available");
        char reg = rest.Length > 0 ? rest[0] : '"';
        var register = registerManager.Get(reg);
        if (string.IsNullOrEmpty(register.Text))
            return new ExResult(false, $"E353: Nothing in register {reg}");

        var buf = bufferManager.Current.Text;
        int line = cursor.Line;
        if (!string.IsNullOrEmpty(range))
        {
            if (range == "0") line = RangeResolver.BeforeFirstLine;
            else if (!rangeResolver.TryResolve(range, cursor, out _, out line, out var err, out _)) return new ExResult(false, err);
        }
        int after = above ? line - 1 : line;   // :put! は上へ
        var text = register.Text.EndsWith('\n') ? register.Text[..^1] : register.Text;
        var pasteLines = text.Replace("\r\n", "\n").Split('\n');
        buf.InsertLines(after, pasteLines);
        int last = after + pasteLines.Length;
        return new ExResult(true, null, null, TextModified: true)
        {
            Cursor = new CursorPosition(last, FirstNonBlank(buf.GetLine(last))),
        };
    }

    // ── :j ──
    private ExResult Join(string rest, string range, CursorPosition cursor, bool keepSpaces)
    {
        int count = 0;
        if (rest.Length > 0 && (!int.TryParse(rest, out count) || count <= 0))
            return new ExResult(false, $"E488: Trailing characters: {rest}");
        if (!rangeResolver.TryResolve(range, cursor, out var start, out var end, out var error, out var addressCount))
            return new ExResult(false, error);
        var buf = bufferManager.Current.Text;
        if (count > 0) { start = end; end = start + count - 1; }
        else if (addressCount < 2) end = start + 1;   // :j は次の行と（:5j も 5 と 6）
        end = Math.Min(end, buf.LineCount - 1);
        if (end <= start) return new ExResult(true);

        var sb = new System.Text.StringBuilder(buf.GetLine(start));
        int joinCol = 0;
        for (int l = start + 1; l <= end; l++)
        {
            var next = buf.GetLine(l);
            if (keepSpaces)
            {
                joinCol = sb.Length;
                sb.Append(next);
                continue;
            }
            // Vim と同じ：前の行末の空白を落とし、次の行頭の空白を落として 1 つ空ける（) で始まる・空行は空けない）
            while (sb.Length > 0 && sb[^1] is ' ' or '\t') sb.Length--;
            var trimmed = next.TrimStart(' ', '\t');
            joinCol = sb.Length;
            if (sb.Length > 0 && trimmed.Length > 0 && trimmed[0] != ')')
            {
                sb.Append(' ');
            }
            sb.Append(trimmed);
        }
        buf.ReplaceLine(start, sb.ToString());
        buf.DeleteLines(start + 1, end);
        return new ExResult(true, null, TextModified: true) { Cursor = new CursorPosition(start, joinCol) };
    }

    // ── :> :< ──
    private ExResult Shift(string cmd, string range, CursorPosition cursor)
    {
        char dir = cmd[0];
        int amount = 0;
        int i = 0;
        while (i < cmd.Length && cmd[i] == dir) { amount++; i++; }
        var rest = cmd[i..].Trim();
        int count = 0;
        if (rest.Length > 0 && (!int.TryParse(rest, out count) || count <= 0))
            return new ExResult(false, $"E488: Trailing characters: {rest}");
        if (!ResolveWithCount(range, cursor, count, out var start, out var end, out var error)) return new ExResult(false, error);

        var buf = bufferManager.Current.Text;
        int sw = options.ShiftWidth > 0 ? options.ShiftWidth : options.TabStop;
        for (int l = start; l <= end; l++)
        {
            var line = buf.GetLine(l);
            if (line.Length == 0) continue;
            int indent = 0, k = 0;
            while (k < line.Length && line[k] is ' ' or '\t')
            {
                indent = line[k] == '\t' ? (indent / options.TabStop + 1) * options.TabStop : indent + 1;
                k++;
            }
            int target = dir == '>' ? indent + sw * amount : Math.Max(0, indent - sw * amount);
            buf.ReplaceLine(l, MakeIndent(target) + line[k..]);
        }
        int lines = end - start + 1;
        return new ExResult(true, lines > 2 ? $"{lines} lines {dir}ed {amount} time{(amount == 1 ? "" : "s")}" : null, TextModified: true)
        {
            Cursor = new CursorPosition(end, FirstNonBlank(buf.GetLine(end))),
        };
    }

    private string MakeIndent(int width)
    {
        if (options.ExpandTab || options.TabStop <= 0) return new string(' ', width);
        return new string('\t', width / options.TabStop) + new string(' ', width % options.TabStop);
    }

    // ── :p :# :nu :l ──
    private ExResult Print(string verb, string rest, string range, CursorPosition cursor)
    {
        int count = 0;
        var flags = rest;
        var m = Regex.Match(rest, @"^(\d*)\s*([#lp]*)$");
        if (!m.Success) return new ExResult(false, $"E488: Trailing characters: {rest}");
        if (m.Groups[1].Value.Length > 0) count = int.Parse(m.Groups[1].Value);
        flags = m.Groups[2].Value;
        if (!ResolveWithCount(range, cursor, count, out var start, out var end, out var error)) return new ExResult(false, error);

        bool numbered = verb is "number" or "nu" or "#" || flags.Contains('#');
        bool list = verb is "list" or "l" || flags.Contains('l');
        var buf = bufferManager.Current.Text;
        var lines = new List<string>();
        for (int l = start; l <= end; l++)
        {
            var text = buf.GetLine(l);
            if (list) text = text.Replace("\t", "^I") + "$";
            lines.Add(numbered ? $"{l + 1,3} {text}" : text);
        }
        return new ExResult(true, string.Join("\n", lines))
        {
            Cursor = new CursorPosition(end, FirstNonBlank(buf.GetLine(end))),
        };
    }

    // ── :k :mark ──
    private ExResult Mark(string name, string range, CursorPosition cursor)
    {
        if (name.Length != 1) return new ExResult(false, name.Length == 0 ? "E471: Argument required" : "E191: Argument must be a letter or forward/backward quote");
        char c = name[0];
        if (!char.IsLetter(c) && c is not ('\'' or '`' or '[' or ']' or '<' or '>'))
            return new ExResult(false, "E191: Argument must be a letter or forward/backward quote");
        if (!rangeResolver.TryResolve(range, cursor, out _, out var line, out var error, out _)) return new ExResult(false, error);
        markManager.SetMark(c == '`' ? '\'' : c, new CursorPosition(line, 0));
        return new ExResult(true);
    }

    // ── :m :t ──
    private ExResult Move(string address, string range, CursorPosition cursor)
    {
        if (!rangeResolver.TryResolve(range, cursor, out var start, out var end, out var error, out _)) return new ExResult(false, error);
        if (!rangeResolver.TryResolveAddress(address, cursor, out var dest, out error))
            return new ExResult(false, error);
        if (address.Trim().Length == 0) return new ExResult(false, "E14: Invalid address");
        if (dest >= start && dest < end) return new ExResult(false, "E134: Cannot move a range of lines into itself");
        if (dest == end || dest == start - 1) return new ExResult(true);   // 動かない

        var buf = bufferManager.Current.Text;
        var lines = buf.GetLines(start, end);
        buf.DeleteLines(start, end);
        int adjusted = dest > end ? dest - lines.Length : dest;
        buf.InsertLines(adjusted, lines);
        int last = adjusted + lines.Length;
        return new ExResult(true, lines.Length > 2 ? $"{lines.Length} lines moved" : null, TextModified: true)
        {
            Cursor = new CursorPosition(last, FirstNonBlank(buf.GetLine(last))),
        };
    }

    private ExResult Copy(string address, string range, CursorPosition cursor)
    {
        if (!rangeResolver.TryResolve(range, cursor, out var start, out var end, out var error, out _)) return new ExResult(false, error);
        if (address.Trim().Length == 0) return new ExResult(false, "E14: Invalid address");
        if (!rangeResolver.TryResolveAddress(address, cursor, out var dest, out error))
            return new ExResult(false, error);
        var buf = bufferManager.Current.Text;
        var lines = buf.GetLines(start, end);
        buf.InsertLines(dest, lines);
        int last = dest + lines.Length;
        return new ExResult(true, lines.Length > 2 ? $"{lines.Length} more lines" : null, TextModified: true)
        {
            Cursor = new CursorPosition(last, FirstNonBlank(buf.GetLine(last))),
        };
    }
}
