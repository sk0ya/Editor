using System.Text.RegularExpressions;
using Editor.Core.Models;

namespace Editor.Core.Engine.ExCommands;

/// <summary>
/// quickfix / location list の、次・前・N 番目以外の操作：:cfirst :clast :crewind :cnfile :cpfile :colder :cnewer
/// :cdo :cfdo と l 版（:lfirst … :ldo :lfdo）、:lvimgrep / :lgrep。一覧はホストが持つのでイベントで頼む。
/// </summary>
internal static class ListCommands
{
    private static readonly Regex Verb = new(
        @"^(?<l>[cl])(?<verb>first|fir|rewind|r|last|la|nfile|nf|Nfile|NF|pfile|pf|older|ol|newer|new|do|fdo)(?<bang>!)?(?=$|\s|\d)",
        RegexOptions.Compiled);

    public static bool TryHandle(string cmd, string range, out ExResult result)
    {
        result = default!;

        // :lvimgrep /pat/ [file]  :lgrep pat — 今のファイルの中だけを location list へ
        var grep = Regex.Match(cmd, @"^l(?:vimgrep|vim|grep)!?\s+(?<arg>.+)$");
        if (grep.Success)
        {
            var arg = grep.Groups["arg"].Value.Trim();
            var pattern = arg;
            if (arg.Length >= 2 && SubstituteCommands.IsDelimiter(arg[0]))
            {
                int close = arg.IndexOf(arg[0], 1);
                pattern = close > 0 ? arg[1..close] : arg[1..];
            }
            result = new ExResult(true, null, new ListCommandRequestedEvent(true, ListCommandKind.Grep, 1, pattern));
            return true;
        }

        var m = Verb.Match(cmd);
        if (!m.Success) return false;
        bool location = m.Groups["l"].Value == "l";
        var verb = m.Groups["verb"].Value;
        var arg2 = cmd[m.Length..].Trim();
        int count = int.TryParse(arg2, out var n) && n > 0 ? n : int.TryParse(range, out var r) && r > 0 ? r : 1;

        ListCommandKind? kind = verb switch
        {
            "first" or "fir" or "rewind" or "r" => ListCommandKind.First,
            "last" or "la" => ListCommandKind.Last,
            "nfile" or "nf" => ListCommandKind.NextFile,
            "Nfile" or "NF" or "pfile" or "pf" => ListCommandKind.PreviousFile,
            "older" or "ol" => ListCommandKind.Older,
            "newer" or "new" => ListCommandKind.Newer,
            "do" => ListCommandKind.Do,
            "fdo" => ListCommandKind.FileDo,
            _ => null,
        };
        if (kind == null) return false;

        if (kind is ListCommandKind.Do or ListCommandKind.FileDo)
        {
            if (arg2.Length == 0) { result = new ExResult(false, "E471: Argument required"); return true; }
            result = new ExResult(true, null, new ListCommandRequestedEvent(location, kind.Value, 1, arg2));
            return true;
        }
        // :cfirst N / :clast N は N 番目へ
        if (kind is ListCommandKind.First or ListCommandKind.Last && int.TryParse(arg2, out var nth) && nth > 0)
        {
            result = new ExResult(true, null, location ? new LocationListGotoEvent(nth - 1) : new QuickfixGotoEvent(nth - 1));
            return true;
        }
        result = new ExResult(true, null, new ListCommandRequestedEvent(location, kind.Value, count));
        return true;
    }
}
