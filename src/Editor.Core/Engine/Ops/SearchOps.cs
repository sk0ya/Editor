using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Engine.ExCommands;
using Editor.Core.Marks;
using Editor.Core.Models;

namespace Editor.Core.Engine.Ops;

/// <summary>
/// Owns the active search pattern/direction/pre-search cursor and the `/`,`?`,`n`,`N`,
/// `*`,`#`,`;`,`,` search-execution logic. Patterns are Vim regular expressions
/// (see <see cref="SearchMatcher"/>); `/pat/e+1` style offsets are remembered for `n`/`N`.
/// <c>EnterSearchMode</c>/the command-line key handler still live on VimEngine and write
/// <see cref="Pattern"/>/<see cref="Forward"/>/<see cref="PreSearchCursor"/> directly
/// (or go through <see cref="SetFromCommandLine"/>).
/// </summary>
public sealed class SearchOps(
    BufferManager bufferManager,
    MarkManager markManager,
    VimOptions options,
    CommandParser commandParser,
    Action<CursorPosition, List<VimEvent>> moveCursor,
    Action<List<VimEvent>, string> emitStatus)
{
    public string Pattern { get; set; } = "";
    public bool Forward { get; set; } = true;
    public CursorPosition PreSearchCursor { get; set; }

    /// <summary>最後の検索の後ろに付けた位置の指定（e・s・b・+N …）。無ければ空。</summary>
    public string Offset { get; set; } = "";

    // e や +N のように頭以外へ着く指定のとき、n で同じ当たりに留まらないよう、最後の当たりの頭と着いた所を覚える
    private CursorPosition? _lastMatchStart;
    private CursorPosition? _lastLanding;

    public bool GetIgnoreCase(string pattern) =>
        options.IgnoreCase && !(options.SmartCase && RangeResolver.HasUppercase(pattern));

    /// <summary>パターンに当たる所すべて（読めないパターンなら空）。</summary>
    public List<SearchMatch> FindAll(string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return [];
        var regex = SearchMatcher.Build(pattern, options, out _);
        return regex == null ? [] : SearchMatcher.FindAll(bufferManager.Current.Text, regex);
    }

    public int CountMatches(string pattern) => FindAll(pattern).Count;

    /// <summary>
    /// / や ? の行で打った文字を、パターンと位置の指定に分けて覚える。パターンが空なら前のパターンを使う。
    /// 例：<c>foo/e</c> → パターン foo・指定 e。<c>a\/b</c> の \/ は区切りではない。
    /// </summary>
    public void SetFromCommandLine(string typed, bool forward)
    {
        Forward = forward;
        var (pattern, offset, hasOffset) = SplitOffset(typed, forward ? '/' : '?');
        if (pattern.Length > 0) Pattern = pattern;
        if (pattern.Length > 0 || hasOffset) Offset = offset;
    }

    /// <summary>区切り（/ か ?）の前をパターン、後ろを位置の指定に。[ ] の中と \ の後ろの区切りは区切りではない。</summary>
    public static (string Pattern, string Offset, bool HasOffset) SplitOffset(string typed, char delimiter)
    {
        for (int i = 0; i < typed.Length; i++)
        {
            char c = typed[i];
            if (c == '\\') { i++; continue; }
            if (c == '[')
            {
                int close = FindCollectionEnd(typed, i);
                if (close > i) { i = close; continue; }
            }
            if (c == delimiter)
                return (Unescape(typed[..i], delimiter), typed[(i + 1)..], true);
        }
        return (Unescape(typed, delimiter), "", false);
    }

    // \/ は区切りを切っただけなので / に戻す。\? は magic で「0 か 1 回」なので ? の検索のときだけ戻す
    private static string Unescape(string pattern, char delimiter) =>
        delimiter == '?' ? pattern.Replace(@"\?", "?") : pattern.Replace(@"\/", "/");

    private static int FindCollectionEnd(string s, int open)
    {
        int i = open + 1;
        if (i < s.Length && s[i] == '^') i++;
        if (i < s.Length && s[i] == ']') i++;
        for (; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == ']') return i;
        }
        return -1;
    }

    public void DoSearch(CursorPosition cursor, bool forward, List<VimEvent> events)
    {
        if (string.IsNullOrEmpty(Pattern))
        {
            emitStatus(events, "E35: No previous regular expression");
            return;
        }
        var buf = bufferManager.Current.Text;
        var regex = SearchMatcher.Build(Pattern, options, out var error);
        if (regex == null)
        {
            emitStatus(events, $"E486: {error}");
            return;
        }

        // 前の検索で着いた所にまだいるなら、その当たりの頭から次を探す（e+1 などで同じ当たりに留まらない）
        var offset = ParseOffset(Offset);
        var origin = offset.Kind != OffsetKind.None && _lastLanding == cursor && _lastMatchStart.HasValue
            ? _lastMatchStart.Value
            : cursor;

        var found = SearchMatcher.FindNext(buf, regex, origin, forward, options.WrapScan);
        if (found is not { } match)
        {
            var msg = options.WrapScan
                ? $"E486: Pattern not found: {Pattern}"
                : $"E{(forward ? 385 : 384)}: Search hit {(forward ? "BOTTOM" : "TOP")} without match for: {Pattern}";
            emitStatus(events, msg);
            return;
        }

        var landing = ApplyOffset(buf, match, offset);
        markManager.AddJump(cursor);
        markManager.SetMark('\'', cursor);
        moveCursor(landing, events);
        _lastMatchStart = new CursorPosition(match.Line, match.Column);
        _lastLanding = landing;

        bool wrapped = forward
            ? match.Line < origin.Line || (match.Line == origin.Line && match.Column <= origin.Column)
            : match.Line > origin.Line || (match.Line == origin.Line && match.Column >= origin.Column);
        if (wrapped)
            emitStatus(events, forward ? "search hit BOTTOM, continuing at TOP" : "search hit TOP, continuing at BOTTOM");
        events.Add(VimEvent.SearchChanged(Pattern, SearchMatcher.FindAll(buf, regex).Count));
    }

    public void DoIncrSearch(string cmdLine, bool forward, List<VimEvent> events)
    {
        var buf = bufferManager.Current.Text;
        var (pattern, _, _) = SplitOffset(cmdLine, forward ? '/' : '?');
        // 打ちかけの \( のように読めないものは、動かず塗りも消す
        var regex = string.IsNullOrEmpty(pattern) ? null : SearchMatcher.Build(pattern, options, out _);
        if (regex == null)
        {
            moveCursor(PreSearchCursor, events);
            events.Add(VimEvent.SearchChanged("", 0));
            return;
        }
        var found = SearchMatcher.FindNext(buf, regex, PreSearchCursor, forward, true);
        moveCursor(found is { } m ? new CursorPosition(m.Line, m.Column) : PreSearchCursor, events);
        events.Add(VimEvent.SearchChanged(pattern, SearchMatcher.FindAll(buf, regex).Count));
    }

    public (CursorPosition Start, CursorPosition End)? FindGnMatch(CursorPosition cursor, bool forward)
    {
        if (string.IsNullOrEmpty(Pattern)) return null;
        var buf = bufferManager.Current.Text;
        var regex = SearchMatcher.Build(Pattern, options, out _);
        if (regex == null) return null;

        // カーソルが当たりの中（頭を含む）にいるなら、その当たり
        var found = MatchCovering(buf, regex, cursor)
                    ?? SearchMatcher.FindNext(buf, regex, cursor, forward, options.WrapScan);
        if (found is not { } match) return null;
        var start = new CursorPosition(match.Line, match.Column);
        var end = new CursorPosition(match.Line, match.Column + Math.Max(1, match.Length) - 1);
        return (start, buf.ClampCursor(end));
    }

    private static SearchMatch? MatchCovering(TextBuffer buf, Regex regex, CursorPosition cursor)
    {
        foreach (Match m in regex.Matches(buf.GetLine(cursor.Line)))
        {
            if (m.Index > cursor.Column) break;
            if (cursor.Column < m.Index + Math.Max(1, m.Length))
                return new SearchMatch(cursor.Line, m.Index, m.Length);
        }
        return null;
    }

    public void RepeatFind(CursorPosition cursor, bool reverse, List<VimEvent> events)
    {
        if (commandParser.LastFindChar == null) return;
        var motion = new MotionEngine(bufferManager.Current.Text, bufferManager.Current.FilePath);
        bool fwd = reverse ? !commandParser.LastFindForward : commandParser.LastFindForward;
        var pos = motion.FindChar(cursor, commandParser.LastFindChar.Value, fwd, commandParser.LastFindBefore);
        moveCursor(pos, events);
    }

    public void SearchNext(CursorPosition cursor, bool sameDir, List<VimEvent> events)
    {
        var forward = sameDir ? Forward : !Forward;
        DoSearch(cursor, forward, events);
    }

    /// <summary>* と #：カーソルの語を \&lt;語\&gt; で探す（語の外の文字なら何もしない）。</summary>
    public void SearchWordUnderCursor(CursorPosition cursor, bool forward, List<VimEvent> events)
    {
        var line = bufferManager.Current.Text.GetLine(cursor.Line);
        int start = cursor.Column;
        while (start > 0 && MotionEngine.IsWordChar(line[start - 1])) start--;
        int end = cursor.Column;
        while (end < line.Length && MotionEngine.IsWordChar(line[end])) end++;
        if (end > start)
        {
            Pattern = @"\<" + EscapeMagic(line[start..end]) + @"\>";
            Offset = "";
            Forward = forward;
            DoSearch(cursor, forward, events);
        }
    }

    /// <summary>magic のパターンで特別な意味を持つ文字を \ で切る。</summary>
    public static string EscapeMagic(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\\' or '/' or '.' or '*' or '$' or '^' or '~' or '[' or ']') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private enum OffsetKind { None, Line, End, Start }

    private readonly record struct SearchOffset(OffsetKind Kind, int N);

    // Vim の検索の位置の指定：[+-]N（行）・e[+-N]（当たりの終わり）・s/b[+-N]（当たりの頭）
    private static SearchOffset ParseOffset(string offset)
    {
        if (string.IsNullOrEmpty(offset)) return new(OffsetKind.None, 0);
        var kind = OffsetKind.Line;
        var rest = offset;
        if (offset[0] == 'e') { kind = OffsetKind.End; rest = offset[1..]; }
        else if (offset[0] is 's' or 'b') { kind = OffsetKind.Start; rest = offset[1..]; }
        int n = rest switch
        {
            "" => 0,
            "+" => 1,
            "-" => -1,
            _ => int.TryParse(rest, out var v) ? v : 0,
        };
        return new(kind, n);
    }

    private static CursorPosition ApplyOffset(TextBuffer buf, SearchMatch match, SearchOffset offset) => offset.Kind switch
    {
        OffsetKind.Line => new CursorPosition(Math.Clamp(match.Line + offset.N, 0, Math.Max(0, buf.LineCount - 1)), 0),
        OffsetKind.End => MoveChars(buf, new CursorPosition(match.Line, match.Column + Math.Max(1, match.Length) - 1), offset.N),
        OffsetKind.Start => MoveChars(buf, new CursorPosition(match.Line, match.Column), offset.N),
        _ => buf.ClampCursor(new CursorPosition(match.Line, match.Column)),
    };

    // 桁を N 文字ずらす（行の端をまたいで次の行・前の行へ）
    private static CursorPosition MoveChars(TextBuffer buf, CursorPosition pos, int n)
    {
        int line = pos.Line, col = pos.Column;
        while (n > 0)
        {
            int len = buf.GetLine(line).Length;
            if (col + n < len) { col += n; n = 0; }
            else if (line + 1 < buf.LineCount) { n -= len - col; line++; col = 0; }
            else { col = Math.Max(0, len - 1); n = 0; }
        }
        while (n < 0)
        {
            if (col + n >= 0) { col += n; n = 0; }
            else if (line > 0) { n += col + 1; line--; col = Math.Max(0, buf.GetLine(line).Length - 1); }
            else { col = 0; n = 0; }
        }
        return buf.ClampCursor(new CursorPosition(line, col));
    }
}
