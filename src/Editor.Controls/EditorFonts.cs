using System.IO;
using System.Windows.Media;

namespace Editor.Controls;

/// <summary>
/// フォント名から <see cref="FontFamily"/> を作る。<c>Cascadia Mono</c> / <c>Cascadia Code</c> は名前で引くと
/// Windows Terminal のパッケージ内のファイルに当たる。そのフォルダー名には版番号が入り、WPF は場所を起動中ずっと覚えるので、
/// Windows Terminal が更新されるとファイルが消え、以後の描画が FileNotFoundException を投げ続ける。
/// Windows のフォントフォルダーに同じフォントがあれば、そのファイルを名指しする。
/// </summary>
public static class EditorFonts
{
    /// <summary>コマンド行・ステータスバーなど、エディタの周りの文字。</summary>
    public static FontFamily Chrome { get; } = Create("Cascadia Code, Consolas");

    /// <summary><paramref name="families"/> はカンマ区切りのフォント名（<see cref="FontFamily"/> と同じ書き方）。</summary>
    public static FontFamily Create(string families)
        => new(PinnedSource(families, Environment.GetFolderPath(Environment.SpecialFolder.Fonts)));

    internal static string PinnedSource(string families, string fontsFolder)
        => string.Join(", ", families.Split(',', StringSplitOptions.TrimEntries).Select(name =>
        {
            var file = name.ToUpperInvariant() switch
            {
                "CASCADIA MONO" => "CascadiaMono.ttf",
                "CASCADIA CODE" => "CascadiaCode.ttf",
                _ => null,
            };
            if (file is null) return name;
            var path = Path.Combine(fontsFolder, file);
            return File.Exists(path) ? $"{new Uri(path).AbsoluteUri}#{name}" : name;
        }));
}
