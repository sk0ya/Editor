using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Editor.Controls.Rendering;
using Editor.Core.Editing;
using Editor.Core.Syntax;

namespace Editor.Controls.Tests;

/// <summary>括弧の色分けの描画：色が付くこと、上の行の編集で下の行の色が変わっても作り置きが古いまま残らないこと。</summary>
public sealed class RainbowBracketsRenderTests
{
    private const int Width = 320;
    private const int Height = 120;

    private static EditorCanvas NewCanvas(string[] lines, bool rainbow)
    {
        var canvas = new EditorCanvas();
        canvas.UpdateFont("Consolas", 14);
        canvas.IsActive = false;
        canvas.SetRainbowBrackets(rainbow, BracketGuideSyntax.CFamily);
        Apply(canvas, lines);
        canvas.Measure(new Size(Width, Height));
        canvas.Arrange(new Rect(0, 0, Width, Height));
        return canvas;
    }

    private static void Apply(EditorCanvas canvas, string[] lines)
    {
        var engine = new SyntaxEngine();
        engine.SetLanguage("C#");
        canvas.SetLines(lines);
        canvas.SetTokens(engine.Tokenize(lines));
    }

    private static byte[] Render(EditorCanvas canvas)
    {
        canvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var pixels = new byte[Width * Height * 4];
        bitmap.CopyPixels(pixels, Width * 4, 0);
        return pixels;
    }

    [Fact]
    public void Brackets_AreColored_WhenEnabled()
    {
        WpfTestHost.Run(() =>
        {
            string[] lines = ["foo(bar[baz]);"];
            Assert.False(Render(NewCanvas(lines, rainbow: false)).SequenceEqual(Render(NewCanvas(lines, rainbow: true))));
        });
    }

    [Fact]
    public void EditingAboveRecolorsBelow_SameAsAFreshCanvas()
    {
        WpfTestHost.Run(() =>
        {
            // 2 行目は同じ文字列のインスタンス＝作り置きの鍵は括弧の深さ以外すべて一致する
            var second = "call(a);";
            var canvas = NewCanvas(["int x;", second], rainbow: true);
            Render(canvas);
            Apply(canvas, ["int x(", second]);   // 2 行目の文字は同じ・括弧の深さだけ変わる
            var edited = Render(canvas);
            var fresh = Render(NewCanvas(["int x(", "call(a);"], rainbow: true));
            Assert.True(edited.SequenceEqual(fresh), "上の行の編集で深さが変わった行が、古い色のまま描かれた");
        });
    }
}
