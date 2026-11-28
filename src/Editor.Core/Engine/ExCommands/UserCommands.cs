using System.Text;
using System.Text.RegularExpressions;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// :command / :delcommand / :comclear と、定義したコマンドの呼び出し。
/// 置き換え：&lt;args&gt; &lt;q-args&gt; &lt;f-args&gt; &lt;bang&gt; &lt;line1&gt; &lt;line2&gt; &lt;count&gt; &lt;range&gt; &lt;reg&gt; &lt;lt&gt;。
/// </summary>
public class UserCommands
{
    public sealed record Definition(string Name, string Nargs, string? RangeSpec, bool Bang, bool Register, string Replacement);

    private readonly Dictionary<string, Definition> _commands = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Definition> Commands => _commands;

    public bool TryHandleDefinition(string cmd, out ExResult result)
    {
        result = default!;
        if (cmd is "comc" or "comclear")
        {
            _commands.Clear();
            result = new ExResult(true);
            return true;
        }
        var del = Regex.Match(cmd, @"^delc(?:ommand)?\s+(?<name>\S+)$");
        if (del.Success)
        {
            result = _commands.Remove(del.Groups["name"].Value)
                ? new ExResult(true)
                : new ExResult(false, $"E184: No such user-defined command: {del.Groups["name"].Value}");
            return true;
        }

        var m = Regex.Match(cmd, @"^com(?:mand)?(?<bang>!)?(?:\s+(?<rest>.*))?$");
        if (!m.Success) return false;
        // :com だけ・:command Name だけなら一覧
        var rest = m.Groups["rest"].Value.Trim();
        bool overwrite = m.Groups["bang"].Success;
        var attrs = new List<string>();
        while (rest.StartsWith('-'))
        {
            int sp = rest.IndexOf(' ');
            attrs.Add(sp < 0 ? rest : rest[..sp]);
            rest = sp < 0 ? "" : rest[(sp + 1)..].TrimStart();
        }
        if (rest.Length == 0 || !rest.Contains(' '))
        {
            result = new ExResult(true, Format(rest));
            return true;
        }
        int space = rest.IndexOf(' ');
        var name = rest[..space];
        var replacement = rest[(space + 1)..].Trim();
        if (!char.IsUpper(name[0]) || !name.All(char.IsLetterOrDigit))
        {
            result = new ExResult(false, "E183: User defined commands must start with an uppercase letter");
            return true;
        }
        if (!overwrite && _commands.ContainsKey(name))
        {
            result = new ExResult(false, $"E174: Command already exists: add ! to replace it: {name}");
            return true;
        }

        string nargs = "0";
        string? rangeSpec = null;
        bool bang = false, register = false;
        foreach (var a in attrs)
        {
            if (a.StartsWith("-nargs=", StringComparison.Ordinal)) nargs = a[7..];
            else if (a == "-range") rangeSpec = ".";
            else if (a.StartsWith("-range=", StringComparison.Ordinal)) rangeSpec = a[7..];
            else if (a == "-count" || a.StartsWith("-count=", StringComparison.Ordinal)) rangeSpec = "count";
            else if (a == "-bang") bang = true;
            else if (a == "-register") register = true;
            // -complete= -bar -buffer -keepscript は受け付けるだけ
        }
        _commands[name] = new Definition(name, nargs, rangeSpec, bang, register, replacement);
        result = new ExResult(true);
        return true;
    }

    private string Format(string prefix)
    {
        var list = _commands.Values.Where(d => d.Name.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(d => d.Name).ToList();
        if (list.Count == 0) return "No user-defined commands found";
        var sb = new StringBuilder("    Name              Args Address Definition");
        foreach (var d in list)
            sb.Append('\n').Append($"{(d.Bang ? "!" : " ")}   {d.Name,-17} {d.Nargs,-4} {d.RangeSpec ?? "",-7} {d.Replacement}");
        return sb.ToString();
    }

    /// <summary>
    /// cmd がユーザー定義コマンドの呼び出しなら、置き換えた Ex 行を返す。範囲は (line1, line2) 1 始まり。
    /// </summary>
    public bool TryExpand(string cmd, string range, int line1, int line2, bool hasRange, out string? expanded, out string? error)
    {
        expanded = null;
        error = null;
        var m = Regex.Match(cmd, @"^(?<name>[A-Z][A-Za-z0-9]*)(?<bang>!)?(?:\s+(?<args>.*))?$");
        if (!m.Success) return false;
        var name = m.Groups["name"].Value;
        if (!_commands.TryGetValue(name, out var def))
        {
            // 一意な前方一致も許す（Vim と同じ）
            var matches = _commands.Keys.Where(k => k.StartsWith(name, StringComparison.Ordinal)).ToList();
            if (matches.Count != 1) return false;
            def = _commands[matches[0]];
        }
        var args = m.Groups["args"].Value.Trim();
        bool bang = m.Groups["bang"].Success;
        if (bang && !def.Bang) { error = "E477: No ! allowed"; return true; }
        if (hasRange && def.RangeSpec == null) { error = "E481: No range allowed"; return true; }
        switch (def.Nargs)
        {
            case "0" when args.Length > 0: error = "E488: Trailing characters"; return true;
            case "1" when args.Length == 0:
            case "+" when args.Length == 0: error = "E471: Argument required"; return true;
        }

        string reg = "";
        if (def.Register && args.Length > 0 && !char.IsDigit(args[0]) && (args.Length == 1 || args[1] == ' '))
        {
            reg = args[..1];
            args = args[1..].Trim();
        }

        var fargs = string.Join(",", SplitFArgs(args).Select(a => "'" + a.Replace("'", "''") + "'"));
        var sb = new StringBuilder();
        var text = def.Replacement;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '<') { sb.Append(text[i]); continue; }
            int close = text.IndexOf('>', i);
            if (close < 0) { sb.Append(text[i..]); break; }
            var token = text[(i + 1)..close].ToLowerInvariant();
            string? value = token switch
            {
                "args" => args,
                "q-args" => "\"" + args.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                "f-args" => fargs,
                "bang" => bang ? "!" : "",
                "line1" => line1.ToString(),
                "line2" => line2.ToString(),
                "count" => hasRange ? line2.ToString() : "0",
                "range" => hasRange ? (line1 == line2 ? "1" : "2") : "0",
                "reg" or "register" => reg,
                "lt" => "<",
                _ => null,
            };
            if (value == null) { sb.Append('<'); continue; }
            sb.Append(value);
            i = close;
        }
        // 範囲付きで呼ばれたら、置き換えた行の頭へ範囲を付け直す（-range のコマンドは <line1>,<line2> を使うのが普通）
        expanded = sb.ToString();
        _ = range;
        return true;
    }

    private static IEnumerable<string> SplitFArgs(string args)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == '\\' && i + 1 < args.Length && args[i + 1] is ' ' or '\\') { sb.Append(args[i + 1]); i++; continue; }
            if (char.IsWhiteSpace(args[i]))
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(args[i]);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
