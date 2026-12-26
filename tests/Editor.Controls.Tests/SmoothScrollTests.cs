using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Editor.Controls.Rendering;

namespace Editor.Controls.Tests;

/// <summary>滑らかなスクロール：大きく動くときだけ描く位置を動かし、行き先（ヒットテストの基準）はすぐ変える。</summary>
public sealed class SmoothScrollTests
{
    private const int Width = 400;
    private const int Height = 240;

    private static EditorCanvas NewCanvas(bool smooth)
    {
        var canvas = new EditorCanvas();
        canvas.UpdateFont("Consolas", 14);
        canvas.IsActive = false;
        canvas.SmoothScrolling = smooth;
        canvas.SetLines(Enumerable.Range(0, 300).Select(i => $"line {i}").ToArray());
        canvas.Measure(new Size(Width, Height));
        canvas.Arrange(new Rect(0, 0, Width, Height));
        canvas.UpdateLayout();
        return canvas;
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
    public void BigScroll_AnimatesTheDrawing_ButTheTargetMovesAtOnce()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas(smooth: true);
            canvas.ScrollTo(100 * canvas.LineHeight);
            Assert.True(canvas.IsSmoothScrollActive);
            Assert.Equal(100, canvas.FirstVisibleLine);   // ヒットテスト・判定は行き先で

            var fresh = NewCanvas(smooth: false);
            fresh.ScrollTo(100 * fresh.LineHeight);
            var target = Render(fresh);
            Assert.False(Render(canvas).SequenceEqual(target), "動き始めの絵が、もう行き先になっている");

            Thread.Sleep(EditorCanvas.SmoothScrollDuration + TimeSpan.FromMilliseconds(60));
            canvas.InvalidateVisual();   // 実機では毎フレームの合図（CompositionTarget.Rendering）で描き直す。テストには来ないので頼む
            Assert.True(Render(canvas).SequenceEqual(target), "時間が経っても行き先の絵にならない");
        });
    }

    [Fact]
    public void SmallScroll_IsInstant()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas(smooth: true);
            canvas.ScrollTo(1 * canvas.LineHeight);
            Assert.False(canvas.IsSmoothScrollActive);
        });
    }

    [Fact]
    public void Disabled_IsInstant()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas(smooth: false);
            canvas.ScrollTo(100 * canvas.LineHeight);
            Assert.False(canvas.IsSmoothScrollActive);
        });
    }

    [Fact]
    public void CursorJump_AnimatesToo()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas(smooth: true);
            canvas.SetCursor(new Editor.Core.Models.CursorPosition(200, 0));   // キャレットを見える位置へ寄せる処理から
            Assert.True(canvas.IsSmoothScrollActive);
        });
    }
}
