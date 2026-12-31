using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Engine.ExCommands;
using Editor.Core.Models;

namespace Editor.Core.Engine;

/// <summary>
/// 検索で当たった所。<see cref="Length"/> は行をまたぐときは改行も 1 文字に数える（"ab\ncd" の 5 文字）。
/// 長さ 0 は ^ や \zs だけで当たった幅の無い所。
/// </summary>
public readonly record struct SearchMatch(int Line, int Column, int Length);

/// <summary>正規表現にしたパターン。<see cref="SpansLines"/> は \n・\_x を含み、行をまたいで探すもの。</summary>
internal sealed record CompiledSearch(Regex Regex, bool SpansLines);

/// <summary>
/// Vim のパターン（magic・\v・\V・\c・\zs・\n・\_s …）で探す。:s や範囲の /pat/ と同じ
/// <see cref="RangeResolver.TryBuildRegex"/> で正規表現にするので、/ と :s で同じものに当たる。
/// ふだんは 1 行ずつ探し、\n や \_x を含むパターンだけバッファ全体（版ごとに持つ連結文字列）で探す。
/// </summary>
internal static class SearchMatcher
{
    private static string _cachedKey = "";
    private static CompiledSearch? _cached;
    private static string? _cachedError;
    private static readonly object CacheLock = new();

    /// <summary>パターンを正規表現に。読めないパターンなら null と理由。</summary>
    public static CompiledSearch? Build(string pattern, VimOptions options, out string? error)
    {
        var key = $"{(options.IgnoreCase ? 1 : 0)}{(options.SmartCase ? 1 : 0)}{pattern}";
        lock (CacheLock)
        {
            if (key == _cachedKey) { error = _cachedError; return _cached; }
            // Multiline：連結した文字列でも ^ $ が行頭・行末になる（1 行の文字列では何も変わらない）
            var regex = RangeResolver.TryBuildRegex(pattern, options.IgnoreCase, out error, options.SmartCase,
                extraOptions: RegexOptions.Multiline);
            var compiled = regex == null ? null : new CompiledSearch(regex, SpansLines(pattern));
            (_cachedKey, _cached, _cachedError) = (key, compiled, error);
            return compiled;
        }
    }

    /// <summary>\n か \_x（\_s・\_.・\_[ …）を含むか。\\n のような文字の \ の後ろは数えない。</summary>
    public static bool SpansLines(string pattern)
    {
        for (int i = 0; i + 1 < pattern.Length; i++)
        {
            if (pattern[i] != '\\') continue;
            if (pattern[i + 1] is 'n' or '_') return true;
            i++;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="from"/> の次（後ろ向きなら手前）の当たり。前向きは from の 1 文字先から、
    /// 後ろ向きは from より前で始まるものを探す（Vim と同じく重なった当たりも拾う）。
    /// </summary>
    public static SearchMatch? FindNext(TextBuffer buf, CompiledSearch search, CursorPosition from, bool forward, bool wrapScan)
    {
        if (buf.LineCount == 0) return null;
        return search.SpansLines
            ? FindNextJoined(buf, search.Regex, from, forward, wrapScan)
            : FindNextByLine(buf, search.Regex, from, forward, wrapScan);
    }

    private static SearchMatch? FindNextByLine(TextBuffer buf, Regex regex, CursorPosition from, bool forward, bool wrapScan)
    {
        int count = buf.LineCount;
        if (forward)
        {
            for (int i = 0; i <= count; i++)
            {
                int l = from.Line + i;
                if (l >= count)
                {
                    if (!wrapScan) return null;
                    l -= count;
                }
                var line = buf.GetLine(l);
                int startCol = i == 0 ? from.Column + 1 : 0;
                int limit = i == count ? from.Column + 1 : int.MaxValue;   // 一周して元の行へ戻ったら、元の桁まで
                if (startCol > line.Length) continue;
                var m = regex.Match(line, startCol);
                if (m.Success && m.Index < limit) return new SearchMatch(l, m.Index, m.Length);
            }
            return null;
        }
        for (int i = 0; i <= count; i++)
        {
            int l = from.Line - i;
            if (l < 0)
            {
                if (!wrapScan) return null;
                l += count;
            }
            var line = buf.GetLine(l);
            int endCol = i == 0 ? from.Column : int.MaxValue;              // この桁より前で始まるもの
            int minCol = i == count ? from.Column - 1 : -1;                // 一周して元の行なら、元の桁から後ろ
            var last = LastMatchBefore(regex, line, 0, endCol, minCol);
            if (last.HasValue) return new SearchMatch(l, last.Value.Index, last.Value.Length);
        }
        return null;
    }

    private static SearchMatch? FindNextJoined(TextBuffer buf, Regex regex, CursorPosition from, bool forward, bool wrapScan)
    {
        var doc = Joined.For(buf);
        int origin = doc.OffsetOf(from);
        if (forward)
        {
            if (origin + 1 <= doc.Text.Length)
            {
                var m = regex.Match(doc.Text, origin + 1);
                if (m.Success) return doc.ToMatch(m.Index, m.Length);
            }
            if (!wrapScan) return null;
            var first = regex.Match(doc.Text, 0);
            return first.Success && first.Index <= origin ? doc.ToMatch(first.Index, first.Length) : null;
        }
        var before = LastMatchBefore(regex, doc.Text, 0, origin, -1);
        if (before.HasValue) return doc.ToMatch(before.Value.Index, before.Value.Length);
        if (!wrapScan) return null;
        var wrapped = LastMatchBefore(regex, doc.Text, origin, int.MaxValue, origin - 1);
        return wrapped.HasValue ? doc.ToMatch(wrapped.Value.Index, wrapped.Value.Length) : null;
    }

    // start から順に（重なりも含めて）当たりを見て、endIndex より前で始まり minIndex より後ろの最後のもの
    private static (int Index, int Length)? LastMatchBefore(Regex regex, string text, int start, int endIndex, int minIndex)
    {
        (int, int)? last = null;
        while (start <= text.Length)
        {
            var m = regex.Match(text, start);
            if (!m.Success || m.Index >= endIndex) break;
            if (m.Index > minIndex) last = (m.Index, m.Length);
            start = m.Index + 1;
        }
        return last;
    }

    /// <summary>バッファ全体の当たり（hlsearch の件数）。重ならない当たりを前から。</summary>
    public static List<SearchMatch> FindAll(TextBuffer buf, CompiledSearch search)
    {
        var results = new List<SearchMatch>();
        if (search.SpansLines)
        {
            var doc = Joined.For(buf);
            foreach (Match m in search.Regex.Matches(doc.Text))
                results.Add(doc.ToMatch(m.Index, m.Length));
            return results;
        }
        for (int l = 0; l < buf.LineCount; l++)
        {
            foreach (Match m in search.Regex.Matches(buf.GetLine(l)))
                results.Add(new SearchMatch(l, m.Index, m.Length));
        }
        return results;
    }

    /// <summary>カーソルが中にいる（頭を含む）当たり。無ければ null。</summary>
    public static SearchMatch? MatchCovering(TextBuffer buf, CompiledSearch search, CursorPosition cursor)
    {
        if (search.SpansLines)
        {
            var doc = Joined.For(buf);
            int at = doc.OffsetOf(cursor);
            foreach (Match m in search.Regex.Matches(doc.Text))
            {
                if (m.Index > at) break;
                if (at < m.Index + Math.Max(1, m.Length)) return doc.ToMatch(m.Index, m.Length);
            }
            return null;
        }
        foreach (Match m in search.Regex.Matches(buf.GetLine(cursor.Line)))
        {
            if (m.Index > cursor.Column) break;
            if (cursor.Column < m.Index + Math.Max(1, m.Length))
                return new SearchMatch(cursor.Line, m.Index, m.Length);
        }
        return null;
    }

    /// <summary>当たりの最後の文字の位置（行をまたぐ当たりなら、終わる行の桁）。改行で終わるなら、その行の末尾。</summary>
    public static CursorPosition EndOf(TextBuffer buf, SearchMatch match)
    {
        int line = match.Line;
        int pos = match.Column + Math.Max(1, match.Length) - 1;
        while (line + 1 < buf.LineCount && pos > buf.GetLine(line).Length)
        {
            pos -= buf.GetLine(line).Length + 1;
            line++;
        }
        return new CursorPosition(line, pos);
    }

    /// <summary>塗る用に、行をまたぐ当たりを行ごとの切れ端に分ける（1 行に収まるものはそのまま）。</summary>
    public static List<SearchMatch> SplitByLine(TextBuffer buf, IReadOnlyList<SearchMatch> matches)
    {
        var pieces = new List<SearchMatch>(matches.Count);
        foreach (var m in matches)
        {
            int line = m.Line, col = m.Column, remaining = m.Length;
            while (true)
            {
                int lineLen = buf.GetLine(line).Length;
                if (col + remaining <= lineLen || line + 1 >= buf.LineCount)
                {
                    pieces.Add(new SearchMatch(line, col, remaining));
                    break;
                }
                // 行末まで＋改行の 1 文字（改行だけなら Vim と同じく行末の 1 マスを塗る）
                pieces.Add(new SearchMatch(line, col, Math.Max(1, lineLen - col)));
                remaining -= lineLen - col + 1;
                if (remaining <= 0) break;
                line++;
                col = 0;
            }
        }
        return pieces;
    }

    /// <summary>打った文字をそのまま探すパターン（\V で特別な文字を切る）。</summary>
    public static string Literal(string text) =>
        string.IsNullOrEmpty(text) ? "" : @"\V" + text.Replace(@"\", @"\\");

    // 行を \n でつないだ文字列（TextBuffer が版ごとに持つ）と、各行の頭の位置
    private sealed class Joined
    {
        private static readonly ConditionalWeakTable<TextBuffer, Joined> Cache = new();

        public required string Text { get; init; }
        public required int[] Starts { get; init; }
        public required long Version { get; init; }

        public static Joined For(TextBuffer buf)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(buf, out var cached) && cached.Version == buf.Version) return cached;
                var starts = new int[buf.LineCount];
                int offset = 0;
                for (int l = 0; l < starts.Length; l++)
                {
                    starts[l] = offset;
                    offset += buf.GetLine(l).Length + 1;
                }
                var joined = new Joined { Text = buf.GetText(), Starts = starts, Version = buf.Version };
                Cache.AddOrUpdate(buf, joined);
                return joined;
            }
        }

        public int OffsetOf(CursorPosition pos)
        {
            int line = Math.Clamp(pos.Line, 0, Starts.Length - 1);
            int lineEnd = line + 1 < Starts.Length ? Starts[line + 1] - 1 : Text.Length;
            return Math.Min(Starts[line] + Math.Max(0, pos.Column), lineEnd);
        }

        public SearchMatch ToMatch(int index, int length)
        {
            int line = Array.BinarySearch(Starts, index);
            if (line < 0) line = ~line - 1;
            return new SearchMatch(line, index - Starts[line], length);
        }
    }
}
