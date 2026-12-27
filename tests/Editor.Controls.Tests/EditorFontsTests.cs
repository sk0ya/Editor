using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace Editor.Controls.Tests;

public class EditorFontsTests
{
    private static readonly string WindowsFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

    [Fact]
    public void Windowsのフォントフォルダーにあるファイルを名指しし_無ければ名前のまま()
    {
        var folder = Directory.CreateTempSubdirectory("editor fonts").FullName;
        try
        {
            Assert.Equal("Cascadia Code, Consolas", EditorFonts.PinnedSource("Cascadia Code, Consolas", folder));

            var file = Path.Combine(folder, "CascadiaCode.ttf");
            File.WriteAllText(file, "");
            Assert.Equal($"{new Uri(file).AbsoluteUri}#Cascadia Code, Consolas",
                EditorFonts.PinnedSource("Cascadia Code, Consolas", folder));
            Assert.Equal("Consolas", EditorFonts.PinnedSource("Consolas", folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void ステータスバーの文字はWindowsのフォントから引く() => WpfTestHost.Run(() =>
    {
        var bar = new VimStatusBar();
        var typeface = new Typeface(bar.ModeText.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        Assert.True(typeface.TryGetGlyphTypeface(out var glyphs));
        if (File.Exists(Path.Combine(WindowsFonts, "CascadiaCode.ttf")))
            Assert.StartsWith(WindowsFonts, glyphs.FontUri.LocalPath, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public void Cascadiaを名前だけで指定しない()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Editor.sln"))) root = root.Parent;
        var src = Path.Combine(root!.FullName, "src");
        var byName = new Regex(@"FontFamily(=|\(|""\s+Value=)\s*""[^""]*Cascadia|Typeface\(""[^""]*Cascadia");

        var found = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".xaml") || f.EndsWith(".cs"))
            .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
            .Where(f => byName.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(src, f)).ToList();

        Assert.True(found.Count == 0, "EditorFonts を使う：" + string.Join(", ", found));
    }
}
