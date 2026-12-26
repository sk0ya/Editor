using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Editor.Controls.Rendering;

namespace Editor.Controls.Tests;

/// <summary>スクロールしても上に残す見出し行（sticky lines）と、ヤンクした範囲の一瞬の光り。</summary>
public sealed class StickyLinesAndYankFlashTests
{
    private const int Width = 480;
    private const int Height = 320;

    private static string[] Lines(int count) =>
        Enumerable.Range(0, count).Select(i => i switch
        {
            2 => "class Widget {",
            4 => "    void Run() {",
            _ => $"        work({i});",
        }).ToArray();

    private static EditorCanvas NewCanvas()
    {
        var canvas = new EditorCanvas();
        canvas.UpdateFont("Consolas", 14);
        canvas.IsActive = true;
        canvas.SetLines(Lines(200));
        canvas.Measure(new Size(Width, Height));
        canvas.Arrange(new Rect(0, 0, Width, Height));
        return canvas;
    }

    private static byte[] Render(EditorCanvas canvas)
    {
        canvas.ResetCursorBlink();
        canvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var pixels = new byte[Width * Height * 4];
        bitmap.CopyPixels(pixels, Width * 4, 0);
        return pixels;
    }

    private static bool RowsDiffer(byte[] a, byte[] b, int fromY, int toY)
    {
        for (int i = fromY * Width * 4; i < toY * Width * 4 && i < a.Length; i++)
            if (a[i] != b[i]) return true;
        return false;
    }

    [Fact]
    public void Provider_IsAskedWithTheTopBufferLine_AndHeadersAreDrawnOverTheText()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas();
            canvas.SetCursor(new Editor.Core.Models.CursorPosition(60, 0));
            canvas.ScrollTo(50 * canvas.LineHeight);
            var plain = Render(canvas);

            int askedTop = -1;
            canvas.StickyHeaderProvider = top => { askedTop = top; return [2, 4]; };
            canvas.InvalidateVisual();
            var sticky = Render(canvas);

            Assert.Equal(50, askedTop);
            Assert.Equal(2, canvas.StickyLineCount);
            int lineHeight = (int)canvas.LineHeight;
            Assert.True(RowsDiffer(plain, sticky, 0, 2 * lineHeight), "見出し行が上の 2 行に描かれていない");
            Assert.False(RowsDiffer(plain, sticky, 3 * lineHeight, Height - 20), "見出し行の下の本文まで変わった");
        });
    }

    [Fact]
    public void HeadersNeverCoverTheCursorLine()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas();
            canvas.SetCursor(new Editor.Core.Models.CursorPosition(51, 0));
            canvas.ScrollTo(50 * canvas.LineHeight); // カーソルは画面の 2 行目
            canvas.StickyHeaderProvider = _ => [2, 4];
            Render(canvas);
            Assert.Equal(1, canvas.StickyLineCount);
        });
    }

    [Fact]
    public void AtTheTopOfTheFile_NothingIsDrawn()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas();
            canvas.StickyHeaderProvider = _ => [];
            Render(canvas);
            Assert.Equal(0, canvas.StickyLineCount);
        });
    }

    [Fact]
    public void YankFlash_PaintsTheRange_AndClears()
    {
        WpfTestHost.Run(() =>
        {
            var canvas = NewCanvas();
            canvas.SetCursor(new Editor.Core.Models.CursorPosition(10, 0));
            var before = Render(canvas);
            canvas.FlashYank(new Editor.Core.Models.CursorPosition(3, 8), new Editor.Core.Models.CursorPosition(3, 12), linewise: false);
            Assert.True(canvas.IsYankFlashVisible);
            var flashed = Render(canvas);
            int lineHeight = (int)canvas.LineHeight;
            Assert.True(RowsDiffer(before, flashed, 3 * lineHeight, 4 * lineHeight), "ヤンクした行が光っていない");
            Assert.False(RowsDiffer(before, flashed, 5 * lineHeight, 6 * lineHeight), "ヤンクしていない行まで光った");

            canvas.ClearYankFlash();
            Assert.False(canvas.IsYankFlashVisible);
            Assert.False(RowsDiffer(before, Render(canvas), 0, Height), "消したあとも光りが残った");
        });
    }

    [Fact]
    public void YankInEditor_Flashes_UnlessTurnedOff()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("foo bar baz");
            foreach (var k in "yiw") editor.ProcessKey(k.ToString(), false, false, false);
            Assert.True(editor.Canvas.IsYankFlashVisible);

            editor.Canvas.ClearYankFlash();
            editor.ExecuteCommand("set noyankhighlight");
            foreach (var k in "yiw") editor.ProcessKey(k.ToString(), false, false, false);
            Assert.False(editor.Canvas.IsYankFlashVisible);
        }));
    }

    [Fact]
    public void EditingClearsTheFlash()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            editor.SetText("foo bar baz");
            foreach (var k in "yiw") editor.ProcessKey(k.ToString(), false, false, false);
            Assert.True(editor.Canvas.IsYankFlashVisible);
            editor.ProcessKey("x", false, false, false);
            Assert.False(editor.Canvas.IsYankFlashVisible);
        }));
    }

    [Fact]
    public void StickyLinesOption_TogglesTheProvider()
    {
        WpfTestHost.Run(() => WpfTestHost.WithLoadedControl<VimEditorControl>((editor, _) =>
        {
            Assert.NotNull(editor.Canvas.StickyHeaderProvider);
            editor.ExecuteCommand("set nostickylines");
            Assert.Null(editor.Canvas.StickyHeaderProvider);
            editor.ExecuteCommand("set stickylines");
            Assert.NotNull(editor.Canvas.StickyHeaderProvider);
        }));
    }
}
