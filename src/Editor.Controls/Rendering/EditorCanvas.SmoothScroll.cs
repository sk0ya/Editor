using System.Diagnostics;
using System.Windows.Media;

namespace Editor.Controls.Rendering;

/// <summary>
/// 滑らかなスクロール（VS Code の Smooth Scrolling）。スクロールの位置（<c>_scrollOffsetY</c>）は行き先としてすぐ変え、
/// ヒットテスト・キャレットの判定・見出し行はそれで決める。<b>描くときだけ</b>元の位置から行き先までを
/// <see cref="SmoothScrollDuration"/> で動かした位置で描く（本文の行は作り直さず、置き場所が動くだけ）。
/// 3 行未満の動き（j／k のスクロール）は瞬時のまま——押しっぱなしで遅れないように。途中で次のスクロールが来たら、
/// いま描いている位置から新しい行き先へ向かい直す。スクロールバーのつまみのドラッグなど、ほかの道で位置が変わったら打ち切る。
/// </summary>
public partial class EditorCanvas
{
    /// <summary>動かす時間。</summary>
    public static readonly TimeSpan SmoothScrollDuration = TimeSpan.FromMilliseconds(120);

    private bool _smoothScrolling;
    private bool _smoothActive;
    private double _smoothFrom;
    private double _smoothTo;
    private long _smoothStart;
    private bool _smoothRenderingHooked;

    /// <summary>滑らかにスクロールするか。</summary>
    public bool SmoothScrolling
    {
        get => _smoothScrolling;
        set
        {
            _smoothScrolling = value;
            if (!value) StopSmoothScroll();
        }
    }

    /// <summary>動いている最中か（テスト用）。</summary>
    public bool IsSmoothScrollActive => _smoothActive;

    /// <summary>行き先が <paramref name="previousTarget"/> から今の位置へ変わった。大きく動いたなら描く位置を動かし始める。</summary>
    private void AnimateScrollFrom(double previousTarget)
    {
        double target = _scrollOffsetY;
        if (!_smoothScrolling || _lineHeight <= 0 || target == previousTarget && !_smoothActive)
            return;
        double from = _smoothActive ? CurrentSmoothOffset() : previousTarget;
        if (Math.Abs(target - from) < 3 * _lineHeight - 0.5)
        {
            StopSmoothScroll();
            return;
        }
        _smoothFrom = from;
        _smoothTo = target;
        _smoothStart = Stopwatch.GetTimestamp();
        _smoothActive = true;
        if (!_smoothRenderingHooked)
        {
            CompositionTarget.Rendering += OnSmoothScrollFrame;
            _smoothRenderingHooked = true;
        }
    }

    private double SmoothProgress()
    {
        double elapsed = Stopwatch.GetElapsedTime(_smoothStart).TotalMilliseconds;
        return Math.Clamp(elapsed / SmoothScrollDuration.TotalMilliseconds, 0, 1);
    }

    private double CurrentSmoothOffset()
    {
        double t = SmoothProgress();
        double eased = 1 - Math.Pow(1 - t, 3);   // 始めに速く、終わりに緩く
        return _smoothFrom + (_smoothTo - _smoothFrom) * eased;
    }

    private void OnSmoothScrollFrame(object? sender, EventArgs e)
    {
        if (_smoothActive && SmoothProgress() >= 1)
            _smoothActive = false;
        if (!_smoothActive)
        {
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
            _smoothRenderingHooked = false;
        }
        InvalidateVisual();
    }

    private void StopSmoothScroll()
    {
        if (!_smoothActive) return;
        _smoothActive = false;
        InvalidateVisual();
    }

    /// <summary>このフレームで描く縦の位置に差し替える（描き終えたら戻す）。行き先がほかの道で変わっていたら打ち切る。</summary>
    private double BeginSmoothRender()
    {
        double logical = _scrollOffsetY;
        if (!_smoothActive) return logical;
        if (_smoothTo != logical)
        {
            _smoothActive = false;
            return logical;
        }
        _scrollOffsetY = CurrentSmoothOffset();
        return logical;
    }
}
