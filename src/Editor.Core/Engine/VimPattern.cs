namespace Editor.Core.Engine;

/// <summary>
/// Vim の正規表現（magic・\v・\V・\c・\zs …）を .NET の正規表現の文字列へ。ホストが :grep のパターンを
/// 自分の検索へ渡すときに使う。
/// </summary>
public static class VimPattern
{
    /// <param name="ignoreCase">\c なら true、\C なら false、無ければ null。</param>
    public static string ToDotNet(string pattern, out bool? ignoreCase) =>
        VimRegex.ToDotNetPattern(pattern, out ignoreCase);
}
