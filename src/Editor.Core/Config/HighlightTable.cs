using System.Text;
using System.Text.RegularExpressions;

namespace Editor.Core.Config;

/// <summary>One :highlight group's GUI attributes. Colours are "#RRGGBB" or a colour name; null = not set.</summary>
public sealed record HighlightSpec(string? Foreground, string? Background, string? Gui, string? LinkTo);

/// <summary>
/// :highlight の表。グループ名 → 前景・背景・gui 属性・link。エディタ（コントロール）がこれを読んで
/// テーマの該当する色を上書きする。対応するグループは <see cref="KnownGroups"/>。
/// </summary>
public sealed class HighlightTable
{
    private readonly Dictionary<string, HighlightSpec> _groups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Groups the editor can recolour (others are stored and listed, but have no effect).</summary>
    public static IReadOnlyList<string> KnownGroups { get; } =
    [
        "Normal", "Cursor", "CursorLine", "CursorLineNr", "LineNr", "Visual", "Search", "IncSearch", "CurSearch",
        "MatchParen", "ColorColumn", "NonText", "SpecialKey", "Whitespace", "StatusLine", "Comment", "String",
        "Constant", "Number", "Keyword", "Statement", "Conditional", "Repeat", "PreProc", "Include", "Define",
        "Type", "StorageClass", "Structure", "Function", "Identifier", "Special", "Underlined", "Directory",
        "Error", "ErrorMsg", "WarningMsg", "DiagnosticError", "DiagnosticWarn", "DiagnosticInfo", "DiagnosticHint",
        "DiffAdd", "DiffDelete", "DiffChange", "DiffText",
    ];

    public IReadOnlyDictionary<string, HighlightSpec> Groups => _groups;

    /// <summary>Raised with the group name ("" = everything) after a change.</summary>
    public event Action<string>? Changed;

    /// <summary>The effective spec after following links (null when the group was never set).</summary>
    public HighlightSpec? Resolve(string group)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (_groups.TryGetValue(group, out var spec))
        {
            if (spec.LinkTo == null) return spec;
            if (!seen.Add(group)) return null;
            group = spec.LinkTo;
        }
        return null;
    }

    /// <summary>
    /// Runs the argument part of :highlight (everything after the command name). Returns a message to
    /// show (listing) or null; <paramref name="error"/> is set on a bad argument.
    /// </summary>
    public string? Execute(string args, bool bang, out string? error, out string? changedGroup)
    {
        error = null;
        changedGroup = null;
        args = args.Trim();
        if (args.StartsWith("default ", StringComparison.OrdinalIgnoreCase)) args = args[8..].Trim();

        if (args.Length == 0) return Format(null);

        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts[0].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length == 1) _groups.Clear();
            else foreach (var g in parts.Skip(1)) _groups.Remove(g);
            changedGroup = parts.Length == 1 ? "" : parts[1];
            Changed?.Invoke(changedGroup);
            return null;
        }
        if (parts[0].Equals("link", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length != 3) { error = "E412: Not enough arguments: \":highlight link\""; return null; }
            if (parts[2].Equals("NONE", StringComparison.OrdinalIgnoreCase)) _groups.Remove(parts[1]);
            else _groups[parts[1]] = new HighlightSpec(null, null, null, parts[2]);
            changedGroup = parts[1];
            Changed?.Invoke(changedGroup);
            return null;
        }

        var group = parts[0];
        if (parts.Length == 1) return Format(group);

        _groups.TryGetValue(group, out var current);
        if (bang || current?.LinkTo != null) current = null;
        string? fg = current?.Foreground, bg = current?.Background, gui = current?.Gui;
        foreach (var kv in parts.Skip(1))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) { error = $"E416: Missing equal sign: {kv}"; return null; }
            var key = kv[..eq].ToLowerInvariant();
            var value = kv[(eq + 1)..].Trim('\'', '"');
            bool none = value.Equals("NONE", StringComparison.OrdinalIgnoreCase);
            switch (key)
            {
                case "guifg":
                    if (!none && !IsColour(value)) { error = $"E254: Cannot allocate color {value}"; return null; }
                    fg = none ? null : value;
                    break;
                case "guibg":
                    if (!none && !IsColour(value)) { error = $"E254: Cannot allocate color {value}"; return null; }
                    bg = none ? null : value;
                    break;
                case "gui":
                    gui = none ? null : value;
                    break;
                case "ctermfg" or "ctermbg" or "cterm" or "term" or "guisp" or "font" or "start" or "stop":
                    break;   // 端末用・未対応の属性は受け付けるだけ
                default:
                    error = $"E423: Illegal argument: {kv}";
                    return null;
            }
        }
        _groups[group] = new HighlightSpec(fg, bg, gui, null);
        changedGroup = group;
        Changed?.Invoke(group);
        return null;
    }

    private static readonly Regex Hex = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    private static bool IsColour(string value) =>
        Hex.IsMatch(value) || Regex.IsMatch(value, "^[A-Za-z]+$");

    private string Format(string? only)
    {
        var sb = new StringBuilder();
        foreach (var (name, spec) in _groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (only != null && !name.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"{name,-16} xxx ");
            if (spec.LinkTo != null) { sb.Append($"links to {spec.LinkTo}"); continue; }
            if (spec.Gui != null) sb.Append($"gui={spec.Gui} ");
            if (spec.Foreground != null) sb.Append($"guifg={spec.Foreground} ");
            if (spec.Background != null) sb.Append($"guibg={spec.Background}");
        }
        if (sb.Length == 0) return only == null ? "(既定のテーマのまま：上書きした色はありません)" : $"{only,-16} xxx cleared";
        return sb.ToString().TrimEnd();
    }
}
