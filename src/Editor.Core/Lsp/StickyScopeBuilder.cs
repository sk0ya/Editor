namespace Editor.Core.Lsp;

/// <summary>
/// スクロールしても画面の上に残す見出し行（sticky lines：Rider の Sticky Lines・VS Code の Sticky Scroll）を決める。
/// 画面の一番上の行を含む宣言（クラス・メソッド……）のうち、宣言の行がもう画面の上へ消えたものを外側から並べる。
/// <para>見出し行が増えるたびに、その下に隠れる行が 1 行ずつ下がるので、「見出しの直下の行」を含むかで
/// 次の宣言を決める（宣言の終わりがその行に来たら出さない＝閉じ括弧の行で見出しが残らない）。
/// 上限を超えたら内側を残す——いま居るメソッドの名前がいちばん知りたいものなので。</para>
/// <para>名前空間・パッケージ・ファイルは出さない：ファイルのほぼ全体を覆うので、いつも 1 行を使ってしまう。</para>
/// </summary>
internal static class StickyScopeBuilder
{
    /// <summary>見出しにする行（バッファの行番号）を上から順に返す。</summary>
    /// <param name="symbols">文書のシンボル（木でも平らな一覧でもよい）。</param>
    /// <param name="topLine">画面の一番上に出ているバッファの行。</param>
    /// <param name="maxLines">見出しの最大の行数。</param>
    public static IReadOnlyList<int> GetHeaderLines(IReadOnlyList<DocumentSymbol> symbols, int topLine, int maxLines)
    {
        if (symbols.Count == 0 || maxLines <= 0 || topLine <= 0)
            return [];

        var scopes = new List<(int Header, int End)>();
        Collect(symbols, scopes);
        if (scopes.Count == 0)
            return [];
        // 外側から：見出しの行が上のものほど先。同じ行なら広い方が先。
        scopes.Sort((a, b) => a.Header != b.Header ? a.Header.CompareTo(b.Header) : b.End.CompareTo(a.End));

        var headers = new List<int>();
        while (true)
        {
            int probe = topLine + headers.Count; // 見出しの直下に見えている行
            int last = headers.Count == 0 ? -1 : headers[^1];
            int next = -1;
            foreach (var (header, end) in scopes)
            {
                if (header <= last || header >= probe) continue;
                if (end <= probe) continue; // ここで閉じる宣言は残さない
                next = header;
                break;
            }
            if (next < 0) break;
            headers.Add(next);
        }

        return headers.Count <= maxLines ? headers : headers.GetRange(headers.Count - maxLines, maxLines);
    }

    private static void Collect(IReadOnlyList<DocumentSymbol> symbols, List<(int Header, int End)> acc)
    {
        foreach (var symbol in symbols)
        {
            if (symbol.Kind is not (SymbolKind.File or SymbolKind.Namespace or SymbolKind.Package or SymbolKind.Module))
            {
                int header = symbol.SelectionRange.Start.Line;
                int end = symbol.Range.End.Line;
                if (end > header)
                    acc.Add((header, end));
            }
            if (symbol.Children is { Length: > 0 })
                Collect(symbol.Children, acc);
        }
    }
}
