using System.Text.RegularExpressions;
using Editor.Core.Buffer;
using Editor.Core.Config;
using Editor.Core.Engine.ExCommands;
using Editor.Core.Models;

namespace Editor.Core.Engine;

/// <summary>検索で当たった所（行・桁・長さ）。長さ 0 は ^ や \zs だけで当たった幅の無い所。</summary>
public readonly record struct SearchMatch(int Line, int Column, int Length);

/// <summary>
/// Vim のパターン（magic・\v・\V・\c・\zs …）で行ごとに探す。:s や範囲の /pat/ と同じ
/// <see cref="RangeResolver.TryBuildRegex"/> で正規表現にするので、/ と :s で同じものに当たる。
/// 行をまたぐパターン（\n）は当たらない（行ごとに探すため）。
/// </summary>
public static class SearchMatcher
{
    private static string _cachedKey = "";
    private static Regex? _cachedRegex;
    private static string? _cachedError;
    private static readonly object CacheLock = new();

    /// <summary>パターンを正規表現に。読めないパターンなら null と理由。</summary>
    public static Regex? Build(string pattern, VimOptions options, out string? error)
    {
        var key = $"{(options.IgnoreCase ? 1 : 0)}{(options.SmartCase ? 1 : 0)}{pattern}";
        lock (CacheLock)
        {
            if (key == _cachedKey) { error = _cachedError; return _cachedRegex; }
            var regex = RangeResolver.TryBuildRegex(pattern, options.IgnoreCase, out error, options.SmartCase);
            (_cachedKey, _cachedRegex, _cachedError) = (key, regex, error);
            return regex;
        }
    }

    /// <summary>
    /// <paramref name="from"/> の次（後ろ向きなら手前）の当たり。前向きは from の 1 桁先から、
    /// 後ろ向きは from より前で始まるものを探す（Vim と同じく重なった当たりも拾う）。
    /// </summary>
    public static SearchMatch? FindNext(TextBuffer buf, Regex regex, CursorPosition from, bool forward, bool wrapScan)
    {
        int count = buf.LineCount;
        if (count == 0) return null;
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
            var last = LastMatchBefore(regex, line, endCol, minCol);
            if (last.HasValue) return new SearchMatch(l, last.Value.Index, last.Value.Length);
        }
        return null;
    }

    private static (int Index, int Length)? LastMatchBefore(Regex regex, string line, int endCol, int minCol)
    {
        (int, int)? last = null;
        int start = 0;
        while (start <= line.Length)
        {
            var m = regex.Match(line, start);
            if (!m.Success || m.Index >= endCol) break;
            if (m.Index > minCol) last = (m.Index, m.Length);
            start = m.Index + 1;
        }
        return last;
    }

    /// <summary>バッファ全体の当たり（hlsearch の塗りと件数）。重ならない当たりを左から。</summary>
    public static List<SearchMatch> FindAll(TextBuffer buf, Regex regex)
    {
        var results = new List<SearchMatch>();
        for (int l = 0; l < buf.LineCount; l++)
        {
            foreach (Match m in regex.Matches(buf.GetLine(l)))
                results.Add(new SearchMatch(l, m.Index, m.Length));
        }
        return results;
    }

    /// <summary>打った文字をそのまま探すパターン（\V で特別な文字を切る）。</summary>
    public static string Literal(string text) =>
        string.IsNullOrEmpty(text) ? "" : @"\V" + text.Replace(@"\", @"\\");
}
