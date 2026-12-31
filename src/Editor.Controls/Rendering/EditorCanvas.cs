using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Automation.Peers;
using Editor.Controls.Git;
using Editor.Controls.Themes;
using Editor.Core.Editing;
using Editor.Core.Engine;
using Editor.Core.Lsp;
using Editor.Core.Models;
using Editor.Core.Syntax;
using Editor.Core.Text;

namespace Editor.Controls.Rendering;

public partial class EditorCanvas : FrameworkElement
{
    // IsCodeLens = 本文を持たない注釈行。宣言行の直上に1行分だけ挿し込み、CodeLensのラベルを
    // 行間に置く（VS Code と同じ見え方）。行高は本文行と同じ＝ y = index * _lineHeight の
    // 一様グリッドを崩さないので、スクロール・ヒットテストの計算は従来のまま使える。
    // IsSpacer = 左右並びの差分表示で、反対側にしか無い行のぶん挿し込む空き行（SetDiffDecorations）。
    // 注釈行と同じく本文を持たず、キャレットも選択も乗らない。BufferLine は「この行の直前」の行で、
    // 末尾の空き行だけは行数（＝どの行でもない）を指す。
    internal readonly record struct VisualLineSegment(int BufferLine, int StartColumn, bool IsContinuation, bool IsCodeLens = false, bool IsSpacer = false)
    {
        /// <summary>本文を持たない表示だけの行（CodeLens の注釈行・差分の空き行）。</summary>
        public bool IsVirtualRow => IsCodeLens || IsSpacer;
    }

    private Typeface _typeface = new("Consolas");
    private Typeface _italicTypeface = new(new FontFamily("Consolas"), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
    private double _fontSize = 14;
    private double _charWidth;
    private double _lineHeight;
    private readonly Dictionary<char, double> _charWidthCache = [];
    // Character-boundary X positions measured by WPF's text formatter. Unchanged line strings
    // retain their entry across edits; changed/deleted strings are pruned in SetLines.
    private readonly Dictionary<string, double[]> _textBoundaryCache = [];
    private const int TextBoundaryCacheSlack = 256;
    private const int LongLineCharacterThreshold = TextBoundaryMeasurer.ExactCharacterLimit;
    private bool _hasLongLine;
    private double _scrollOffsetY;
    private double _scrollOffsetX;
    private int _visibleLines;
    private int _visibleColumns;
    private int _scrollOff;

    private string[] _lines = [""];
    private CursorPosition _cursor;
    private Selection? _selection;
    private VimMode _mode = VimMode.Normal;
    private LineTokens[] _tokens = [];
    private bool _tokensDense = true;
    private Dictionary<int, SyntaxToken[]>? _tokensByLine;
    // 開始桁の順でない行（字句器の出力は普通は順どおり）だけ、並べ直したものを持つ。
    private readonly Dictionary<SyntaxToken[], SyntaxToken[]> _sortedTokens = new(ReferenceEqualityComparer.Instance);
    private Dictionary<int, List<SearchMatch>> _searchMatchesByLine = [];
    private string _searchPattern = "";
    private IReadOnlyDictionary<int, string> _substitutePreviewLines = new Dictionary<int, string>();
    private bool _showLineNumbers = true;
    private bool _relativeNumber = false;
    private int _lineNumberWidth = 4; // digits
    private bool _cursorVisible = true;
    private bool _isActive = true;
    private System.Windows.Threading.DispatcherTimer? _cursorTimer;
    private bool _isDragging = false;
    private Point? _mouseDownPoint;
    private bool _draggingVScrollbar = false;
    private bool _draggingHScrollbar = false;
    private double _scrollbarGrabOffset = 0;
    private string _imeCompositionText = string.Empty;
    // Caret position (in characters) inside the composition string, as reported by
    // the IME (GCS_CURSORPOS). -1 means "place the caret at the end" — used as the
    // fallback when no position is known.
    private int _imeCompositionCursor = -1;
    // Target clause (注目文節) range within the composition string, in characters
    // [start, end). Highlighted while converting so arrow-key clause navigation is
    // visible. start < 0 means "no target clause".
    private int _imeTargetClauseStart = -1;
    private int _imeTargetClauseEnd = -1;
    // Clause start offsets (incl. 0) splitting the composition into 文節 segments;
    // empty when the composition isn't segmented.
    private int[] _imeClauseStarts = [];
    private string[] _imeCandidates = [];
    private int _imeCandidateSelection = -1;
    private VisualLineSegment[] _visualLines = [new VisualLineSegment(0, 0, false)];
    private bool _wrapLines;

    // Wrapping a multi-megabyte minified line would create one visual-line entry per screen
    // width and can exhaust memory. Such documents use horizontal scrolling instead; ordinary
    // documents continue to honor the user's wrap setting.
    private bool EffectiveWrapLines => _wrapLines && !_hasLongLine;

    // UI Automation's TextPattern selection is initiated by an external client. The
    // containing VimEditorControl subscribes so that LSP commands see the same selection
    // as the accessibility surface, rather than only the canvas paint state.
    internal event Action<CursorPosition, CursorPosition>? AutomationSelectionRequested;

    internal void SetAutomationSelection(CursorPosition start, CursorPosition end)
    {
        SetSelection(start == end ? null : new Selection(start, end, SelectionType.Character));
        SetCursor(end);
        AutomationSelectionRequested?.Invoke(start, end);
    }

    // Layout batching: while batching, RebuildVisualLayout() is deferred so a burst of
    // Canvas.SetXxx() calls (e.g. one keystroke's UpdateAll) rebuilds the layout once
    // instead of 3+ times. See BeginBatch/EndBatch.
    private bool _batchingLayout;
    private bool _layoutDirtyDuringBatch;

    // Cached max line width for the horizontal content extent. Only meaningful when not
    // wrapping; recomputed only when the line array itself changes (keyed by reference).
    private string[]? _maxLineWidthCacheLines;
    private double _cachedMaxLineWidth;
    // 行ごとの横幅の見積もり（NaN＝未計算）と、それがどの行配列のものか。SyncLineExtents を参照。
    private double[] _lineExtents = [];
    // 最後に組んだ行レイアウトが前提にした本文の幅とガターの幅（ArrangeOverride で組み直しが要るかの判定）。
    private double _visualLayoutTextWidth = double.NaN;
    private double _visualLayoutGutterWidth = double.NaN;
    private string[]? _lineExtentsLines;
    private readonly Dictionary<int, (string Text, IReadOnlyList<Editor.Core.Text.DetectedLink> Links)> _linkCache = [];
    // File-path link verification (resolved absolute path → exists on disk). Null while a
    // background check is in flight. Populated off the UI thread; reads/writes happen on the
    // UI thread except the one assignment inside the Dispatcher callback in EnsurePathVerified.
    private readonly Dictionary<string, bool> _pathExists = [];
    private readonly HashSet<string> _pathChecking = [];
    private string? _documentDirectory;
    private double _contentWidth;

    // Markdown table column alignment (rendering-only — never mutates buffer text). Maps
    // buffer line -> (buffer column -> pixel width override), stretching the gap before each
    // '|' so columns line up even when cell content has mixed-width (e.g. Japanese) characters.
    private bool _markdownTableAlignEnabled;
    private Dictionary<int, Dictionary<int, double>> _tableColumnOverrides = [];
    private Dictionary<int, double>? _activeLineOverrides;
    // 行の文字列 → 色見本ぶんの文字幅の上書き（null = 色の無い行）。フォント・見本の表示切替で捨てる
    private readonly Dictionary<string, Dictionary<int, double>?> _colorSwatchOverrideCache = new(StringComparer.Ordinal);
    // The detected table blocks for the current text (kept so the cursor's enclosing table can be
    // found without re-scanning on every cursor/mode change).
    private IReadOnlyList<Editor.Core.Editing.MarkdownTableLayout.TableBlock> _tableBlocks = [];
    // While editing (Insert/Replace mode, which also covers the Vim-disabled resting state), the
    // whole table the cursor sits in is shown raw/unaligned. This is that block's line range, or
    // [-1,-1] when no table is being edited. See SetActiveLine for why.
    private int _suppressedTableStart = -1;
    private int _suppressedTableEnd = -1;

    // Folds
    private int[] _visibleLineMap = [];
    private HashSet<int> _closedFoldStarts = [];   // buffer lines with closed fold (▶)
    private HashSet<int> _openFoldStarts = [];     // buffer lines with open fold (▼)
    private int _hoveredFoldLine = -1;             // buffer line currently hovered in fold gutter

    // Scrollbar
    private bool _showScrollbar = true;

    // Minimap
    private bool _showMinimap = false;
    private bool _showFoldColumn = true;
    private const double MinimapWidth = 80.0;

    // Color column
    private int _colorColumn = 0;

    // Indent guides
    private bool _showIndentGuides = false;
    private int _indentGuideTabStop = 4;

    // 括弧ペアを結ぶ縦線（走査結果は行配列ごとにキャッシュされる）
    private readonly BracketGuideLayout _bracketGuides = new();
    private readonly List<BracketGuideLayout.Row> _bracketGuideRows = [];

    // Color preview swatches
    private bool _showColorPreview = true;

    // List chars
    private bool _showList = false;
    private string _listCharsRaw = "";
    private string _listTab   = "→ ";
    private string _listTrail = "·";
    private string _listEol   = "¶";
    private string _listSpace = "";   // empty = don't show spaces

    // Multi-cursor extra cursors (line, col) pairs — primary cursor is drawn by DrawCursor
    private IReadOnlyList<(int Line, int Col)> _extraCursors = [];

    // Git
    private Dictionary<int, GitLineState> _gitDiff = [];
    private Dictionary<int, EditorBlameLine> _blameLines = [];
    private double _blameColWidth;     // 0 = blame margin hidden (no annotations)
    private int _hoveredBlameLine = -1;
    // 直近の右クリックが blame ガター上だったときの、その行のコミット情報（それ以外は null）。
    // 右クリックメニュー構築時（VimEditorControl.BuildContextMenu）にホストへ渡すため一時的に控える。
    private EditorBlameLine? _rightClickBlame;
    // blame ホバー中のコミット情報ツールチップ（手動開閉）
    private System.Windows.Controls.ToolTip? _blameToolTip;
    // blame カラムのユーザー調整幅（プロセス内共有。0 = 内容に合わせた自動幅）。カラム右端のドラッグで
    // 変更し、他のエディタ／次回の blame 表示でも同じ幅を使う（アプリ再起動で自動幅に戻る）。
    private static double s_blameColUserWidth;
    private bool _blameColResizing;
    private const double BlameColMinWidth = 40;
    private const double BlameColEdgeGrip = 4;  // 右端リサイズハンドルの当たり判定（±px）

    // Changed-since-last-save gutter (independent of git; tracks the on-disk baseline)
    private Dictionary<int, Editor.Core.Editing.SaveLineState> _saveDiff = [];

    // Inlay hints — raw list plus a line-keyed lookup rebuilt on SetInlayHints
    private IReadOnlyList<InlayHint> _inlayHints = [];
    private Dictionary<int, List<InlayHint>> _inlayHintsByLine = [];

    // Semantic tokens — line-keyed lookup: line → list of (startChar, length, brush, tokenType, modifiers)
    private Dictionary<int, List<(int StartChar, int Length, Brush Brush, string TokenType, string[] Modifiers)>> _semanticTokensByLine = [];

    // Document highlights
    private IReadOnlyList<DocumentHighlight>? _documentHighlights;
    private IReadOnlyList<LspDocumentLink> _documentLinks = [];
    private IReadOnlyList<LspCodeLens> _codeLenses = [];
    private IReadOnlyDictionary<int, IReadOnlyList<LspCodeLens>> _codeLensesByLine =
        new Dictionary<int, IReadOnlyList<LspCodeLens>>();
    private readonly List<(Rect Bounds, LspCodeLens Lens)> _codeLensHitRects = [];
    private DiffDecorations _diffDecorations = DiffDecorations.Empty;
    // 差分の行内差分とスクロールバーの印（DiffOverlayRenderer）、印を表示行へ写す対応（OverviewRowMap）。
    private readonly DiffOverlayRenderer _diffOverlay = new();
    private readonly OverviewRowMap _overviewRows = new();
    private bool _codeLensesStale;

    // LSP
    private IReadOnlyList<LspDiagnostic> _diagnostics = [];
    /// <summary>薄字・取り消し線を出す診断が1件でもあるか。無いときは行ごとの照合そのものを省く。</summary>
    private bool _decoratingDiagnostics;
    private Brush? _fadedTextBrush;
    private Brush? _fadedTextBrushSource;
    private IReadOnlyList<LspCompletionItem> _completionItems = [];
    private int _completionSelection = -1;
    private int _completionScrollOffset = 0;
    private LspSignatureHelp? _signatureHelp;
    private IReadOnlyList<LspCodeAction> _codeActionItems = [];
    private int _codeActionsSelection = 0;
    private int _codeActionsScrollOffset = 0;

    public EditorTheme Theme { get; set; } = EditorTheme.Dracula;

    public event Action<double, double>? ScrollChanged;
    /// <summary>キャレットを見える位置へ合わせたが、スクロールは要らなかった。<see cref="ScrollChanged"/> は
    /// 位置が実際に動いたときだけ出す（以前は j/k の1打鍵ごとに出して、見えている範囲の装飾を毎回
    /// 組み直していた）。キャレットの移動そのものに反応したい受け手（ホバーを閉じる、IME の候補窓を
    /// 追従させる）はこちらも購読する。</summary>
    public event Action? CursorRevealedInPlace;
    public event Action<int>? VisibleLinesChanged;
    public event Action? ScrollMetricsChanged;
    public event Action<int, int>? MouseClicked;       // (line, col)
    public event Action<int, int>? MouseRightClicked;  // (line, col)
    public event Action<int, int>? MouseDragging;      // (line, col) during drag
    public event Action? MouseDragEnded;
    public event Action<int>? FoldGutterClicked;       // (bufferLine) fold indicator clicked
    public event Action<int, EditorBlameLine>? BlameClicked;  // (bufferLine, info) blame margin clicked

    /// <summary>直近の右クリックが blame ガター上だった行のコミット情報（それ以外は null）。
    /// 右クリックメニュー構築時にのみ意味を持つ（<see cref="OnMouseRightButtonDown"/> で毎回更新）。</summary>
    public EditorBlameLine? RightClickBlame => _rightClickBlame;
    public event Action<string>? LinkClicked;          // (url) Ctrl+clicked on a detected URL
    public event Action<string>? FileLinkClicked;      // (absolutePath) Ctrl+clicked on a detected file path
    public event Action<string>? DocumentLinkClicked;  // (LSP target) Ctrl+clicked on a document link
    /// <summary>リンクでない識別子の上を Ctrl+クリックした（line, col）。ホストは定義へ移動する
    /// （Rider／VS の Ctrl+Click・Loomo 設計書 §36）。キャレットは先に <see cref="MouseClicked"/> で移っている。</summary>
    public event Action<int, int>? SymbolCtrlClicked;
    public event Action<LspCodeLens>? CodeLensClicked; // (LSP code lens) Ctrl+clicked on its label

    // Brushes/pens for spell underlines — created once (theme-independent). Popup chrome brushes
    // shared with LspOverlayRenderer live in PopupChrome.
    private static readonly SolidColorBrush s_spellBrush  = Freeze(new SolidColorBrush(Color.FromRgb(0x4F, 0x9F, 0xFF)));
    private static readonly Pen             s_spellPen    = FreezePen(new Pen(s_spellBrush, 1.0));

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    private readonly GutterHitTester _gutterHitTester;

    public EditorCanvas()
    {
        ClipToBounds = true;
        // The canvas owns the TextPattern automation peer, so it must also be the
        // keyboard-focus element. Keeping focus on the parent made accessibility
        // clients report an unrelated previously-focused control while the editor
        // visibly had the caret.
        Focusable = true;
        GotKeyboardFocus += (_, _) => EditorCanvasAutomationPeer.NotifyFocusChanged(this);
        // 本文層と上層（EditorCanvas.TextDrawingCache.cs）。下層はこの要素自身の OnRender。
        _layers = new VisualCollection(this) { _textLayer, _overlayLayer };
        _gutterHitTester = new GutterHitTester(HitTestGutterLine);
        StartCursorBlink();
        RebuildVisualLayout();
    }

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        var peer = new EditorCanvasAutomationPeer(this);
        // UI Automation commonly creates the peer lazily, after the user has
        // already focused the editor. Replay the focus event once the peer is
        // registered; otherwise GetFocusedElement can remain stuck on the
        // previously focused native/input-proxy control indefinitely.
        if (IsKeyboardFocused)
            Dispatcher.BeginInvoke(() =>
            {
                // By the time this runs the canvas may be disconnected (tab closed in the
                // same input cycle), which makes RaiseAutomationEvent throw. Re-resolve the
                // current peer instead of holding this one, and swallow the race — this
                // assembly ships to hosts that have no dispatcher backstop of their own.
                try { EditorCanvasAutomationPeer.NotifyFocusChanged(this); } catch { }
            });
        return peer;
    }

    // ─────────────── Public scroll info ───────────────

    private int TotalVisualLines => Math.Max(1, _visualLines.Length);
    public double TotalContentHeight => TotalVisualLines * _lineHeight;
    public double TotalContentWidth => _contentWidth;
    public double ViewportHeight => RenderSize.Height;
    public double ViewportWidth => RenderSize.Width;

    // The overlay scrollbars sit at the bottom/right edges. When a bar is shown it
    // occupies ScrollbarSize px that text must not scroll under, otherwise the last
    // line / rightmost column ends up hidden behind the bar. These give the height/
    // width actually usable for text, so scroll clamping keeps content clear of the bars.
    private bool HorizontalBarPresent => _showScrollbar && !EffectiveWrapLines && TotalContentWidth > RenderSize.Width + 1;
    private bool VerticalBarPresent => _showScrollbar && TotalContentHeight > RenderSize.Height + 1;
    private double UsableViewportHeight => Math.Max(0, RenderSize.Height - (HorizontalBarPresent ? OverlayRenderer.ScrollbarSize : 0));
    private double UsableViewportWidth => Math.Max(0, RenderSize.Width - (VerticalBarPresent ? OverlayRenderer.ScrollbarSize : 0));

    // Allows scrolling past the last line (like Vim's `~` lines) so the last line can
    // still be moved all the way to the top of the viewport. Without this, `zz` on the
    // last line can't center it once the file end is already at the viewport bottom.
    private double MaxScrollOffsetY
    {
        get
        {
            double natural = TotalContentHeight - UsableViewportHeight;
            return natural <= 0 ? 0 : TotalContentHeight - _lineHeight;
        }
    }

    public double VerticalOffset => _scrollOffsetY;
    public double HorizontalOffset => _scrollOffsetX;
    public bool WrapLines
    {
        get => _wrapLines;
        set
        {
            if (_wrapLines == value) return;
            _wrapLines = value;
            RebuildVisualLayout();
            InvalidateVisual();
        }
    }

    public void UpdateFont(string family, double size)
    {
        var fontFamily = EditorFonts.Create(family);
        _typeface = new Typeface(fontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        _italicTypeface = new Typeface(fontFamily, FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);
        _fontSize = size;
        _charWidth = 0;
        _charWidthCache.Clear();
        _textBoundaryCache.Clear();
        _colorSwatchOverrideCache.Clear();
        InvalidateLineExtents(); // char widths changed — invalidate cached extent
        MeasureChar();
        RecomputeTableOverrides();
        RebuildVisualLayout();
        InvalidateVisual();
    }

    /// <summary>
    /// When true (set by the host for .md/.markdown files), GFM table rows are visually
    /// realigned on render — the gap before each '|' is stretched so columns line up even when
    /// cells mix half-width and full-width (e.g. Japanese) characters. The buffer text itself is
    /// never modified.
    /// </summary>
    public bool MarkdownTableAlignEnabled
    {
        get => _markdownTableAlignEnabled;
        set
        {
            if (_markdownTableAlignEnabled == value) return;
            _markdownTableAlignEnabled = value;
            RecomputeTableOverrides();
            RebuildVisualLayout();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Begin a batch of state updates. While batching, <see cref="RebuildVisualLayout"/> calls
    /// from the various Set/Show methods are coalesced and deferred until <see cref="EndBatch"/>,
    /// so a single edit rebuilds the visual layout once rather than several times.
    /// </summary>
    public void BeginBatch() => _batchingLayout = true;

    /// <summary>Ends a batch started by <see cref="BeginBatch"/>, applying a single layout rebuild if needed.</summary>
    public void EndBatch()
    {
        _batchingLayout = false;
        if (_layoutDirtyDuringBatch)
        {
            _layoutDirtyDuringBatch = false;
            RebuildVisualLayout();
            // Any SetCursor() during the batch computed scroll against the stale layout;
            // recompute now that the visual lines are rebuilt.
            EnsureCursorVisible();
        }
        InvalidateVisual();
    }

    public void SetLines(string[] lines)
    {
        if (ReferenceEquals(_lines, lines))
            return;

        _lines = lines.Length > 0 ? lines : [""];
        _hasLongLine = _lines.Any(line => line.Length > LongLineCharacterThreshold);
        // A TextBuffer snapshot is a new array after every edit, but almost all of its line
        // strings are unchanged. Keep those measurements and discard only stale line text.
        // This also bounds the cache to the current document instead of clearing it globally.
        // 掃除は溜まってからまとめて行う：打鍵ごとに全行の集合を作っていた（7500行で 1打鍵 0.4ms）。
        // 1打鍵で増える古い項目は高々数行なので、行数＋余裕を超えたときだけ掃けば上限は保たれる。
        if (_textBoundaryCache.Count > _lines.Length + TextBoundaryCacheSlack)
        {
            var currentLines = _lines.ToHashSet(StringComparer.Ordinal);
            foreach (string cachedLine in _textBoundaryCache.Keys.ToArray())
                if (!currentLines.Contains(cachedLine))
                    _textBoundaryCache.Remove(cachedLine);
        }
        RecomputeLineNumberWidth();
        RecomputeTableOverrides();
        RebuildVisualLayout();
        InvalidateVisual();
        EditorCanvasAutomationPeer.NotifyTextChanged(this);
    }

    /// <summary>
    /// Directory used to resolve relative file-path links to absolute paths (the directory of
    /// the document being edited). Setting it to a new value discards cached path-existence
    /// results so links are re-verified against the new base directory.
    /// </summary>
    public string? DocumentDirectory
    {
        get => _documentDirectory;
        set
        {
            if (string.Equals(_documentDirectory, value, StringComparison.OrdinalIgnoreCase))
                return;
            _documentDirectory = value;
            _pathExists.Clear();
            _pathChecking.Clear();
            InvalidateVisual();
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive == value) return; _isActive = value; InvalidateVisual(); }
    }

    public void SetCursor(CursorPosition cursor) { if (_cursor == cursor) return; _cursor = cursor; UpdateSuppressedTableRange(); EnsureCursorVisible(); InvalidateVisual(); EditorCanvasAutomationPeer.NotifySelectionChanged(this); }
    public void SetExtraCursors(IReadOnlyList<(int Line, int Col)> cursors) { _extraCursors = cursors; InvalidateVisual(); }
    public void SetSelection(Selection? sel) { if (_selection == sel) return; _selection = sel; InvalidateVisual(); EditorCanvasAutomationPeer.NotifySelectionChanged(this); }
    public void SetMode(VimMode mode) { _mode = mode; UpdateSuppressedTableRange(); InvalidateVisual(); }

    public void SetFolds(int[] visibleLineMap, IEnumerable<int> closedFoldStarts, IEnumerable<int> openFoldStarts)
    {
        _visibleLineMap = visibleLineMap;
        _closedFoldStarts = [.. closedFoldStarts];
        _openFoldStarts = [.. openFoldStarts];
        RebuildVisualLayout();
        InvalidateVisual();
    }
    public void SetGitDiff(Dictionary<int, GitLineState> diff)
    {
        _gitDiff = diff;
        InvalidateVisual();
    }

    public Dictionary<int, GitLineState>? GetGitDiff() => _gitDiff;

    /// <summary>
    /// 左右並びの差分表示の装飾（行の背景と空き行）。空き行の配置が変わったときだけ行レイアウトを
    /// 組み直し、画面の一番上に見えている本文行はその場に留める（注釈行と同じ）。
    /// </summary>
    public void SetDiffDecorations(DiffDecorations? decorations)
    {
        decorations ??= DiffDecorations.Empty;
        var previous = _diffDecorations;
        _diffDecorations = decorations;
        if (!previous.HasSameSpacers(decorations))
        {
            var anchor = CaptureTopLineAnchor();
            RebuildVisualLayout();
            RestoreTopLineAnchor(anchor);
        }
        InvalidateVisual();
    }

    public DiffDecorations DiffDecorations => _diffDecorations;

    /// <summary>スクロールバーの印（差分・診断）用の、バッファ行 → 表示行の対応（行レイアウトが変われば作り直す）。</summary>
    private OverviewRowMap OverviewRows => _overviewRows.Update(_visualLines, Math.Max(1, _lines.Length));

    /// <summary>表示行ごとの差分の種別から作った、スクロールバーの印（キャッシュ付き）。</summary>
    internal IReadOnlyList<DiffOverviewMark> CurrentDiffMarks()
        => _diffOverlay.Marks(_visualLines, _diffDecorations, OverviewRows);

    /// <summary>
    /// 表示行 <paramref name="visualLine"/>（バッファ行 <paramref name="line"/> の1区間）へ、行内差分の範囲を塗る。
    /// 行の背景を描いた直後・本文を描く前に呼ぶ（文字の下に敷く）。右端は本文の領域（ミニマップの手前）まで。
    /// </summary>
    private void DrawDiffInlineChanges(
        DrawingContext dc, int visualLine, VisualLineSegment segment, int line, DiffDecorationKind kind,
        string lineText, double y, double textLeft, Size size)
    {
        if (!_diffDecorations.InlineChanges.TryGetValue(line, out var ranges) || ranges.Count == 0) return;
        // 巨大な1行では桁の実測をしない（本文の描画と同じ打ち切り）。
        if (lineText.Length > LongLineCharacterThreshold) return;

        // 折り返しているときは、この表示行が受け持つ桁の区間だけを塗る。
        int segmentEnd = lineText.Length;
        if (EffectiveWrapLines && visualLine + 1 < TotalVisualLines)
        {
            var next = GetVisualSegment(visualLine + 1);
            if (next.BufferLine == line && next.IsContinuation && !next.IsVirtualRow)
                segmentEnd = next.StartColumn;
        }

        double textRight = size.Width - (_showMinimap ? MinimapWidth : 0);
        DiffOverlayRenderer.DrawInlineChanges(
            dc, ranges,
            kind switch
            {
                DiffDecorationKind.Added => Theme.DiffAddedChangeBg,
                DiffDecorationKind.Modified => Theme.DiffModifiedChangeBg,
                _ => Theme.DiffRemovedChangeBg,
            },
            segment.StartColumn, segmentEnd,
            column => textLeft + GetVisualX(lineText, column) - _scrollOffsetX,
            y, _lineHeight, textLeft, textRight);
    }

    /// <summary>Sets the per-line changed-since-save state for the change bar drawn at the
    /// right edge of the gutter (flush against the text).</summary>
    public void SetSaveDiff(Dictionary<int, Editor.Core.Editing.SaveLineState> diff)
    {
        _saveDiff = diff;
        InvalidateVisual();
    }

    public void SetInlayHints(IReadOnlyList<InlayHint> hints)
    {
        _inlayHints = hints;
        _inlayHintsByLine = [];
        foreach (var h in hints)
        {
            if (!_inlayHintsByLine.TryGetValue(h.Position.Line, out var list))
                _inlayHintsByLine[h.Position.Line] = list = [];
            list.Add(h);
        }
        InvalidateVisual();
    }

    public void SetBlameLines(Dictionary<int, EditorBlameLine>? blame)
    {
        _blameLines = blame ?? [];
        _hoveredBlameLine = -1;
        CloseBlameToolTip();
        _blameColWidth = ComputeBlameColumnWidth();
        // カラムの分だけ本文幅が変わる（折り返し幅・可視桁数に影響）ので、再描画に加えて再レイアウトも要求する。
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>blame 左カラムの幅（px）。最長の注釈テキスト幅＋左右パディング。注釈なしなら 0（カラム非表示）。</summary>
    private double ComputeBlameColumnWidth()
    {
        if (_blameLines.Count == 0) return 0;
        if (s_blameColUserWidth > 0) return s_blameColUserWidth;  // ドラッグで調整済みならその幅
        MeasureChar();
        double max = 0;
        foreach (var info in _blameLines.Values)
        {
            double w = 0;
            foreach (var ch in info.Display)
                w += CharW(ch);
            if (w > max) max = w;
        }
        return max + 12; // 左右 6px ずつの余白
    }

    public void SetDocumentHighlights(IReadOnlyList<DocumentHighlight>? highlights)
    {
        _documentHighlights = highlights ?? [];
        InvalidateVisual();
    }

    public void SetDocumentLinks(IReadOnlyList<LspDocumentLink>? links)
    {
        _documentLinks = links ?? [];
        InvalidateVisual();
    }

    public void SetCodeLenses(IReadOnlyList<LspCodeLens>? lenses)
    {
        // 未解決のレンズ（Title も Command もまだ無い）でも<b>行だけは確保する</b>。行の位置は
        // サーバーの一覧応答の時点で確定していて、解決の完了はずっと後だから——実測で、開いてから
        // 範囲が届くのが 0.5 秒、全件の codeLens/resolve が終わるのが 3.2 秒。解決を待ってから
        // 行を挿すと、本文を読み始めた頃に全宣言の下が一斉にずれる。ラベルは解決後に入るだけで、
        // 行レイアウトはもう動かない。
        _codeLenses = lenses ?? [];
        var previousLines = _codeLensesByLine;
        _codeLensesByLine = _codeLenses
            .Where(lens => lens.Range.Start.Line >= 0)
            .GroupBy(lens => lens.Range.Start.Line)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<LspCodeLens>)group.ToArray());
        _codeLensHitRects.Clear();

        // レンズが載る行が増減したときだけ行レイアウトを組み直す。タイトルだけが変わった
        // 再解決では行数は変わらないので、スクロール指標の再計算まで走らせない。
        if (!SameLines(previousLines, _codeLensesByLine))
        {
            // 画面の一番上に見えている本文行を<b>同じ高さに留める</b>。スクロール位置は画素なので、
            // 何もしないと画面より上に注釈行が入っただけで、読んでいる場所ごと下へ流れる
            // （タブのスクロール位置を復元して開くホストでは、これが開いた直後の一番大きな動き）。
            var anchor = CaptureTopLineAnchor();
            RebuildVisualLayout();
            RestoreTopLineAnchor(anchor);
        }

        InvalidateVisual();

        static bool SameLines(
            IReadOnlyDictionary<int, IReadOnlyList<LspCodeLens>> a,
            IReadOnlyDictionary<int, IReadOnlyList<LspCodeLens>> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var line in a.Keys)
                if (!b.ContainsKey(line)) return false;
            return true;
        }
    }

    /// <summary>いま出している CodeLens が古い（行が増減した直後で、取り直しの最中）か。
    /// 消すと本文が跳ねるので<b>薄く残す</b>。押せなくするのは、旧行のラベルを押すと
    /// 別の宣言に対して実行されうるため。</summary>
    public void SetCodeLensesStale(bool stale)
    {
        if (_codeLensesStale == stale) return;
        _codeLensesStale = stale;
        InvalidateVisual();
    }

    public void SetSemanticTokens(SemanticToken[] tokens)
    {
        _semanticTokensByLine = [];
        foreach (var tok in tokens)
        {
            // null brush = the server classified this token (variable/parameter/property) but we
            // render it in the default foreground. Store it as an explicit Foreground override so
            // that, when merged with regex tokens, it wins over heuristic guesses (e.g. PascalCase→Type).
            var brush = SemanticTokenTypeToBrush(tok.TokenType) ?? Theme.Foreground;
            if (!_semanticTokensByLine.TryGetValue(tok.Line, out var list))
                _semanticTokensByLine[tok.Line] = list = [];
            list.Add((tok.StartChar, tok.Length, brush, tok.TokenType, tok.Modifiers ?? []));
        }
        // Pre-sort each line's tokens by start column so the render loop needs no LINQ allocation per frame.
        foreach (var list in _semanticTokensByLine.Values)
            list.Sort((a, b) => a.StartChar.CompareTo(b.StartChar));
        InvalidateVisual();
    }

    private Brush? SemanticTokenTypeToBrush(string tokenType) => tokenType switch
    {
        "namespace"                          => Theme.TokenType,
        "class" or "struct" or "enum"
            or "interface" or "type"
            or "typeParameter"               => Theme.TokenType,
        "function" or "method"               => Theme.TokenFunction,
        "keyword" or "modifier"              => Theme.TokenKeyword,
        "string" or "regexp"                 => Theme.TokenString,
        "number"                             => Theme.TokenNumber,
        "comment"                            => Theme.TokenComment,
        "decorator" or "attribute"           => Theme.TokenAttribute,
        "macro" or "operator"               => Theme.TokenKeyword,
        "variable" or "parameter"
            or "property" or "enumMember"
            or "event"                       => null,  // use default foreground (no override)
        _                                    => null
    };

    /// <summary>
    /// 字句の色分けを差し替える。構文エンジンは同じ版の本文には同じ配列を返すので、同じ配列なら何もしない
    /// ——キャレットが動くたびに全行ぶんの索引と並べ替えを作り直していた（7500行の .cs で 1打鍵 2〜3ms）。
    /// 索引は作らず配列のまま持ち、行の位置は描画のときに引く（<see cref="TokensForLine"/>）。
    /// </summary>
    public void SetTokens(LineTokens[] tokens)
    {
        if (ReferenceEquals(_tokens, tokens)) return;
        _tokens = tokens;
        _tokensDense = IsDense(tokens);
        _tokensByLine = null;
        _sortedTokens.Clear();
        InvalidateVisual();

        // ファイル全体の結果は行 i が添字 i にある。範囲だけの結果（大きなファイルの可視範囲）は飛び飛びなので索引を引く。
        static bool IsDense(LineTokens[] tokens)
        {
            for (int i = 0; i < tokens.Length; i++)
                if (tokens[i].Line != i) return false;
            return true;
        }
    }

    /// <summary>その行の字句（開始桁の順）。無ければ null。</summary>
    private SyntaxToken[]? TokensForLine(int line)
    {
        SyntaxToken[]? raw;
        if (_tokensDense)
        {
            if ((uint)line >= (uint)_tokens.Length) return null;
            raw = _tokens[line].Tokens;
        }
        else
        {
            _tokensByLine ??= BuildIndex(_tokens);
            if (!_tokensByLine.TryGetValue(line, out raw)) return null;
        }
        if (raw.Length < 2 || IsSorted(raw)) return raw;
        if (!_sortedTokens.TryGetValue(raw, out var sorted))
            _sortedTokens[raw] = sorted = raw.OrderBy(t => t.StartColumn).ToArray();
        return sorted;

        static Dictionary<int, SyntaxToken[]> BuildIndex(LineTokens[] tokens)
        {
            var index = new Dictionary<int, SyntaxToken[]>(tokens.Length);
            foreach (var lineTokens in tokens)
                index[lineTokens.Line] = lineTokens.Tokens;
            return index;
        }

        static bool IsSorted(SyntaxToken[] tokens)
        {
            for (int i = 1; i < tokens.Length; i++)
                if (tokens[i].StartColumn < tokens[i - 1].StartColumn) return false;
            return true;
        }
    }
    /// <summary>文字どおりの語の当たり（検索バー）。長さはどれも語の長さ。</summary>
    public void SetSearchMatches(List<CursorPosition> matches, string pattern) =>
        SetSearchMatches(matches.ConvertAll(m => new SearchMatch(m.Line, m.Column, pattern.Length)), pattern);

    /// <summary>当たりごとに長さを持つ塗り（Vim の正規表現の検索）。</summary>
    public void SetSearchMatches(IReadOnlyList<SearchMatch> matches, string pattern)
    {
        _searchPattern = pattern;
        _searchMatchesByLine = [];
        foreach (var match in matches)
        {
            if (!_searchMatchesByLine.TryGetValue(match.Line, out var lineMatches))
                _searchMatchesByLine[match.Line] = lineMatches = [];
            lineMatches.Add(match);
        }
        InvalidateVisual();
    }
    public void SetSubstitutePreview(IReadOnlyDictionary<int, string>? previewLines)
    {
        _substitutePreviewLines = previewLines ?? new Dictionary<int, string>();
        InvalidateVisual();
    }
    public void ShowLineNumbers(bool show)
    {
        _showLineNumbers = show;
        RebuildVisualLayout();
        InvalidateVisual();
    }
    public void ShowRelativeLineNumbers(bool relative)
    {
        _relativeNumber = relative;
        InvalidateVisual();
    }

    public void SetScrollOff(int scrollOff) { _scrollOff = Math.Max(0, scrollOff); }

    public void SetScrollbar(bool show)
    {
        if (_showScrollbar == show) return;
        _showScrollbar = show;
        InvalidateVisual();
    }

    /// <summary>行番号の右の折りたたみ印の列を出すか。切ると列の幅ごと無くなり、本文が左へ寄る。</summary>
    public void SetFoldColumn(bool show)
    {
        if (_showFoldColumn == show) return;
        _showFoldColumn = show;
        RebuildVisualLayout();
        InvalidateVisual();
    }

    public void SetMinimap(bool show)
    {
        if (_showMinimap == show) return;
        _showMinimap = show;
        RebuildVisualLayout();
        InvalidateVisual();
    }

    public void SetColorColumn(int col)
    {
        if (_colorColumn == col) return;
        _colorColumn = col;
        InvalidateVisual();
    }

    public void SetIndentGuides(bool show, int tabStop)
    {
        if (_showIndentGuides == show && _indentGuideTabStop == tabStop) return;
        _showIndentGuides = show;
        _indentGuideTabStop = Math.Max(1, tabStop);
        InvalidateVisual();
    }

    /// <summary>括弧ペアを結ぶ縦線の表示と、括弧を数えるときの言語の目印（コメント/文字列）。</summary>
    public void SetBracketGuides(bool show, BracketGuideSyntax? syntax)
    {
        if (!_bracketGuides.Configure(show, syntax)) return;
        InvalidateVisual();
    }

    public void SetColorPreview(bool show)
    {
        if (_showColorPreview == show) return;
        _showColorPreview = show;
        // 見本の有無で色テキストの後ろの文字の位置が変わる
        _colorSwatchOverrideCache.Clear();
        InvalidateLineExtents();
        RebuildVisualLayout();
        InvalidateVisual();
    }

    public void SetList(bool show, string listchars)
    {
        if (_showList == show && _listCharsRaw == listchars) return;
        _showList = show;
        _listCharsRaw = listchars;
        // Parse "tab:→ ,trail:·,eol:¶,space:·"
        _listTab = "→ "; _listTrail = "·"; _listEol = "¶"; _listSpace = "";
        foreach (var part in listchars.Split(','))
        {
            int colon = part.IndexOf(':');
            if (colon < 0) continue;
            var key = part[..colon].Trim();
            var val = part[(colon + 1)..];
            switch (key)
            {
                case "tab":   _listTab   = val; break;
                case "trail": _listTrail = val; break;
                case "eol":   _listEol   = val; break;
                case "space": _listSpace = val; break;
            }
        }
        InvalidateVisual();
    }

    public void SetDiagnostics(IReadOnlyList<LspDiagnostic> diagnostics)
    {
        _diagnostics = diagnostics;
        _decoratingDiagnostics = diagnostics.Any(d => !DiagnosticDecorations.DrawsSquiggle(d));
        InvalidateVisual();
    }

    // Spell check errors: line → list of (startCol, endCol) spans
    private Dictionary<int, IReadOnlyList<(int Start, int End)>> _spellErrors = [];

    public void SetSpellErrors(Dictionary<int, IReadOnlyList<(int Start, int End)>> errors)
    {
        _spellErrors = errors;
        InvalidateVisual();
    }

    // 入力の先読み。キャレットの先に薄く出す 1 行分の提案（本文ではないので、
    // 保存にも検索にも一切入らない）。
    private string? _inlineSuggestionText;
    private int _inlineSuggestionLine = -1;
    private int _inlineSuggestionColumn;

    /// <summary>キャレットの先に薄く出す提案を差し替える。<paramref name="text"/> が null／空なら消す。</summary>
    public void SetInlineSuggestion(string? text, int line, int column)
    {
        if (string.IsNullOrEmpty(text))
        {
            if (_inlineSuggestionText is null) return;
            _inlineSuggestionText = null;
            _inlineSuggestionLine = -1;
            InvalidateVisual();
            return;
        }

        if (_inlineSuggestionText == text && _inlineSuggestionLine == line && _inlineSuggestionColumn == column)
            return;

        _inlineSuggestionText = text;
        _inlineSuggestionLine = line;
        _inlineSuggestionColumn = column;
        InvalidateVisual();
    }

    /// <summary>提案を本文と同じ字形で、薄く描く。色はテーマの前景をそのまま薄めたもの
    /// ——固定色にすると、明るいテーマで見えなくなるか、暗いテーマで主張しすぎる。</summary>
    private void DrawInlineSuggestion(
        DrawingContext dc, GlyphMetrics metrics, int lineIndex, string lineText, double y, double textLeft)
    {
        if (_inlineSuggestionText is null || _inlineSuggestionLine != lineIndex) return;

        // キャレットが提案の起点から離れたら描かない。マウスクリックのように
        // 提案を作った経路を通らない移動でも、ずれた場所に薄い文字が残らないための最後の砦。
        if (_cursor.Line != _inlineSuggestionLine || _cursor.Column != _inlineSuggestionColumn) return;

        int col = Math.Min(_inlineSuggestionColumn, lineText.Length);
        double x = textLeft + metrics.GetVisualX(lineText, col) - _scrollOffsetX;

        var ft = metrics.FormatText(_inlineSuggestionText, Theme.Foreground);
        dc.PushOpacity(InlineSuggestionOpacity);
        dc.DrawText(ft, new Point(x, y));
        dc.Pop();
    }

    /// <summary>提案の薄さ。読めるが本文と見分けがつく、の線。</summary>
    private const double InlineSuggestionOpacity = 0.42;

    // Full-width space / trailing whitespace markers: line → list of issues (see 'highlightwhitespace')
    private Dictionary<int, List<WhitespaceIssue>> _whitespaceIssues = [];

    public void SetWhitespaceIssues(Dictionary<int, List<WhitespaceIssue>> issues)
    {
        _whitespaceIssues = issues;
        InvalidateVisual();
    }

    private IReadOnlyDictionary<int, IReadOnlyList<LineHighlightSpan>> _lineHighlights =
        new Dictionary<int, IReadOnlyList<LineHighlightSpan>>();

    /// <summary>ホストが指定した範囲の強調。文字の絵（作り置き）には触らず、下層の背景だけを塗り直す。</summary>
    public void SetLineHighlights(IReadOnlyDictionary<int, IReadOnlyList<LineHighlightSpan>> highlights)
    {
        if (highlights.Count == 0 && _lineHighlights.Count == 0) return;
        _lineHighlights = highlights;
        InvalidateVisual();
    }

    public void SetCompletionItems(IReadOnlyList<LspCompletionItem> items, int selection, int scrollOffset = 0)
    {
        _completionItems = items;
        _completionSelection = selection;
        _completionScrollOffset = scrollOffset;
        InvalidateVisual();
    }

    public void SetSignatureHelp(LspSignatureHelp? help)
    {
        _signatureHelp = help;
        InvalidateVisual();
    }

    public void SetCodeActions(IReadOnlyList<LspCodeAction> items, int selection, int scrollOffset = 0)
    {
        if (_codeActionItems.Count == 0 && items.Count == 0) return;
        _codeActionItems = items;
        _codeActionsSelection = selection;
        _codeActionsScrollOffset = scrollOffset;
        InvalidateVisual();
    }

    public void SetImeCompositionText(string text, int cursor = -1)
    {
        text ??= string.Empty;
        if (_imeCompositionText == text && _imeCompositionCursor == cursor) return;
        _imeCompositionText = text;
        _imeCompositionCursor = cursor;
        InvalidateVisual();
    }

    /// <summary>
    /// Sets the IME clause segmentation for the active composition. <paramref name="starts"/>
    /// holds the character offset of each clause start (including 0); the focused clause
    /// is [targetStart, targetEnd). Pass an empty array / -1 to clear.
    /// </summary>
    public void SetImeClauses(int[]? starts, int targetStart, int targetEnd)
    {
        starts ??= [];
        if (_imeClauseStarts.AsSpan().SequenceEqual(starts)
            && _imeTargetClauseStart == targetStart && _imeTargetClauseEnd == targetEnd) return;
        _imeClauseStarts = starts;
        _imeTargetClauseStart = targetStart;
        _imeTargetClauseEnd = targetEnd;
        InvalidateVisual();
    }
    public void SetImeCandidates(IReadOnlyList<string>? candidates, int selectedIndex)
    {
        var next = candidates?
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .ToArray() ?? [];

        int nextSelection = next.Length == 0 ? -1 : Math.Clamp(selectedIndex, 0, next.Length - 1);

        if (_imeCandidateSelection == nextSelection && _imeCandidates.SequenceEqual(next))
            return;

        _imeCandidates = next;
        _imeCandidateSelection = nextSelection;
        InvalidateVisual();
    }

    public double CharWidth => _charWidth;

    /// <summary>
    /// Maps a sticky source column to the closest character cell on another line using the
    /// actual rendered X coordinate. Markdown table alignment overrides are included for both
    /// lines, so j/k follows the pipes and cells as they appear rather than their buffer columns.
    /// </summary>
    public int ResolveVerticalColumn(int sourceLine, int sourceColumn, int targetLine, int maxColumn)
    {
        if (_lines.Length == 0) return 0;

        sourceLine = Math.Clamp(sourceLine, 0, _lines.Length - 1);
        targetLine = Math.Clamp(targetLine, 0, _lines.Length - 1);
        string sourceText = _lines[sourceLine];
        string targetText = _lines[targetLine];

        SetActiveLine(sourceLine);
        double goalX = GetVisualX(sourceText, Math.Clamp(sourceColumn, 0, sourceText.Length));

        SetActiveLine(targetLine);
        int column = VisualXToCol(targetText, goalX);
        return Math.Clamp(column, 0, maxColumn);
    }
    public double LineHeight => _lineHeight;
    public int VisibleLines => Math.Max(1, _visibleLines);
    public int FirstVisibleLine => _lineHeight <= 0 ? 0 : (int)(_scrollOffsetY / _lineHeight);
    public int LastVisibleLine => Math.Min(TotalVisualLines - 1, FirstVisibleLine + _visibleLines);
    public (int FirstLine, int LastLine) GetVisibleBufferLineRange()
    {
        int firstVisualLine = FirstVisibleLine;
        int lastVisualLine = LastVisibleLine;
        int firstBufferLine = int.MaxValue;
        int lastBufferLine = 0;

        for (int i = firstVisualLine; i <= lastVisualLine; i++)
        {
            var segment = GetVisualSegment(i);
            if (segment.IsSpacer) continue;   // 末尾の空き行は「どの行でもない」番号を持つ
            firstBufferLine = Math.Min(firstBufferLine, segment.BufferLine);
            lastBufferLine = Math.Max(lastBufferLine, segment.BufferLine);
        }

        return firstBufferLine == int.MaxValue
            ? (0, 0)
            : (firstBufferLine, lastBufferLine);
    }

    public void ScrollTo(double offsetY, double offsetX = 0)
    {
        double previousOffsetY = _scrollOffsetY;
        double maxOffsetY = MaxScrollOffsetY;
        double maxOffsetX = EffectiveWrapLines
            ? 0
            : Math.Max(0, TotalContentWidth - UsableViewportWidth);
        _scrollOffsetY = Math.Clamp(offsetY, 0, maxOffsetY);
        _scrollOffsetX = EffectiveWrapLines ? 0 : Math.Clamp(offsetX, 0, maxOffsetX);
        AnimateScrollFrom(previousOffsetY);
        ScrollChanged?.Invoke(_scrollOffsetY, _scrollOffsetX);
        InvalidateVisual();
    }

    private void RebuildVisualLayout()
    {
        // Defer while batching — EndBatch() performs a single rebuild.
        if (_batchingLayout) { _layoutDirtyDuringBatch = true; return; }

        MeasureChar();
        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
        double minimapReserve = _showMinimap ? MinimapWidth : 0;
        double availableTextWidth = Math.Max(1, RenderSize.Width - gutterWidth - minimapReserve);

        _visualLayoutTextWidth = availableTextWidth;
        _visualLayoutGutterWidth = gutterWidth;

        var visibleLines = _visibleLineMap.Length > 0
            ? _visibleLineMap
            : Enumerable.Range(0, Math.Max(1, _lines.Length)).ToArray();

        var visualLines = new List<VisualLineSegment>(visibleLines.Length);

        // The horizontal extent (maxLineWidth) only matters when not wrapping, and only changes
        // when the line array changes. Reuse the cached value to skip the O(total chars) scan on
        // edits that don't touch text (cursor/mode/fold/line-number toggles).
        bool needMaxWidth = !EffectiveWrapLines;
        bool widthCached = needMaxWidth && ReferenceEquals(_maxLineWidthCacheLines, _lines);
        double maxLineWidth = widthCached ? _cachedMaxLineWidth : 0;
        if (needMaxWidth && !widthCached)
            SyncLineExtents();

        foreach (int lineIndex in visibleLines)
        {
            int safeLine = Math.Clamp(lineIndex, 0, Math.Max(0, _lines.Length - 1));
            string lineText = safeLine < _lines.Length ? _lines[safeLine] : string.Empty;
            SetActiveLine(safeLine);

            // 差分の空き行はこの行の「直前」（注釈行よりさらに上）。反対側の行と高さを揃えるためのもの。
            if (_diffDecorations.SpacersBefore.TryGetValue(safeLine, out int spacers))
                for (int i = 0; i < spacers; i++)
                    visualLines.Add(new VisualLineSegment(safeLine, 0, false, IsSpacer: true));

            // CodeLensの注釈行は宣言行の「直上」に入れる。折り返しがあっても入るのは先頭の
            // ビジュアル行の前だけ＝継続行の間に割り込むことはない。
            if (_codeLensesByLine.ContainsKey(safeLine))
                visualLines.Add(new VisualLineSegment(safeLine, 0, false, IsCodeLens: true));

            if (!EffectiveWrapLines || lineText.Length == 0 || availableTextWidth <= 1)
            {
                if (needMaxWidth && !widthCached)
                    maxLineWidth = Math.Max(maxLineWidth, LineExtent(safeLine));
                visualLines.Add(new VisualLineSegment(safeLine, 0, false));
                continue;
            }

            int startCol = 0;
            bool isContinuation = false;
            while (startCol < lineText.Length)
            {
                visualLines.Add(new VisualLineSegment(safeLine, startCol, isContinuation));
                int segLen = GetWrapSegmentLength(lineText, startCol, availableTextWidth);
                startCol += Math.Max(1, segLen);
                isContinuation = true;
            }
        }

        if (visualLines.Count == 0)
            visualLines.Add(new VisualLineSegment(0, 0, false));

        // 最終行より後ろの空き行（反対側の末尾にだけ行がある）。編集で行が減って、装飾が古い
        // 行番号を指しているあいだも取りこぼさないよう、行数以上の番号はまとめて末尾へ置く。
        int lineCount = Math.Max(1, _lines.Length);
        foreach (var (line, count) in _diffDecorations.SpacersBefore)
        {
            if (line < lineCount) continue;
            for (int i = 0; i < count; i++)
                visualLines.Add(new VisualLineSegment(lineCount, 0, false, IsSpacer: true));
        }

        if (needMaxWidth && !widthCached)
        {
            _cachedMaxLineWidth = maxLineWidth;
            _maxLineWidthCacheLines = _lines;
        }

        _visualLines = visualLines.ToArray();
        _contentWidth = EffectiveWrapLines ? RenderSize.Width : gutterWidth + maxLineWidth;

        ClampScrollOffsets(raiseScrollChanged: true);
        ScrollMetricsChanged?.Invoke();
    }

    private int GetWrapSegmentLength(string lineText, int startCol, double maxWidth)
    {
        if (startCol >= lineText.Length) return 0;
        if (maxWidth <= 0) return 1;

        double width = 0;
        int length = 0;

        for (int i = startCol; i < lineText.Length; i++)
        {
            double chWidth = CharW(lineText[i]);
            if (length > 0 && width + chWidth > maxWidth)
                break;

            width += chWidth;
            length++;

            if (width >= maxWidth)
                break;
        }

        return Math.Max(1, length);
    }

    private (int bpColWidth, int bulbColWidth, int testColWidth, int lineNumWidth, double foldColWidth, int gutterWidth) GetGutterMetrics()
    {
        int glyphColWidth = (int)Math.Max(14.0, _charWidth + 2);
        // ブレークポイントは専用列を持たず**行番号の上**に出す（列を1本減らして本文を左に寄せる）。
        // 行番号を消しているときだけ置き場が無くなるので、そのときに限りガター最左へ逃がす。
        int bpColWidth = _breakpointsEnabled && !_showLineNumbers ? glyphColWidth : 0;
        // 電球（クイックフィックス）列はガター最左（blame の右）。ホストが
        // SetCodeActionBulbEnabled(true) を呼ぶまでは幅 0 ＝列そのものが無い。有効な間は電球が
        // 無い行でも幅を保つ——出た瞬間に本文が右へずれるくらいなら、空の 14px を常に空けておく方がよい。
        int bulbColWidth = _codeActionBulbEnabled ? glyphColWidth : 0;
        // テスト実行列も同じ流儀。ホストが SetTestGlyphsEnabled(true) を呼ぶまでは幅 0。
        // 注記の印（PR のコメント等）はこの列の右側に同居する（EditorCanvas.NoteMarkers.cs）。
        int testColWidth = TestGlyphSubWidth() + NoteMarkerSubWidth();
        int lineNumWidth = _showLineNumbers ? (int)((_lineNumberWidth + 1) * _charWidth) : 0;
        double foldColWidth = _showLineNumbers && _showFoldColumn ? Math.Max(16.0, _charWidth + 4) : 0;
        // blame 左カラム（:Gblame 有効時のみ幅 > 0）はガターの最左に確保する。
        // 各列の並びは blame | (ブレークポイント) | 電球 | テスト | 行番号 | フォールド | 本文
        // （x 位置は _blameColWidth 起点）。
        int gutterWidth = (int)(_blameColWidth + bpColWidth + bulbColWidth + testColWidth + lineNumWidth + foldColWidth);
        return (bpColWidth, bulbColWidth, testColWidth, lineNumWidth, foldColWidth, gutterWidth);
    }

    // 現在のガター幅から作ったヒットテスト境界。列の並びと同じ順で詰めるので、
    // 新しい列を足すときはここと GetGutterMetrics の2箇所だけを見ればよい。
    private GutterHitTester.Boundaries CurrentGutterBoundaries()
    {
        var (bpColWidth, bulbColWidth, testColWidth, lineNumWidth, _, gutterWidth) = GetGutterMetrics();
        return new GutterHitTester.Boundaries(
            _blameColWidth, bpColWidth, bulbColWidth, testColWidth, lineNumWidth, gutterWidth);
    }

    /// <summary>ブレークポイントのグリフを描く帯（左端と幅）。ふつうは行番号列そのもの、
    /// 行番号を消しているときだけ最左の専用列。<see cref="GutterHitTester.TryHitBreakpointGutter"/>
    /// と同じ場所を指していること。</summary>
    private (double Left, double Width) BreakpointBand(int bpColWidth, int bulbColWidth, int testColWidth, int lineNumWidth)
        => bpColWidth > 0
            ? (_blameColWidth, bpColWidth)
            : (_blameColWidth + bpColWidth + bulbColWidth + testColWidth, (double)lineNumWidth);

    private void ClampScrollOffsets(bool raiseScrollChanged)
    {
        double maxOffsetY = MaxScrollOffsetY;
        double maxOffsetX = EffectiveWrapLines
            ? 0
            : Math.Max(0, TotalContentWidth - UsableViewportWidth);

        double newOffsetY = Math.Clamp(_scrollOffsetY, 0, maxOffsetY);
        double newOffsetX = EffectiveWrapLines ? 0 : Math.Clamp(_scrollOffsetX, 0, maxOffsetX);

        bool changed = newOffsetY != _scrollOffsetY || newOffsetX != _scrollOffsetX;
        _scrollOffsetY = newOffsetY;
        _scrollOffsetX = newOffsetX;

        if (raiseScrollChanged && changed)
            ScrollChanged?.Invoke(_scrollOffsetY, _scrollOffsetX);
    }

    /// <summary>
    /// バッファ行に対応する「本文の」ビジュアル行インデックス。折りたたみ・折り返し・CodeLensの
    /// 注釈行をすべて織り込んだ、キャンバスが実際に使っている行番号を返す（畳まれていれば -1）。
    /// ホストが <c>zt</c> 相当の位置合わせをするときは、折りたたみだけから計算すると注釈行の
    /// ぶんだけずれるので、この値を使う。
    /// </summary>
    public int GetTextVisualLine(int bufferLine)
    {
        for (int i = 0; i < _visualLines.Length; i++)
        {
            var segment = _visualLines[i];
            if (!segment.IsVirtualRow && segment.BufferLine == bufferLine)
                return i;
        }
        return -1;
    }

    /// <summary>行番号の上限（本文行に加えてCodeLensの注釈行も含む、実際の表示行数）。</summary>
    public int VisualLineCount => TotalVisualLines;

    /// <summary>いま画面の一番上に見えている本文の位置（バッファ行・折り返し開始列・行内のずれ）。
    /// 行が増減するレイアウト変更を挟んでも同じ場所を見続けるための目印。</summary>
    private readonly record struct TopLineAnchor(int BufferLine, int StartColumn, double Within);

    private TopLineAnchor CaptureTopLineAnchor()
    {
        if (_lineHeight <= 0 || _visualLines.Length == 0) return new TopLineAnchor(-1, 0, 0);
        int top = (int)(_scrollOffsetY / _lineHeight);
        double within = _scrollOffsetY - top * _lineHeight;
        var segment = GetVisualSegment(top);
        return new TopLineAnchor(segment.BufferLine, segment.StartColumn, within);
    }

    private void RestoreTopLineAnchor(TopLineAnchor anchor)
    {
        if (anchor.BufferLine < 0 || _lineHeight <= 0) return;
        for (int i = 0; i < _visualLines.Length; i++)
        {
            var segment = _visualLines[i];
            if (segment.IsVirtualRow || segment.BufferLine != anchor.BufferLine ||
                segment.StartColumn != anchor.StartColumn) continue;
            _scrollOffsetY = i * _lineHeight + anchor.Within;
            ClampScrollOffsets(raiseScrollChanged: true);
            return;
        }
    }

    /// <summary>
    /// ビジュアル行 <paramref name="visualLine"/> に入る時点で、コンフリクトの「こちら側／あちら側」の中にいるか。
    /// 描画のたびに先頭から画面の上端まで全行を舐めていた（ファイルの下の方ほど1フレームが重くなる）ので、
    /// 行配列ごとにマーカーの有無だけ調べ、あるときだけビジュアル行ごとの状態をまとめて作って持つ。
    /// 数え方は従来どおりビジュアル行（畳まれた行は数えない）。
    /// </summary>
    private (bool InOurs, bool InTheirs) ConflictRegionBefore(int visualLine)
    {
        if (!ReferenceEquals(_conflictScanLines, _lines))
        {
            _conflictScanLines = _lines;
            _hasConflictMarkers = Array.Exists(_lines, line => ConflictMarkerKind(line) != 0);
            _conflictStatesVisual = null;
        }
        if (!_hasConflictMarkers) return (false, false);

        if (!ReferenceEquals(_conflictStatesVisual, _visualLines))
        {
            int total = TotalVisualLines;
            var states = new byte[total + 1];
            byte state = 0; // 0=外, 1=こちら側, 2=あちら側
            for (int si = 0; si < total; si++)
            {
                states[si] = state;
                var seg = GetVisualSegment(si);
                if (seg.BufferLine < _lines.Length)
                {
                    switch (ConflictMarkerKind(_lines[seg.BufferLine]))
                    {
                        case 1: state = 1; break;
                        case 2: state = 2; break;
                        case 3: state = 0; break;
                    }
                }
            }
            states[total] = state;
            _conflictStates = states;
            _conflictStatesVisual = _visualLines;
        }
        byte entering = _conflictStates![Math.Clamp(visualLine, 0, _conflictStates.Length - 1)];
        return (entering == 1, entering == 2);

        static int ConflictMarkerKind(string line) =>
            line.StartsWith("<<<<<<<", StringComparison.Ordinal) ? 1
            : line.StartsWith("=======", StringComparison.Ordinal) ? 2
            : line.StartsWith(">>>>>>>", StringComparison.Ordinal) ? 3
            : 0;
    }

    private string[]? _conflictScanLines;
    private bool _hasConflictMarkers;
    private VisualLineSegment[]? _conflictStatesVisual;
    private byte[]? _conflictStates;

    private VisualLineSegment GetVisualSegment(int visualLine)
    {
        if (_visualLines.Length == 0)
            return new VisualLineSegment(0, 0, false);

        int clamped = Math.Clamp(visualLine, 0, _visualLines.Length - 1);
        return _visualLines[clamped];
    }

    private int GetSegmentEndColumn(int visualLine)
    {
        var segment = GetVisualSegment(visualLine);
        int next = visualLine + 1;
        if (next < _visualLines.Length && _visualLines[next].BufferLine == segment.BufferLine)
            return _visualLines[next].StartColumn;

        string lineText = segment.BufferLine < _lines.Length ? _lines[segment.BufferLine] : string.Empty;
        return lineText.Length;
    }

    private int GetVisualLineIndexFromY(double y)
    {
        if (_lineHeight <= 0) return 0;
        int visualLine = (int)((y + _scrollOffsetY) / _lineHeight);
        return Math.Clamp(visualLine, 0, Math.Max(0, TotalVisualLines - 1));
    }

    // ─────────────── Mouse handling ───────────────

    protected override void OnMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        // 3 lines per notch (each notch = 120 units)
        double delta = -(e.Delta / 120.0) * 3 * _lineHeight;
        ScrollTo(_scrollOffsetY + delta, _scrollOffsetX);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _isDragging = false;
        _mouseDownPoint = e.GetPosition(this);

        var point = _mouseDownPoint.Value;

        // Scrollbar drag — the bars overlay everything, so test them first
        if (_showScrollbar && TryBeginScrollbarDrag(point))
        {
            e.Handled = true;
            return;
        }

        // 見出し行（sticky lines）の上の押下は、その宣言へ飛ぶだけ（下に隠れた本文の行を押したことにしない）。
        if (TryClickStickyLine(point))
        {
            e.Handled = true;
            return;
        }

        CaptureMouse();

        // Minimap click — scroll to the clicked position
        if (_showMinimap && point.X >= RenderSize.Width - MinimapWidth)
        {
            int totalLines = Math.Max(1, _lines.Length);
            double lineStripH = Math.Max(1.0, Math.Min(2.0, RenderSize.Height / totalLines));
            double totalMapH  = totalLines * lineStripH;

            double viewportTopLine    = _scrollOffsetY / _lineHeight;
            double viewportCentreLine = viewportTopLine + _visibleLines / 2.0;
            double mapOffsetY = 0;
            if (totalMapH > RenderSize.Height)
            {
                double idealCentre = viewportCentreLine * lineStripH;
                mapOffsetY = Math.Clamp(idealCentre - RenderSize.Height / 2.0, 0, totalMapH - RenderSize.Height);
            }

            double clickedLine = (point.Y + mapOffsetY) / lineStripH;
            double newScrollY = Math.Clamp((clickedLine - _visibleLines / 2.0) * _lineHeight, 0,
                Math.Max(0, TotalContentHeight - RenderSize.Height));
            _scrollOffsetY = newScrollY;
            ClampScrollOffsets(raiseScrollChanged: true);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var boundaries = CurrentGutterBoundaries();
        double gutterWidth = boundaries.GutterWidth;

        // blame カラム右端のリサイズハンドル — ドラッグで幅の変更を開始する（CaptureMouse は取得済み）。
        if (IsOnBlameColEdge(point))
        {
            _blameColResizing = true;
            CloseBlameToolTip();
            e.Handled = true;
            return;
        }

        // Blame margin click (far left) — report the line's commit info to the host.
        if (_gutterHitTester.TryHitBlameGutter(point, boundaries, out int blameClickLine))
        {
            if (blameClickLine >= 0 && _blameLines.TryGetValue(blameClickLine, out var blame))
                BlameClicked?.Invoke(blameClickLine, blame);
            e.Handled = true;
            return;
        }

        // Breakpoint column click — toggle a breakpoint on that line.
        if (TryClickBreakpointColumn(point))
        {
            e.Handled = true;
            return;
        }

        // 注記の印のクリック（テストの列の右側）— 印のある行ならホストに知らせる。
        if (TryClickNoteMarkerColumn(point))
        {
            e.Handled = true;
            return;
        }

        // テスト列のクリック — グリフのある行ならホストにその行のテスト実行を依頼する。
        if (TryClickTestGlyphColumn(point))
        {
            e.Handled = true;
            return;
        }

        // 電球列のクリック — 電球のある行ならホストにクイックフィックスを出させる。
        if (TryClickCodeActionBulbColumn(point))
        {
            e.Handled = true;
            return;
        }

        if (_showLineNumbers && point.X < gutterWidth)
        {
            // Fold column click — check for fold indicator
            if (_gutterHitTester.TryHitFoldGutter(point, boundaries, out int foldClickLine))
            {
                if (foldClickLine >= 0 && (_closedFoldStarts.Contains(foldClickLine) || _openFoldStarts.Contains(foldClickLine)))
                    FoldGutterClicked?.Invoke(foldClickLine);
            }
            e.Handled = true;
            return;
        }

        // A click in the text area takes keyboard focus, and takes it here rather than from
        // the parent's MouseClicked callback: in a host that also embeds a native terminal
        // input proxy, focusing later can leave WPF focus on that proxy even though our caret
        // moved. Deliberately *after* the scrollbar/minimap/gutter branches above — those
        // never moved focus before this element became focusable, and stealing it there
        // would break e.g. typing in the Find bar while dragging the overlay scrollbar.
        System.Windows.Input.Keyboard.Focus(this);

        var (line, col) = HitTest(point);

        // CodeLensは本文に重ならない専用の注釈行に出るので、修飾キー無しのクリックで実行する
        // （行末に重ねていた頃は本文のクリックと区別が付かず、Ctrlが必要だった）。
        if (TryGetCodeLensAt(point, out var codeLens))
        {
            CodeLensClicked?.Invoke(codeLens);
            e.Handled = true;
            return;
        }

        // Ctrl+Click on a detected URL or file path opens it instead of moving the cursor
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
        {
            var documentLink = GetDocumentLinkAt(line, col);
            if (documentLink is not null)
            {
                DocumentLinkClicked?.Invoke(documentLink.Target);
                e.Handled = true;
                return;
            }

            var link = GetLinkAt(line, col);
            if (link != null)
            {
                if (link.Value.Kind == Editor.Core.Text.LinkKind.Url)
                {
                    LinkClicked?.Invoke(link.Value.Text);
                }
                else if (ResolveLinkPath(link.Value.Text) is { } resolved)
                {
                    FileLinkClicked?.Invoke(resolved);
                }
                e.Handled = true;
                return;
            }

            // リンクでなければ、識別子の上なら定義へ。空白や記号の上の Ctrl+クリックは従来どおり
            // ただのクリック（キャレット移動）にする。
            if (SymbolCtrlClicked is not null && IsIdentifierAt(line, col))
            {
                MouseClicked?.Invoke(line, col);
                SymbolCtrlClicked.Invoke(line, col);
                e.Handled = true;
                return;
            }
        }

        MouseClicked?.Invoke(line, col);
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        // ドラッグ・スクロールバー操作などで下の分岐を抜けても、位置だけは常に控えておく
        // （テストグリフが後から届いたときのホバー再評価に使う）。
        TrackMousePoint(point);

        if ((_draggingVScrollbar || _draggingHScrollbar) &&
            e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            UpdateScrollbarDrag(point);
            return;
        }

        // blame カラム幅のリサイズドラッグ中（テキスト選択ドラッグより先に処理する）
        if (_blameColResizing && e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            ResizeBlameColumnTo(point.X);
            return;
        }

        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed && IsMouseCaptured)
        {
            if (!_isDragging && _mouseDownPoint is { } downPoint)
            {
                double dx = Math.Abs(point.X - downPoint.X);
                double dy = Math.Abs(point.Y - downPoint.Y);
                if (dx < SystemParameters.MinimumHorizontalDragDistance &&
                    dy < SystemParameters.MinimumVerticalDragDistance)
                {
                    return;
                }
            }

            _isDragging = true;
            ClearDataTipHover();
            ClearTextHover();
            // Don't fire MouseDragging when dragging in minimap area
            if (!(_showMinimap && point.X >= RenderSize.Width - MinimapWidth))
            {
                var (line, col) = HitTest(point);
                MouseDragging?.Invoke(line, col);
            }
            return;
        }

        // Arrow cursor over the overlay scrollbars — ただし診断の印の上だけは「押せる」ことを
        // 手のひらで示す（印が押せると判るのは見た目だけなので）。
        if (_showScrollbar && IsOverScrollbar(point))
        {
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            ClearDataTipHover();
            ClearTextHover();
            Cursor = DiagnosticMarkAt(point) is not null
                ? System.Windows.Input.Cursors.Hand
                : System.Windows.Input.Cursors.Arrow;
            return;
        }

        // Show pointer cursor over minimap
        if (_showMinimap && point.X >= RenderSize.Width - MinimapWidth)
        {
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            ClearDataTipHover();
            ClearTextHover();
            Cursor = System.Windows.Input.Cursors.Arrow;
            return;
        }

        // 見出し行（sticky lines）の上：押すと宣言へ飛ぶので手のひら。下に隠れた本文のホバーは出さない。
        if (point.Y >= 0 && point.Y < StickyLinesHeight)
        {
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            ClearDataTipHover();
            ClearTextHover();
            Cursor = System.Windows.Input.Cursors.Hand;
            return;
        }

        // Update fold/breakpoint/blame hover state
        var boundaries2 = CurrentGutterBoundaries();

        // blame カラム右端のリサイズハンドル上 — 左右カーソルを出し、他のホバー状態は解除する。
        if (IsOnBlameColEdge(point))
        {
            if (_hoveredBlameLine >= 0) { _hoveredBlameLine = -1; CloseBlameToolTip(); InvalidateVisual(); }
            SetHoveredBreakpointLine(-1);
            SetHoveredTestGlyphLine(-1);
            SetHoveredNoteLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            Cursor = System.Windows.Input.Cursors.SizeWE;
            return;
        }

        // blame 左カラム（最左）のホバー行（注釈のある行だけ）。領域外へ出たら解除して再描画し、
        // コミット情報ツールチップも開閉する。
        bool inBlameGutter = _gutterHitTester.TryHitBlameGutter(point, boundaries2, out int blameLine);
        int blameHover = inBlameGutter && _blameLines.ContainsKey(blameLine) ? blameLine : -1;
        if (blameHover != _hoveredBlameLine)
        {
            _hoveredBlameLine = blameHover;
            UpdateBlameToolTip(blameHover);
            InvalidateVisual();
        }

        // テスト列のホバー（グリフのある行だけ。ツールチップの開閉も含めてここで一括更新する）。
        // 注記の印（テストの列の右側）を先に見る。そこはテストの印の場所ではない。
        bool inNoteGutter = TryHitNoteMarkerColumn(point, out int noteHoverLine);
        SetHoveredNoteLine(inNoteGutter ? noteHoverLine : -1);
        int testHoverLine = -1;
        bool inTestGlyphGutter = !inNoteGutter && _gutterHitTester.TryHitTestGlyphGutter(point, boundaries2, out testHoverLine);
        SetHoveredTestGlyphLine(inTestGlyphGutter ? testHoverLine : -1);

        // 電球列のホバー（電球の出ている行だけ）。
        bool inBulbGutter = _gutterHitTester.TryHitCodeActionBulbGutter(point, boundaries2, out int bulbHoverLine);
        SetCodeActionBulbHovered(inBulbGutter && bulbHoverLine >= 0 && bulbHoverLine == CodeActionBulbLine);

        // ブレークポイントの帯は行番号列そのものなので、**有効なときだけ**問う。
        // 無効なまま問うと、行番号の上でカーソルが手の形になり、押せない場所が押せるように見える。
        if (_breakpointsEnabled && _gutterHitTester.TryHitBreakpointGutter(point, boundaries2, out int bpHoverLine))
        {
            // Hovering over the breakpoint band — show a faint placeholder dot and a hand cursor.
            Cursor = bpHoverLine >= 0 ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
            SetHoveredBreakpointLine(bpHoverLine);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
        }
        else if (inNoteGutter)
        {
            // 注記の印の上 — 印のある行だけ手カーソル。
            Cursor = IsNoteMarkerHovered ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
        }
        else if (inTestGlyphGutter)
        {
            // テスト列上 — グリフのある行だけ手カーソル（押せる行だけを示す）。
            Cursor = _hoveredTestGlyphLine >= 0
                ? System.Windows.Input.Cursors.Hand
                : System.Windows.Input.Cursors.Arrow;
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
        }
        else if (inBulbGutter)
        {
            // 電球列上 — 電球のある行だけ手カーソル（押せる行だけを示す）。
            Cursor = _codeActionBulbHovered
                ? System.Windows.Input.Cursors.Hand
                : System.Windows.Input.Cursors.Arrow;
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
        }
        else if (inBlameGutter)
        {
            // Hovering in blame margin — hand cursor over an annotated (clickable) line.
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            Cursor = blameHover >= 0
                ? System.Windows.Input.Cursors.Hand
                : System.Windows.Input.Cursors.Arrow;
        }
        else if (_showLineNumbers && _gutterHitTester.TryHitFoldGutter(point, boundaries2, out int foldHoverLine))
        {
            // Hovering in fold column
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            bool onFold = foldHoverLine >= 0 && (_closedFoldStarts.Contains(foldHoverLine) || _openFoldStarts.Contains(foldHoverLine));
            Cursor = onFold ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
            int prev = _hoveredFoldLine;
            _hoveredFoldLine = onFold ? foldHoverLine : -1;
            if (_hoveredFoldLine != prev) InvalidateVisual();
        }
        else if (_showLineNumbers && _gutterHitTester.TryHitLineNumberGutter(point, boundaries2, out _))
        {
            // Hovering in line number area
            SetHoveredBreakpointLine(-1);
            ClearDataTipHover();
            ClearTextHover();
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
            Cursor = System.Windows.Input.Cursors.Arrow;
        }
        else
        {
            SetHoveredBreakpointLine(-1);
            if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }

            // Debug DataTip: while stopped, hovering an identifier asks the host to evaluate it.
            UpdateDataTipHover(point);
            // 本文ホバー（型と説明のツールチップ）。常時動く——DataTip と違い停止中に限らない。
            UpdateTextHover(point);

            // CodeLensは修飾キー無しで押せるので、ホバーだけで手の形にする。
            // リンクの類は従来どおり Ctrl+ホバーがクリック可能のサイン。
            bool ctrlDown = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
            bool onLink = TryGetCodeLensAt(point, out _);
            if (!onLink && ctrlDown)
            {
                var (hLine, hCol) = HitTest(point);
                onLink = GetDocumentLinkAt(hLine, hCol) is not null || GetLinkAt(hLine, hCol) != null;
            }
            Cursor = onLink ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.IBeam;
        }
    }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
        _mouseDownPoint = null;
        _blameColResizing = false;
        if (_draggingVScrollbar || _draggingHScrollbar)
        {
            _draggingVScrollbar = false;
            _draggingHScrollbar = false;
        }
        if (_isDragging)
        {
            _isDragging = false;
            MouseDragEnded?.Invoke();
        }
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredFoldLine >= 0) { _hoveredFoldLine = -1; InvalidateVisual(); }
        if (_hoveredBlameLine >= 0) { _hoveredBlameLine = -1; InvalidateVisual(); }
        // ブレークポイントの薄赤丸は、キャンバスの外へ出たら必ず消す（外に残ると赤丸が居座る）。
        SetHoveredBreakpointLine(-1);
        TrackMousePoint(null);
        SetHoveredTestGlyphLine(-1);
        SetHoveredNoteLine(-1);
        SetCodeActionBulbHovered(false);
        CloseBlameToolTip();
        ClearDataTipHover();
        ClearTextHover();
        Cursor = System.Windows.Input.Cursors.IBeam;
    }

    protected override void OnMouseRightButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var point = e.GetPosition(this);

        // 右クリックが blame ガター上なら、その行のコミット情報を控える（メニュー構築でホストへ渡す）。
        _rightClickBlame = null;
        var boundaries = CurrentGutterBoundaries();
        if (_gutterHitTester.TryHitBlameGutter(point, boundaries, out int blameLine)
            && blameLine >= 0 && _blameLines.TryGetValue(blameLine, out var blame))
            _rightClickBlame = blame;

        var (line, col) = HitTest(point);
        MouseRightClicked?.Invoke(line, col);
        // Do not mark as Handled — WPF needs the event to bubble to trigger ContextMenu on MouseRightButtonUp
    }

    // Y座標からバッファ行インデックスを返す（fold-aware）

    // Y座標からバッファ行インデックスを返す（ガタークリック用）
    private int HitTestGutterLine(System.Windows.Point point)
    {
        if (_lineHeight <= 0) return -1;
        int visualLine = GetVisualLineIndexFromY(point.Y);
        var segment = GetVisualSegment(visualLine);
        // 注釈行・空き行にはブレークポイントも折りたたみも無い＝ガターは無反応にする。
        if (segment.IsVirtualRow) return -1;
        if (EffectiveWrapLines && segment.IsContinuation)
            return -1;
        return segment.BufferLine;
    }

    // カーソルのビジュアル行インデックスを返す（fold-aware）
    private int GetCursorVisualLine()
    {
        if (_visualLines.Length == 0) return 0;

        string lineText = _cursor.Line < _lines.Length ? _lines[_cursor.Line] : string.Empty;
        int cursorCol = Math.Clamp(_cursor.Column, 0, lineText.Length);
        int firstForLine = -1;

        for (int i = 0; i < _visualLines.Length; i++)
        {
            var segment = _visualLines[i];
            // 注釈行はキャレットの居場所ではない（同じバッファ行を指すので、外すと1行上にずれる）。
            if (segment.IsVirtualRow || segment.BufferLine != _cursor.Line)
                continue;

            if (firstForLine < 0)
                firstForLine = i;

            int segEnd = GetSegmentEndColumn(i);
            bool isLastForLine = i == _visualLines.Length - 1
                || _visualLines[i + 1].BufferLine != segment.BufferLine;

            if (lineText.Length == 0)
                return i;

            if (cursorCol >= segment.StartColumn &&
                (cursorCol < segEnd || (isLastForLine && cursorCol <= segEnd)))
                return i;
        }

        if (firstForLine >= 0)
            return firstForLine;

        int fallback = Array.FindIndex(_visualLines, s => !s.IsVirtualRow && s.BufferLine >= _cursor.Line);
        return fallback >= 0 ? fallback : _visualLines.Length - 1;
    }

    private (int line, int col) HitTest(System.Windows.Point point) => HitTest(point, insertion: false);

    /// <summary>文字を差し込む位置としての当たり（ファイルのドロップ等）。カーソルと違って行末の後ろ（行の長さ）も返す。
    /// 本文の外（ガター・スクロールバー・キャンバスの外）なら false。</summary>
    internal bool TryHitTestInsertion(System.Windows.Point point, out int line, out int column)
    {
        line = 0;
        column = 0;
        if (_lineHeight <= 0 || _charWidth <= 0)
            return false;
        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
        if (point.X < gutterWidth || point.Y < 0 || point.X > ActualWidth || point.Y > ActualHeight || IsOverScrollbar(point))
            return false;
        (line, column) = HitTest(point, insertion: true);
        return true;
    }

    private (int line, int col) HitTest(System.Windows.Point point, bool insertion)
    {
        if (_lineHeight <= 0 || _charWidth <= 0) return (0, 0);

        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();

        int visualLine = GetVisualLineIndexFromY(point.Y);
        var segment = GetVisualSegment(visualLine);
        int line = segment.BufferLine;
        line = Math.Clamp(line, 0, Math.Max(0, _lines.Length - 1));

        string hitLine = line < _lines.Length ? _lines[line] : string.Empty;
        double visualX = point.X - gutterWidth + (EffectiveWrapLines ? 0 : _scrollOffsetX);

        if (EffectiveWrapLines)
        {
            // segmentText is a substring, so its indices don't match the absolute buffer columns
            // that table overrides are keyed by — skip overrides here rather than mis-apply them.
            _activeLineOverrides = null;
            int segStart = Math.Min(segment.StartColumn, hitLine.Length);
            int segEnd = Math.Min(GetSegmentEndColumn(visualLine), hitLine.Length);
            int segLength = Math.Max(0, segEnd - segStart);
            string segmentText = segLength > 0 ? hitLine.Substring(segStart, segLength) : string.Empty;
            int segCol = VisualXToCol(segmentText, visualX);
            int wrappedMaxCol = insertion ? hitLine.Length : Math.Max(0, hitLine.Length - 1);
            int colWrapped = Math.Clamp(segStart + segCol, 0, wrappedMaxCol);
            return (line, colWrapped);
        }

        SetActiveLine(line);
        int col = VisualXToCol(hitLine, visualX);
        int maxCol = insertion ? hitLine.Length : Math.Max(0, hitLine.Length - 1);
        col = Math.Clamp(col, 0, maxCol);

        return (line, col);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        MeasureChar();
        // FrameworkElement must not return Infinity — clamp to finite values
        double w = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height;
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_lineHeight > 0)
        {
            _visibleLines = (int)(finalSize.Height / _lineHeight) + 2;
            VisibleLinesChanged?.Invoke(_visibleLines);
        }
        if (_charWidth > 0)
        {
            var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
            double minimapReserve = _showMinimap ? MinimapWidth : 0;
            double textAreaWidth = Math.Max(1, finalSize.Width - gutterWidth - minimapReserve);
            _visibleColumns = (int)(textAreaWidth / _charWidth) + 2;
        }

        // 行レイアウトは中身（行・折りたたみ・折り返し・注釈行…）が変わったときにそれぞれの設定口で組み直し済み。
        // ここで要るのは幅が変わったときだけ：InvalidateVisual は配置も無効にするので、無条件に組み直すと
        // カーソルが動くたびに全行（7500行で約 0.3ms）のレイアウトを作り直していた。
        if (NeedsVisualLayoutForWidth(finalSize))
            RebuildVisualLayout();
        return finalSize;
    }

    /// <summary>最後に組んだ行レイアウトが前提にした本文の幅・ガターの幅と、いまの幅がずれているか。
    /// 組み直しは <see cref="RenderSize"/> を読むので、配置中の新しい大きさがまだ反映されていないとき
    /// （<paramref name="finalSize"/> と食い違うとき）も組み直す——従来どおり、次の配置でもう一度合う。</summary>
    private bool NeedsVisualLayoutForWidth(Size finalSize)
    {
        if (finalSize != RenderSize) return true;
        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
        double minimapReserve = _showMinimap ? MinimapWidth : 0;
        double availableTextWidth = Math.Max(1, RenderSize.Width - gutterWidth - minimapReserve);
        return availableTextWidth != _visualLayoutTextWidth || gutterWidth != _visualLayoutGutterWidth;
    }

    /// <summary>1フレームを描く。<paramref name="dc"/> は下層（本文より下）、<paramref name="over"/> は上層
    /// （本文より上）。本文は <see cref="PlaceTextRow"/> で本文層へ置く。重ね順は従来の1枚描きと同じ。</summary>
    private void RenderLayers(DrawingContext dc, DrawingContext over)
    {
        var size = RenderSize;
        MeasureChar();
        _codeLensHitRects.Clear();

        // Background
        dc.DrawRectangle(Theme.Background, null, new Rect(size));

        // Reserve space at the bottom for the horizontal scrollbar so it never
        // overlaps the last line of text. Content (text/gutter/minimap) is clipped
        // to contentBottom; the scrollbars themselves are drawn afterwards.
        bool needHorizBar = _showScrollbar && !EffectiveWrapLines && TotalContentWidth > size.Width + 1;
        double contentBottom = needHorizBar ? Math.Max(0, size.Height - OverlayRenderer.ScrollbarSize) : size.Height;
        var contentClip = new RectangleGeometry(new Rect(0, 0, size.Width, contentBottom));
        contentClip.Freeze();
        dc.PushClip(contentClip);
        over.PushClip(contentClip);
        SetTextLayerClip(new Rect(0, 0, size.Width, contentBottom));

        var (bpColWidth, bulbColWidth, testColWidth, lineNumWidth, foldColWidth, gutterWidth) = GetGutterMetrics();
        double textLeft = gutterWidth;
        var metrics = BuildGlyphMetrics();

        int firstLine = (int)(_scrollOffsetY / _lineHeight);
        int lastLine = Math.Min(TotalVisualLines - 1, firstLine + _visibleLines + 1);
        double baseOffsetX = _scrollOffsetX;

        // Compute matching bracket once — reused for every visible line
        var bracketMatch = FindMatchingBracket(_cursor.Line, _cursor.Column);

        // Conflict marker region tracking — the state entering firstLine
        var (inOursRegion, inTheirsRegion) = ConflictRegionBefore(firstLine);

        // Draw each visible line (vi = visual index, l = buffer line)
        for (int vi = firstLine; vi <= lastLine; vi++)
        {
            var segment = GetVisualSegment(vi);
            int l = segment.BufferLine;
            double y = vi * _lineHeight - _scrollOffsetY;
            if (y + _lineHeight < 0 || y > contentBottom) continue;

            // 差分の空き行——本文も行番号も持たない。沈んだ帯だけを描いて次の行へ。
            if (segment.IsSpacer)
            {
                if (_showLineNumbers)
                    dc.DrawRectangle(Theme.LineNumberBg, null, new Rect(0, y, gutterWidth, _lineHeight));
                if (size.Width > textLeft)
                {
                    var band = new Rect(textLeft, y, size.Width - textLeft, _lineHeight);
                    // 無地の灰色だけ（WinMerge と同じ）。以前は斜線を重ねていたが、片側だけの追加が多いファイルでは
                    // 画面の半分が縞模様になって本文より目立った。空行との見分けは帯の灰色で足りる。
                    dc.DrawRectangle(Theme.DiffSpacerBg, null, band);
                }
                continue;
            }

            // CodeLensの注釈行——本文は持たないので、ガター背景とラベルだけを描いて次の行へ。
            if (segment.IsCodeLens)
            {
                if (_showLineNumbers)
                    dc.DrawRectangle(Theme.LineNumberBg, null, new Rect(0, y, gutterWidth, _lineHeight));

                if (_codeLensesByLine.TryGetValue(l, out var rowLenses) && size.Width > textLeft)
                {
                    dc.PushClip(new RectangleGeometry(new Rect(textLeft, y, size.Width - textLeft, _lineHeight)));
                    try
                    {
                        string declarationText = l < _lines.Length ? _lines[l] : string.Empty;
                        SetActiveLine(l);
                        _scrollOffsetX = baseOffsetX;
                        LspOverlayRenderer.DrawCodeLensRow(dc, Theme, metrics, rowLenses, y, textLeft,
                            declarationText, baseOffsetX, size.Width, _codeLensHitRects,
                            stale: _codeLensesStale);
                    }
                    catch (System.Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"EditorCanvas: failed rendering code lens row {l}: {ex}");
                    }
                    finally
                    {
                        dc.Pop();
                    }
                }
                continue;
            }

            bool isPreviewLine = _substitutePreviewLines.TryGetValue(l, out var previewLine);
            string lineText = isPreviewLine ? previewLine! : l < _lines.Length ? _lines[l] : "";
            // Preview text (from :s) doesn't share column positions with the real buffer line,
            // so table overrides (keyed by real-buffer columns) must not be applied to it.
            SetActiveLine(isPreviewLine ? -1 : l);
            _scrollOffsetX = EffectiveWrapLines ? GetVisualX(lineText, segment.StartColumn) : baseOffsetX;
            bool drawNumberAndFold = !EffectiveWrapLines || !segment.IsContinuation;

            // Current line highlight
            if (l == _cursor.Line && Theme.CurrentLineBg != null && size.Width > textLeft)
                dc.DrawRectangle(Theme.CurrentLineBg, null, new Rect(textLeft, y, size.Width - textLeft, _lineHeight));

            // 差分の行背景（追加／削除）と行内差分。現在行の強調の<b>上に</b>重ねる——現在行の色はどのテーマでも
            // 不透明なので、下に敷くと消える。差分の次/前へ飛ぶとキャレットはまさにその変更行に乗るので、
            // いちばん見たい行で色が消えていた。差分の色は半透明なので、現在行も色味を帯びて見分けられる。
            if (_diffDecorations.Lines.TryGetValue(l, out var diffKind) && size.Width > textLeft)
            {
                // 移動したブロックの行は移動の色にし、行内差分は描かない（DiffDecorations.MovedLines）。
                var moved = _diffDecorations.MovedLines.TryGetValue(l, out var isSource);
                var lineBrush = moved
                    ? (isSource ? Theme.DiffMovedSourceLineBg : Theme.DiffMovedTargetLineBg)
                    : diffKind switch
                    {
                        DiffDecorationKind.Added => Theme.DiffAddedLineBg,
                        DiffDecorationKind.Modified => Theme.DiffModifiedLineBg,
                        _ => Theme.DiffRemovedLineBg,
                    };
                dc.DrawRectangle(lineBrush, null, new Rect(textLeft, y, size.Width - textLeft, _lineHeight));
                // 行内差分（変わった文字だけ濃く）。本文の下に敷くので、ここで描く。
                if (!isPreviewLine && !moved)
                    DrawDiffInlineChanges(dc, vi, segment, l, diffKind, lineText, y, textLeft, size);
            }

            // Debug execution line highlight (the line the debugger is currently stopped at)
            if (_breakpointsEnabled && l == _executionLine && size.Width > textLeft)
                dc.DrawRectangle(ExecutionLineBrush, null, new Rect(textLeft, y, size.Width - textLeft, _lineHeight));

            if (_substitutePreviewLines.ContainsKey(l) && size.Width > textLeft)
                dc.DrawRectangle(Theme.DocumentHighlightBackground, null, new Rect(textLeft, y, size.Width - textLeft, _lineHeight));

            // Conflict marker highlighting
            if (lineText.StartsWith("<<<<<<<", StringComparison.Ordinal))
            {
                DrawConflictBackground(dc, y, textLeft, Theme.ConflictOursHeader);
                inOursRegion = true; inTheirsRegion = false;
            }
            else if (lineText.StartsWith("=======", StringComparison.Ordinal))
            {
                DrawConflictBackground(dc, y, textLeft, Theme.ConflictSeparator);
                inOursRegion = false; inTheirsRegion = true;
            }
            else if (lineText.StartsWith(">>>>>>>", StringComparison.Ordinal))
            {
                DrawConflictBackground(dc, y, textLeft, Theme.ConflictTheirsHeader);
                inOursRegion = false; inTheirsRegion = false;
            }
            else if (inOursRegion)
                DrawConflictBackground(dc, y, textLeft, Theme.ConflictOurs);
            else if (inTheirsRegion)
                DrawConflictBackground(dc, y, textLeft, Theme.ConflictTheirs);

            // Line number gutter
            if (_showLineNumbers)
            {
                dc.DrawRectangle(Theme.LineNumberBg, null, new Rect(0, y, gutterWidth, _lineHeight));
                if (drawNumberAndFold)
                {
                    GutterRenderer.DrawLineNumberAndFold(dc, Theme, metrics, l, y,
                        _blameColWidth, bpColWidth, bulbColWidth, testColWidth, lineNumWidth, foldColWidth,
                        _cursor.Line, _relativeNumber, _lineNumberWidth,
                        _closedFoldStarts, _openFoldStarts, _hoveredFoldLine, _gitDiff,
                        // ブレークポイント（と停止中の矢印）はこの列の上に重なるので、数字は譲る。
                        hideLineNumber: HidesLineNumberForBreakpoint(l),
                        labelFor: _lineNumberLabel);
                }
            }

            // Changed-since-save change bar — flush against the text at the right edge of the
            // gutter, so it reads as a property of the code line (distinct from the git bar,
            // which sits at the far-left edge). Shown even when line numbers are hidden.
            if (drawNumberAndFold)
                GutterRenderer.DrawSaveDiffBar(dc, Theme, _lineHeight, l, y, gutterWidth, _saveDiff);

            // クイックフィックスの電球（blame の右＝ガターの最左）。
            if (_codeActionBulbEnabled && drawNumberAndFold && bulbColWidth > 0)
                DrawCodeActionBulb(dc, l, y, _blameColWidth + bpColWidth, bulbColWidth);

            // テスト実行グリフ（電球列の右）。折り返しの継続行には描かない＝
            // ブレークポイントと同じ「バッファ行の先頭ビジュアル行だけ」の扱い。
            if ((_testGlyphsEnabled || _coverageMarkersEnabled) && drawNumberAndFold && testColWidth > 0)
                DrawTestGlyph(dc, l, y, _blameColWidth + bpColWidth + bulbColWidth, TestGlyphSubWidth());

            // 注記の印（テストの列の右側）。
            if (_noteMarkersEnabled && drawNumberAndFold)
                DrawNoteMarker(dc, l, y, _blameColWidth + bpColWidth + bulbColWidth + TestGlyphSubWidth(), NoteMarkerSubWidth());

            // ブレークポイント／停止中の矢印。行番号の上に重ねる（行番号を消しているときだけ専用列）。
            if (_breakpointsEnabled && drawNumberAndFold)
            {
                var band = BreakpointBand(bpColWidth, bulbColWidth, testColWidth, lineNumWidth);
                if (band.Width > 0)
                    DrawBreakpointGlyph(dc, l, y, band.Left, band.Width);
            }

            // Git blame margin (far-left column of the gutter)
            if (_blameColWidth > 0)
                GutterRenderer.DrawBlameMargin(dc, Theme, metrics, _blameLines, _hoveredBlameLine, l, y, 0, _blameColWidth, drawNumberAndFold);

            var lineClip = new RectangleGeometry(new Rect(textLeft, y, Math.Max(0, size.Width - textLeft), _lineHeight));
            lineClip.Freeze();
            dc.PushClip(lineClip);
            over.PushClip(lineClip);
            // A bug in any single overlay must not tear down the whole render pass (which would
            // crash the host app). Catch per-line, and always Pop the clip so it stays balanced.
            try
            {
                // A bundled file can put megabytes on one physical line. Do not run overlays,
                // syntax segment merging, or WPF formatting for the whole line; all of those
                // are either invisible outside the viewport or scale with the line length.
                if (lineText.Length > LongLineCharacterThreshold)
                {
                    PlaceTextRow(vi, l, segment.StartColumn, lineText, y, textLeft, size.Width);
                    DrawCursor(over, l, y, textLeft, lineText);
                    continue;
                }

                // Selection highlight
                DrawSelection(dc, l, y, textLeft, lineText);

                // ヤンクした範囲の一瞬の光り
                DrawYankFlash(dc, l, y, textLeft, lineText);

                // Search highlights
                DrawSearchHighlights(dc, l, y, textLeft, lineText);

                // Document highlights (LSP)
                LspOverlayRenderer.DrawDocumentHighlights(dc, Theme, metrics, _documentHighlights, l, y, textLeft, lineText, _scrollOffsetX);

                // Full-width space / trailing whitespace markers
                OverlayRenderer.DrawWhitespaceIssues(dc, Theme, metrics, l, y, textLeft, lineText, _scrollOffsetX, _whitespaceIssues);

                // ホストが指定した範囲の強調（TODO など）
                OverlayRenderer.DrawLineHighlights(dc, Theme, metrics, l, y, textLeft, lineText, _scrollOffsetX, _lineHighlights);

                // Matching bracket highlight
                DrawMatchingBrackets(dc, l, y, textLeft, lineText, bracketMatch);

                // 連動編集の範囲（開き/閉じタグ名）
                DrawLinkedEditingRanges(dc, l, y, textLeft, lineText);

                // 色見本。後ろの文字は SetActiveLine の上書きで見本ぶん右へズレているので、空いた所に描く。
                // ズラしが効いていない行（:s のプレビュー・長大な行）には描かない（文字に被る）
                if (!isPreviewLine && ColorSwatchOverrides(lineText) is not null)
                    OverlayRenderer.DrawColorSwatches(dc, metrics, lineText, y, textLeft, _scrollOffsetX);

                // Text with syntax coloring
                PlaceTextRow(vi, l, segment.StartColumn, lineText, y, textLeft, size.Width);

                // CodeLensは宣言行の直上の注釈行に描く（このループの先頭の分岐）。本文行には出さない。

                // LSP document links (capability-driven; Ctrl+Click opens the target)
                LspOverlayRenderer.DrawDocumentLinks(over, Theme, metrics, _documentLinks,
                    l, y, textLeft, lineText, _scrollOffsetX);

                // Invisible character markers (set list)
                DrawListChars(over, lineText, y, textLeft);

                // LSP inlay hints (inline ghost text)
                LspOverlayRenderer.DrawInlayHints(over, metrics, _inlayHintsByLine, l, lineText, y, textLeft, _scrollOffsetX);

                // 入力の先読み（キャレットの先に薄く出す提案）
                DrawInlineSuggestion(over, metrics, l, lineText, y, textLeft);

                // デバッグ停止中の行末の値（ホストが SetInlineValues で渡す）。折り返しは最後の表示行だけ。
                if (!isPreviewLine)
                {
                    var isLastSegment = !EffectiveWrapLines || GetSegmentEndColumn(vi) >= lineText.Length;
                    DrawInlineValue(over, metrics, l, lineText, y, textLeft, isLastSegment);
                    // カーソル行の blame（ShowCaretLineBlame）。行末の値が出ている行には出さない。
                    DrawLineAnnotation(over, metrics, l, lineText, y, textLeft, isLastSegment);
                }

                // LSP diagnostics (wavy underlines)
                DrawDiagnostics(over, l, y, textLeft, lineText);

                // Spell check errors (blue wavy underlines)
                DrawSpellErrors(over, l, y, textLeft, lineText);

                // Detected link underlines
                DrawLinkUnderline(over, l, y, textLeft, lineText, segment.StartColumn, GetSegmentEndColumn(vi));

                // Cursor
                DrawCursor(over, l, y, textLeft, lineText);

                // Extra cursors (multi-cursor mode)
                DrawExtraCursors(over, l, y, textLeft, lineText);

                // 画面内ジャンプの札（飛び先の単語の頭に重ねる）
                if (_jumpLabelsByLine.Count > 0)
                    DrawJumpLabels(over, l, y, textLeft, lineText, segment.StartColumn, GetSegmentEndColumn(vi));
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"EditorCanvas: failed rendering line {l}: {ex}");
            }
            finally
            {
                over.Pop();
                dc.Pop();
            }
        }

        _scrollOffsetX = baseOffsetX;
        EndTextDrawingFrame(lastLine - firstLine + 1);

        // Post-loop overlays. Guard them as a group so a failure can't escape OnRender (crashing
        // the app); the content clip is popped in the finally either way so it stays balanced.
        try
        {
            DrawBracketGuides(over, textLeft, gutterWidth, firstLine, lastLine, contentBottom, size);


            // Color column guide line
            OverlayRenderer.DrawColorColumn(over, Theme, _colorColumn, _charWidth, gutterWidth, _scrollOffsetX, size);

            // Indent guide lines
            if (_showIndentGuides && _charWidth > 0)
            {
                double indentWidth = _indentGuideTabStop * _charWidth;

                // Find the deepest indent level among all visible non-blank lines
                int maxIndentLevel = 0;
                for (int vi = firstLine; vi <= lastLine; vi++)
                {
                    var seg = GetVisualSegment(vi);
                    int l = seg.BufferLine;
                    if (l >= _lines.Length) continue;
                    var line = _lines[l];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int spaces = 0;
                    foreach (char ch in line)
                    {
                        if (ch == ' ') spaces++;
                        else if (ch == '\t') spaces += _indentGuideTabStop;
                        else break;
                    }
                    int level = spaces / _indentGuideTabStop;
                    if (level > maxIndentLevel) maxIndentLevel = level;
                }

                OverlayRenderer.DrawIndentGuides(over, Theme, gutterWidth, indentWidth, maxIndentLevel, _scrollOffsetX, size);
            }

            // スクロールしても上に残す見出し行。本文・ガイド線の上、ポップアップの下。
            DrawStickyLines(over, metrics, firstLine, textLeft, gutterWidth, baseOffsetX, size,
                (bpColWidth, bulbColWidth, testColWidth, lineNumWidth, foldColWidth));

            // ガターと本文の境目。色はテーマのインデントガイドの色（以前は #444444 の直書きで、明色・暗色のどちらでも
            // 浮いていた）。整数の座標に 1px で引くと 2 画素にまたがってにじむので、画素の中心（.5）に引く。
            if (_showLineNumbers)
            {
                var pen = new Pen(Theme.IndentGuideBrush, 1);
                double x = gutterWidth - 0.5;
                over.DrawLine(pen, new Point(x, 0), new Point(x, size.Height));
            }

            // ポップアップは見出し行より上に描く（上端の近くで補完を開いても隠れない）。
            DrawImeCandidatePopup(over, textLeft, size);
            LspOverlayRenderer.DrawSignatureHelp(over, Theme, metrics, _signatureHelp, textLeft, size, GetCursorPixelPosition());
            LspOverlayRenderer.DrawCompletionPopup(over, Theme, metrics, _completionItems, _completionSelection, _completionScrollOffset, textLeft, size, GetCursorPixelPosition());
            LspOverlayRenderer.DrawCodeActionPopup(over, Theme, metrics, _codeActionItems, _codeActionsSelection, _codeActionsScrollOffset, textLeft, size, GetCursorPixelPosition());

            // Minimap
            if (_showMinimap)
                OverlayRenderer.DrawMinimap(over, Theme, _lines, _lineHeight, _scrollOffsetY, _visibleLines, MinimapWidth, size);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"EditorCanvas: overlay render failed: {ex}");
        }
        finally
        {
            over.Pop(); // end content clip (contentBottom)
            dc.Pop();
        }

        // Overlay scrollbars
        try
        {
            if (_showScrollbar)
            {
                var scrollbars = ComputeScrollbarLayout(size);
                // 差分の変更位置の印（左右並びの差分表示）は<b>サムの下</b>。変更が続く範囲は太い帯になるので、
                // 上に載せると全行が追加のファイルではトラックが一色に潰れて、いまの位置が見えなくなる。
                var diffMarks = CurrentDiffMarks();
                OverlayRenderer.DrawScrollbars(over, Theme, size, scrollbars,
                    diffMarks.Count == 0 ? null : under => DiffOverlayRenderer.DrawMarks(
                        under, Theme, diffMarks, OverviewRows.RowCount,
                        size.Width - OverlayRenderer.ScrollbarSize, scrollbars.VertTrackH));
                // 診断の印はサムの上に載せる（いまいる場所の問題だけ隠れる、を防ぐ）。
                DrawDiagnosticMarks(over, size, scrollbars);
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"EditorCanvas: scrollbar render failed: {ex}");
        }
    }

    // The visible bars are thin (OverlayRenderer.ScrollbarSize); the grab zone is wider so the
    // thumb is easy to hit and drag with the mouse.
    private const double ScrollbarHitSize = 16.0;

    private OverlayRenderer.ScrollbarLayout ComputeScrollbarLayout(Size size) =>
        OverlayRenderer.ComputeScrollbarLayout(size, EffectiveWrapLines, TotalContentHeight, TotalContentWidth, MaxScrollOffsetY, _scrollOffsetY, _scrollOffsetX);

    private bool IsOverScrollbar(System.Windows.Point point)
    {
        var size = RenderSize;
        var l = ComputeScrollbarLayout(size);
        if (l.NeedVert && l.VertTrackH > 0 &&
            point.X >= size.Width - ScrollbarHitSize && point.Y <= l.VertTrackH)
            return true;
        if (l.NeedHoriz && l.HorizTrackW > 0 &&
            point.Y >= size.Height - ScrollbarHitSize && point.X <= l.HorizTrackW)
            return true;
        return false;
    }

    // Returns true and starts a drag if the click landed on a scrollbar.
    private bool TryBeginScrollbarDrag(System.Windows.Point point)
    {
        var size = RenderSize;
        var l = ComputeScrollbarLayout(size);

        // 診断の印はトラックより先に見る。印の上でトラックジャンプを起こしてしまうと、
        // 「押した場所の問題へ飛ぶ」導線がスクロール操作に食われて一度も成立しない。
        if (TryClickDiagnosticMark(point)) return true;

        // Vertical scrollbar — rightmost strip
        if (l.NeedVert && l.VertTrackH > 0 &&
            point.X >= size.Width - ScrollbarHitSize && point.Y <= l.VertTrackH)
        {
            double thumbRange = l.VertTrackH - l.VertThumbH;
            if (point.Y >= l.VertThumbY && point.Y <= l.VertThumbY + l.VertThumbH)
            {
                _scrollbarGrabOffset = point.Y - l.VertThumbY;
            }
            else
            {
                // Click on the track jumps the thumb so it centres on the cursor
                double newThumbY = Math.Clamp(point.Y - l.VertThumbH / 2, 0, Math.Max(0, thumbRange));
                _scrollbarGrabOffset = point.Y - newThumbY;
                if (thumbRange > 0)
                    ScrollTo(newThumbY / thumbRange * l.VertMaxOff, _scrollOffsetX);
            }
            _draggingVScrollbar = true;
            CaptureMouse();
            return true;
        }

        // Horizontal scrollbar — bottom strip
        if (l.NeedHoriz && l.HorizTrackW > 0 &&
            point.Y >= size.Height - ScrollbarHitSize && point.X <= l.HorizTrackW)
        {
            double thumbRange = l.HorizTrackW - l.HorizThumbW;
            if (point.X >= l.HorizThumbX && point.X <= l.HorizThumbX + l.HorizThumbW)
            {
                _scrollbarGrabOffset = point.X - l.HorizThumbX;
            }
            else
            {
                double newThumbX = Math.Clamp(point.X - l.HorizThumbW / 2, 0, Math.Max(0, thumbRange));
                _scrollbarGrabOffset = point.X - newThumbX;
                if (thumbRange > 0)
                    ScrollTo(_scrollOffsetY, newThumbX / thumbRange * l.HorizMaxOff);
            }
            _draggingHScrollbar = true;
            CaptureMouse();
            return true;
        }

        return false;
    }

    private void UpdateScrollbarDrag(System.Windows.Point point)
    {
        var size = RenderSize;
        var l = ComputeScrollbarLayout(size);

        if (_draggingVScrollbar && l.NeedVert)
        {
            double thumbRange = l.VertTrackH - l.VertThumbH;
            if (thumbRange > 0)
            {
                double newThumbY = Math.Clamp(point.Y - _scrollbarGrabOffset, 0, thumbRange);
                ScrollTo(newThumbY / thumbRange * l.VertMaxOff, _scrollOffsetX);
            }
        }
        else if (_draggingHScrollbar && l.NeedHoriz)
        {
            double thumbRange = l.HorizTrackW - l.HorizThumbW;
            if (thumbRange > 0)
            {
                double newThumbX = Math.Clamp(point.X - _scrollbarGrabOffset, 0, thumbRange);
                ScrollTo(_scrollOffsetY, newThumbX / thumbRange * l.HorizMaxOff);
            }
        }
    }

    private void DrawConflictBackground(DrawingContext dc, double y, double textLeft, SolidColorBrush brush)
    {
        double width = Math.Max(0, RenderSize.Width - textLeft);
        if (width > 0)
            dc.DrawRectangle(brush, null, new Rect(textLeft, y, width, _lineHeight));
    }

    /// <summary>blame カラム右端のリサイズハンドル（±<see cref="BlameColEdgeGrip"/>px）に載っているか。</summary>
    private bool IsOnBlameColEdge(Point p) =>
        !_isDragging && _blameColWidth > 0 && Math.Abs(p.X - _blameColWidth) <= BlameColEdgeGrip;

    /// <summary>blame カラム幅をドラッグ位置へ変更し、プロセス内共有の記憶値（<see cref="s_blameColUserWidth"/>）
    /// も更新する。以降に blame を表示する他のエディタも同じ幅になる。</summary>
    private void ResizeBlameColumnTo(double x)
    {
        double max = Math.Max(BlameColMinWidth, RenderSize.Width - 120);  // 本文の可視幅を最低限残す
        double w = Math.Clamp(x, BlameColMinWidth, max);
        if (Math.Abs(w - _blameColWidth) < 0.5) return;
        s_blameColUserWidth = w;
        _blameColWidth = w;
        InvalidateArrange();  // カラム幅で本文の折り返し幅が変わる
        InvalidateVisual();
    }

    /// <summary>blame カラムのホバー行に合わせてコミット情報ツールチップ（ハッシュ・著者・日付＋コミット
    /// メッセージ要約）を開閉する。行が変わったら位置を取り直すため一度閉じて開き直す。</summary>
    private void UpdateBlameToolTip(int hoveredLine)
    {
        ShowGutterToolTip(ref _blameToolTip, hoveredLine >= 0 && _blameLines.TryGetValue(hoveredLine, out var blame) ? blame.Tooltip : null);
    }

    /// <summary>ガターの行の説明を出す（<paramref name="content"/> が null なら閉じる）。行が変わったときに
    /// マウスの位置へ出し直すため、開いていても一度閉じる。</summary>
    private void ShowGutterToolTip(ref System.Windows.Controls.ToolTip? tip, object? content, double maxWidth = double.PositiveInfinity)
    {
        if (tip is not null) tip.IsOpen = false;
        if (content is null) return;
        tip ??= new System.Windows.Controls.ToolTip
        {
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse,
            MaxWidth = maxWidth,
        };
        tip.Content = content;
        tip.IsOpen = true;
    }

    private void CloseBlameToolTip() => ShowGutterToolTip(ref _blameToolTip, null);

    private void DrawDiagnostics(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        foreach (var diag in _diagnostics)
        {
            if (diag.Range.Start.Line > line || diag.Range.End.Line < line) continue;
            // タグ付き（不要・非推奨）は本文の見た目で示す。波線を重ねると「間違い」に見える。
            if (!DiagnosticDecorations.DrawsSquiggle(diag)) continue;

            var brush = diag.Severity switch
            {
                DiagnosticSeverity.Error       => Theme.DiagnosticError,
                DiagnosticSeverity.Warning     => Theme.DiagnosticWarning,
                DiagnosticSeverity.Information => Theme.DiagnosticInfo,
                _                              => Theme.DiagnosticHint
            };

            int startCol = line == diag.Range.Start.Line ? diag.Range.Start.Character : 0;
            int endCol   = line == diag.Range.End.Line   ? diag.Range.End.Character   : lineText.Length;
            endCol = Math.Max(startCol + 1, Math.Min(endCol, lineText.Length));

            double xStart = textLeft + GetVisualX(lineText, startCol) - _scrollOffsetX;
            double xEnd   = textLeft + GetVisualX(lineText, endCol)   - _scrollOffsetX;
            double yBase  = y + _lineHeight - 2;

            DrawWavyLine(dc, new Pen(brush, 1.0), xStart, xEnd, yBase);
        }
    }

    /// <summary>Detected links for <paramref name="lineText"/>, cached until the line's text changes.</summary>
    private IReadOnlyList<Editor.Core.Text.DetectedLink> GetLinks(int line, string lineText)
    {
        if (_linkCache.TryGetValue(line, out var cached) && cached.Text == lineText)
            return cached.Links;

        var links = LinkDetector.FindLinks(lineText);
        _linkCache[line] = (lineText, links);
        return links;
    }

    /// <summary>
    /// Whether a detected link should be treated as live (underlined / clickable). URLs always
    /// are; a file-path candidate is live only once a background check confirms it exists on
    /// disk. Unverified candidates kick off that check and report not-live for now.
    /// </summary>
    private bool IsLinkLive(Editor.Core.Text.DetectedLink link)
    {
        if (link.Kind == Editor.Core.Text.LinkKind.Url) return true;

        var resolved = ResolveLinkPath(link.Text);
        if (resolved == null) return false;
        if (_pathExists.TryGetValue(resolved, out bool exists)) return exists;

        EnsurePathVerified(resolved);
        return false;
    }

    /// <summary>Resolves a file-path link to an absolute path, or null if it can't be resolved.</summary>
    private string? ResolveLinkPath(string text)
    {
        try
        {
            string path = text;
            if (path.Length >= 1 && path[0] == '~')
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = home + path[1..];
            }

            if (!System.IO.Path.IsPathRooted(path))
            {
                if (string.IsNullOrEmpty(_documentDirectory)) return null;
                path = System.IO.Path.Combine(_documentDirectory, path);
            }
            return System.IO.Path.GetFullPath(path);
        }
        catch
        {
            return null; // invalid path characters, etc.
        }
    }

    /// <summary>Checks <paramref name="resolved"/> existence off the UI thread, then redraws.</summary>
    private void EnsurePathVerified(string resolved)
    {
        if (!_pathChecking.Add(resolved)) return; // already in flight

        Task.Run(() =>
        {
            bool exists;
            try { exists = System.IO.File.Exists(resolved) || System.IO.Directory.Exists(resolved); }
            catch { exists = false; }

            Dispatcher.BeginInvoke(() =>
            {
                _pathChecking.Remove(resolved);
                _pathExists[resolved] = exists;
                if (exists) InvalidateVisual(); // reveal newly-confirmed link underline
            });
        });
    }

    /// <summary>(line, col) が識別子の文字（英数字・_・CJK 等の文字）の上か。</summary>
    private bool IsIdentifierAt(int line, int col)
    {
        if (line < 0 || line >= _lines.Length) return false;
        var text = _lines[line];
        return col >= 0 && col < text.Length && (char.IsLetterOrDigit(text[col]) || text[col] == '_');
    }

    /// <summary>Returns the live link at buffer (line, col), or null if none — shared by Ctrl+Click and Ctrl+hover.</summary>
    private Editor.Core.Text.DetectedLink? GetLinkAt(int line, int col)
    {
        string lineText = line < _lines.Length ? _lines[line] : string.Empty;
        foreach (var link in GetLinks(line, lineText))
        {
            if (col >= link.Start && col < link.End && IsLinkLive(link))
                return link;
        }
        return null;
    }

    private LspDocumentLink? GetDocumentLinkAt(int line, int col)
    {
        foreach (var link in _documentLinks)
        {
            if (line < link.Range.Start.Line || line > link.Range.End.Line) continue;
            if (line == link.Range.Start.Line && col < link.Range.Start.Character) continue;
            if (line == link.Range.End.Line && col >= link.Range.End.Character) continue;
            return link;
        }
        return null;
    }

    private bool TryGetCodeLensAt(Point point, out LspCodeLens lens)
    {
        foreach (var hit in _codeLensHitRects)
        {
            if (!hit.Bounds.Contains(point)) continue;
            lens = hit.Lens;
            return true;
        }
        lens = null!;
        return false;
    }

    private void DrawLinkUnderline(DrawingContext dc, int line, double y, double textLeft, string lineText, int segStart, int segEnd)
    {
        var links = GetLinks(line, lineText);
        if (links.Count == 0) return;

        double yBase = y + _lineHeight - 2;
        var pen = new Pen(Theme.LinkColor, 1.0);
        foreach (var link in links)
        {
            if (!IsLinkLive(link)) continue;

            // Clip the link span to this visual segment so a link that crosses a
            // word-wrap boundary doesn't draw an underline into adjacent rows.
            int start = Math.Max(link.Start, segStart);
            int end = Math.Min(link.End, segEnd);
            if (end <= start) continue;

            double xStart = textLeft + GetVisualX(lineText, start) - _scrollOffsetX;
            double xEnd   = textLeft + GetVisualX(lineText, end)   - _scrollOffsetX;
            dc.DrawLine(pen, new Point(xStart, yBase), new Point(xEnd, yBase));
        }
    }

    private void DrawSpellErrors(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (!_spellErrors.TryGetValue(line, out var errors)) return;
        double yBase = y + _lineHeight - 2;
        foreach (var (start, end) in errors)
        {
            double xStart = textLeft + GetVisualX(lineText, start) - _scrollOffsetX;
            double xEnd   = textLeft + GetVisualX(lineText, end + 1) - _scrollOffsetX;
            DrawWavyLine(dc, s_spellPen, xStart, xEnd, yBase);
        }
    }

    private static void DrawWavyLine(DrawingContext dc, Pen pen, double x1, double x2, double yBase)
    {
        const double step = 4.0;
        const double amp  = 1.5;
        for (double x = x1; x < x2 - step; x += step)
        {
            dc.DrawLine(pen, new Point(x,            yBase + amp),
                             new Point(x + step / 2, yBase - amp));
            dc.DrawLine(pen, new Point(x + step / 2, yBase - amp),
                             new Point(x + step,     yBase + amp));
        }
    }

    /// <summary>
    /// 開き括弧の行と閉じ括弧の行を縦線で結ぶ。見えている表示行を <see cref="BracketGuideLayout"/>
    /// に渡すだけで、どの桁に引くかはそちらが決める。
    /// </summary>
    private void DrawBracketGuides(DrawingContext dc, double textLeft, double gutterWidth,
        int firstLine, int lastLine, double contentBottom, Size size)
    {
        if (!_bracketGuides.Enabled || _lineHeight <= 0 || _lines.Length == 0) return;

        _bracketGuideRows.Clear();
        for (int vi = firstLine; vi <= lastLine && vi < _visualLines.Length; vi++)
        {
            if (vi < 0) continue;
            var segment = _visualLines[vi];
            if (segment.BufferLine >= _lines.Length) continue;

            double y = vi * _lineHeight - _scrollOffsetY;
            if (y + _lineHeight < 0 || y > contentBottom) continue;

            _bracketGuideRows.Add(new BracketGuideLayout.Row(
                segment.BufferLine, y, segment.IsVirtualRow,
                IsFirstTextRowOfLine(vi), IsLastTextRowOfLine(vi)));
        }

        var segments = _bracketGuides.Build(_lines, _bracketGuideRows, _cursor, MeasureGuideX, _lineHeight);
        OverlayRenderer.DrawBracketGuides(dc, Theme, segments, gutterWidth, size);

        double MeasureGuideX(int line, int column)
        {
            SetActiveLine(line);
            return textLeft + GetVisualX(_lines[line], column) - _scrollOffsetX;
        }
    }

    /// <summary>CodeLens の注釈行は本文ではないので、折り返しの先頭/末尾判定から外す。</summary>
    private bool IsFirstTextRowOfLine(int visualLine)
    {
        var segment = _visualLines[visualLine];
        if (segment.IsVirtualRow) return false;
        for (int i = visualLine - 1; i >= 0; i--)
        {
            if (_visualLines[i].BufferLine != segment.BufferLine) return true;
            if (!_visualLines[i].IsVirtualRow) return false;
        }
        return true;
    }

    private bool IsLastTextRowOfLine(int visualLine)
    {
        var segment = _visualLines[visualLine];
        if (segment.IsVirtualRow) return false;
        for (int i = visualLine + 1; i < _visualLines.Length; i++)
        {
            if (_visualLines[i].BufferLine != segment.BufferLine) return true;
            if (!_visualLines[i].IsVirtualRow) return false;
        }
        return true;
    }

    // Returns the (line, col) of the bracket that matches the one at (cursorLine, cursorCol),
    // or null if the cursor is not on a bracket or no match is found.
    private (int line, int col)? FindMatchingBracket(int cursorLine, int cursorCol)
    {
        if (cursorLine < 0 || cursorLine >= _lines.Length) return null;
        string line = _lines[cursorLine];
        if (cursorCol < 0 || cursorCol >= line.Length) return null;

        char ch = line[cursorCol];
        bool searchForward = ch is '(' or '[' or '{';
        if (!searchForward && ch is not (')' or ']' or '}')) return null;

        char open  = ch is '(' or ')' ? '(' : ch is '[' or ']' ? '[' : '{';
        char close = ch is '(' or ')' ? ')' : ch is '[' or ']' ? ']' : '}';

        int depth = 0;

        if (searchForward)
        {
            for (int l = cursorLine; l < _lines.Length; l++)
            {
                string ln = _lines[l];
                int startCol = l == cursorLine ? cursorCol : 0;
                for (int c = startCol; c < ln.Length; c++)
                {
                    if (ln[c] == open)  depth++;
                    else if (ln[c] == close) { depth--; if (depth == 0) return (l, c); }
                }
            }
        }
        else
        {
            for (int l = cursorLine; l >= 0; l--)
            {
                string ln = _lines[l];
                int startCol = l == cursorLine ? cursorCol : ln.Length - 1;
                for (int c = startCol; c >= 0; c--)
                {
                    if (ln[c] == close) depth++;
                    else if (ln[c] == open) { depth--; if (depth == 0) return (l, c); }
                }
            }
        }

        return null;
    }

    private void DrawMatchingBrackets(DrawingContext dc, int line, double y, double textLeft, string lineText,
        (int line, int col)? bracketMatch)
    {
        // Highlight the bracket under the cursor (on the cursor's line only)
        if (line == _cursor.Line)
        {
            int col = _cursor.Column;
            if (col < lineText.Length && lineText[col] is '(' or ')' or '[' or ']' or '{' or '}')
            {
                double x = textLeft + GetVisualX(lineText, col) - _scrollOffsetX;
                double w = CharW(lineText[col], col);
                dc.DrawRectangle(Theme.MatchingBracketBackground, null, new Rect(x, y, w, _lineHeight));
            }
        }

        // Highlight the matching bracket if it falls on this line
        if (bracketMatch == null || bracketMatch.Value.line != line) return;

        int matchCol = bracketMatch.Value.col;
        double mx = textLeft + GetVisualX(lineText, matchCol) - _scrollOffsetX;
        double mw = CharW(lineText[matchCol], matchCol);
        dc.DrawRectangle(Theme.MatchingBracketBackground, null, new Rect(mx, y, mw, _lineHeight));
    }

    private void DrawSelection(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (_selection == null || !_selection.Value.ContainsLine(line)) return;
        var sel = _selection.Value;
        var start = sel.NormalizedStart;
        var end = sel.NormalizedEnd;

        double selLeft = textLeft;
        double selWidth = RenderSize.Width - textLeft;

        if (sel.Type == SelectionType.Line)
        {
            // Entire line highlighted
        }
        else if (sel.Type == SelectionType.Block)
        {
            // Rectangular selection: the same column span on every line in range.
            int leftCol = Math.Min(sel.Start.Column, sel.End.Column);
            int rightCol = Math.Max(sel.Start.Column, sel.End.Column);
            int startCol = Math.Min(leftCol, lineText.Length);
            int endCol = Math.Min(rightCol + 1, lineText.Length);
            selLeft = textLeft + GetVisualX(lineText, startCol) - _scrollOffsetX;
            selWidth = GetVisualX(lineText, endCol) - GetVisualX(lineText, startCol);
        }
        else
        {
            int startCol = line == start.Line ? start.Column : 0;
            int endCol = line == end.Line ? end.Column + 1 : lineText.Length;
            selLeft = textLeft + GetVisualX(lineText, startCol) - _scrollOffsetX;
            selWidth = GetVisualX(lineText, endCol) - GetVisualX(lineText, startCol);
        }

        dc.DrawRectangle(Theme.SelectionBg, null, new Rect(selLeft, y, Math.Max(0, selWidth), _lineHeight));
    }

    private void DrawSearchHighlights(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (string.IsNullOrEmpty(_searchPattern)) return;
        if (!_searchMatchesByLine.TryGetValue(line, out var lineMatches)) return;
        foreach (var match in lineMatches)
        {
            double hLeft = textLeft + GetVisualX(lineText, match.Column) - _scrollOffsetX;
            // 幅の無い当たり（^ など）は Vim と同じく 1 文字ぶん塗る
            int matchEnd = Math.Min(match.Column + Math.Max(1, match.Length), lineText.Length);
            double hWidth = GetVisualX(lineText, matchEnd) - GetVisualX(lineText, match.Column);
            dc.DrawRectangle(Theme.SearchHighlightBg, null, new Rect(hLeft, y, hWidth, _lineHeight));
        }
    }


    private void DrawLineText(DrawingContext dc, int lineIndex, string lineText, double y, double textLeft)
    {
        if (lineText.Length > LongLineCharacterThreshold)
        {
            DrawLongLineText(dc, lineText, y, textLeft);
            return;
        }

        if (lineIndex == _cursor.Line &&
            _mode is VimMode.Insert or VimMode.Replace &&
            !string.IsNullOrEmpty(_imeCompositionText))
        {
            DrawLineTextWithImeComposition(dc, lineIndex, lineText, y, textLeft);
            return;
        }

        if (string.IsNullOrEmpty(lineText)) return;

        if (_substitutePreviewLines.ContainsKey(lineIndex))
        {
            var ft = FormatText(lineText, Theme.Foreground);
            dc.DrawText(ft, new Point(textLeft - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
            return;
        }

        var segments = BuildColorSegments(lineIndex, lineText.Length);
        if (segments == null)
        {
            // No syntax — draw entire line in default color
            DrawTextRun(dc, lineText, 0, lineText.Length, textLeft, y, Theme.Foreground,
                lineIndex: lineIndex);
            return;
        }

        DrawLineTextWithSegments(dc, lineIndex, lineText, y, textLeft, segments);
    }

    private void DrawLongLineText(DrawingContext dc, string lineText, double y, double textLeft)
    {
        double charWidth = Math.Max(1, _charWidth);
        int visibleColumns = _visibleColumns > 0
            ? _visibleColumns + 4
            : (int)Math.Ceiling(Math.Max(1, RenderSize.Width) / charWidth) + 4;
        int start = (int)Math.Floor(Math.Max(0, _scrollOffsetX) / charWidth) - 2;
        start = Math.Clamp(start, 0, Math.Max(0, lineText.Length - 1));
        int length = Math.Min(lineText.Length - start, Math.Max(1, visibleColumns));
        string visibleText = lineText.Substring(start, length);

        // GetVisualX uses the same constant-width approximation for long lines, so the slice
        // remains aligned with the horizontal scrollbar without shaping the hidden tail.
        double x = textLeft + GetVisualX(lineText, start) - _scrollOffsetX;
        var formatted = FormatText(visibleText, Theme.Foreground);
        dc.DrawText(formatted, new Point(x, y + (_lineHeight - formatted.Height) / 2));
    }

    /// <summary>
    /// Builds the colored segments for a line by layering LSP semantic tokens on top of the
    /// regex-based syntax tokens. Regex tokens form the base layer (so keywords/strings/comments
    /// keep their color even when the server only emits semantic tokens for identifiers/types);
    /// semantic tokens override wherever they exist, except that a semantic identifier/type
    /// must not erase a lexical string/comment/preprocessor range. Returns null if the line has
    /// no coloring.
    /// </summary>
    private List<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)>? BuildColorSegments(
        int lineIndex, int lineLength)
    {
        if (lineLength > LongLineCharacterThreshold) return null;

        _semanticTokensByLine.TryGetValue(lineIndex, out var semTokens);
        var regexTokens = TokensForLine(lineIndex);
        bool hasSem = semTokens is { Count: > 0 };
        bool hasRegex = regexTokens is { Length: > 0 };

        if (!hasSem && !hasRegex) return null;

        if (hasSem && !hasRegex)
            return semTokens!.Select(t => (
                t.StartChar, t.Length, (Brush?)t.Brush,
                SemanticModifierIsItalic(t.Modifiers),
                SemanticModifierIsDeprecated(t.Modifiers))).ToList();

        if (!hasSem && hasRegex)
            return regexTokens!.Select(t => (
                t.StartColumn, t.Length, (Brush?)Theme.GetTokenBrush(t.Kind), false, false)).ToList();

        // Both present: merge per-character (regex base, semantic overlay), then coalesce runs.
        if (lineLength <= 0) return null;
        var brushes = new Brush?[lineLength];
        var italics = new bool[lineLength];
        var deprecated = new bool[lineLength];
        var has = new bool[lineLength];
        foreach (var t in regexTokens!)
        {
            var b = Theme.GetTokenBrush(t.Kind);
            for (int c = t.StartColumn; c < t.StartColumn + t.Length && c < lineLength; c++)
            { if (c >= 0) { brushes[c] = b; has[c] = true; } }
        }
        foreach (var (sc, ln, br, tokenType, modifiers) in semTokens!)
        {
            for (int c = sc; c < sc + ln && c < lineLength; c++)
            {
                if (c >= 0 && SemanticMayOverlay(regexTokens!, c, tokenType))
                {
                    brushes[c] = br;
                    italics[c] = SemanticModifierIsItalic(modifiers);
                    deprecated[c] = SemanticModifierIsDeprecated(modifiers);
                    has[c] = true;
                }
            }
        }

        var segs = new List<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)>();
        int i = 0;
        while (i < lineLength)
        {
            if (!has[i]) { i++; continue; }
            int start = i;
            var brush = brushes[i];
            var italic = italics[i];
            var isDeprecated = deprecated[i];
            while (i < lineLength && has[i] && ReferenceEquals(brushes[i], brush)
                && italics[i] == italic && deprecated[i] == isDeprecated) i++;
            segs.Add((start, i - start, brush, italic, isDeprecated));
        }
        return segs;
    }

    private static bool SemanticModifierIsItalic(string[] modifiers)
        => modifiers.Any(modifier => modifier is "readonly" or "abstract" or "documentation");

    private static bool SemanticModifierIsDeprecated(string[] modifiers)
        => modifiers.Any(modifier => modifier == "deprecated");

    private static bool SemanticMayOverlay(SyntaxToken[] lexicalTokens, int column, string semanticType)
    {
        var lexicalKind = lexicalTokens
            .Where(token => column >= token.StartColumn && column < token.StartColumn + token.Length)
            .Select(token => token.Kind)
            .FirstOrDefault(kind => kind is TokenKind.String or TokenKind.Comment or TokenKind.Preprocessor);
        if (lexicalKind is not (TokenKind.String or TokenKind.Comment or TokenKind.Preprocessor))
            return true;

        return lexicalKind switch
        {
            TokenKind.String => semanticType is "string" or "regexp",
            TokenKind.Comment => semanticType == "comment",
            TokenKind.Preprocessor => semanticType == "macro",
            _ => true,
        };
    }

    /// <summary>
    /// Draws a line of text using a sequence of colored segments.
    /// Each segment is (startCol, length, brush?); gaps between segments use the default foreground.
    /// Null brush means "use default foreground".
    /// </summary>
    private void DrawLineTextWithSegments(DrawingContext dc, int lineIndex, string lineText, double y, double textLeft,
        IEnumerable<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)> segments)
    {
        // Keep shaping identical to the layout used by GetTextBoundaries. Drawing each syntax
        // token as a separate FormattedText run changes kerning/ligatures and can move glyphs
        // away from the cursor geometry. A single formatted line can carry per-range brushes.
        if (_activeLineOverrides == null || _activeLineOverrides.Count == 0)
        {
            var ft = FormatText(lineText, Theme.Foreground);
            foreach (var (startCol, length, brush, italic, deprecated) in segments)
            {
                int start = Math.Clamp(startCol, 0, lineText.Length);
                int count = Math.Clamp(length, 0, lineText.Length - start);
                if (count <= 0) continue;
                if (brush != null) ft.SetForegroundBrush(brush, start, count);
                ApplySemanticModifierStyle(ft, start, count, italic, deprecated);
            }
            ApplyDiagnosticDecorations(ft, lineIndex, lineText, 0, lineText.Length);
            dc.DrawText(ft, new Point(textLeft - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
            return;
        }

        int pos = 0;
        foreach (var (startCol, length, brush, italic, deprecated) in segments)
        {
            // Gap before segment in default color
            if (startCol > pos)
                DrawTextRun(dc, lineText, pos, Math.Min(startCol, lineText.Length), textLeft, y,
                    Theme.Foreground, lineIndex: lineIndex);

            // Segment text
            int end = Math.Min(startCol + length, lineText.Length);
            if (startCol < end)
                DrawTextRun(dc, lineText, startCol, end, textLeft, y, brush ?? Theme.Foreground,
                    italic, deprecated, lineIndex);

            pos = Math.Max(pos, startCol + length);
        }
        // Remaining text
        if (pos < lineText.Length)
            DrawTextRun(dc, lineText, pos, lineText.Length, textLeft, y, Theme.Foreground,
                lineIndex: lineIndex);
    }

    /// <summary>
    /// Draws lineText[startCol..endCol) in a single color. A run of plain text is normally drawn
    /// as one FormattedText call, which lays out its own characters using the font's natural
    /// advances — a per-character width override (see <see cref="_activeLineOverrides"/>, used for
    /// markdown table column alignment) has no visible effect unless the run is split there, since
    /// otherwise the override only feeds coordinate math that this draw call never consults. So
    /// when overrides are active, split into sub-runs at each overridden column: the overridden
    /// character is drawn alone (at its natural size) and the next run starts at the stretched
    /// GetVisualX position, producing the visible gap.
    /// </summary>
    private void DrawTextRun(DrawingContext dc, string lineText, int startCol, int endCol,
        double textLeft, double y, Brush brush, bool italic = false, bool deprecated = false,
        int lineIndex = -1)
    {
        if (startCol >= endCol) return;

        if (_activeLineOverrides == null || _activeLineOverrides.Count == 0)
        {
            var ft = FormatText(lineText[startCol..endCol], brush);
            ApplySemanticModifierStyle(ft, 0, endCol - startCol, italic, deprecated);
            ApplyDiagnosticDecorations(ft, lineIndex, lineText, startCol, endCol);
            dc.DrawText(ft, new Point(textLeft + GetVisualX(lineText, startCol) - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
            return;
        }

        int runStart = startCol;
        for (int col = startCol; col < endCol; col++)
        {
            if (!_activeLineOverrides.ContainsKey(col)) continue;
            int runEnd = col + 1;
            if (runEnd > runStart)
            {
                var ft = FormatText(lineText[runStart..runEnd], brush);
                ApplySemanticModifierStyle(ft, 0, runEnd - runStart, italic, deprecated);
                ApplyDiagnosticDecorations(ft, lineIndex, lineText, runStart, runEnd);
                dc.DrawText(ft, new Point(textLeft + GetVisualX(lineText, runStart) - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
            }
            runStart = runEnd;
        }
        if (runStart < endCol)
        {
            var ft = FormatText(lineText[runStart..endCol], brush);
            ApplySemanticModifierStyle(ft, 0, endCol - runStart, italic, deprecated);
            ApplyDiagnosticDecorations(ft, lineIndex, lineText, runStart, endCol);
            dc.DrawText(ft, new Point(textLeft + GetVisualX(lineText, runStart) - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
        }
    }

    /// <summary>
    /// タグ付き診断（<see cref="DiagnosticTag.Unnecessary"/> / <see cref="DiagnosticTag.Deprecated"/>）を
    /// 本文の見た目に落とす。<paramref name="ft"/> は <paramref name="startCol"/> から始まる断片なので、
    /// 行単位で切り出した装飾をこの断片の中の位置へ写す。<paramref name="lineIndex"/> が負なら何もしない
    /// （IME 合成中など、列が実バッファと噛み合わない描画）。
    /// </summary>
    private void ApplyDiagnosticDecorations(
        FormattedText ft, int lineIndex, string lineText, int startCol, int endCol)
    {
        if (!_decoratingDiagnostics || lineIndex < 0) return;

        foreach (var decoration in DiagnosticDecorations.ForLine(_diagnostics, lineIndex, lineText.Length))
        {
            int from = Math.Max(decoration.StartColumn, startCol);
            int to = Math.Min(decoration.StartColumn + decoration.Length, endCol);
            if (to <= from) continue;

            if (decoration.Kind == DiagnosticDecorationKind.Faded)
                ft.SetForegroundBrush(FadedTextBrush(), from - startCol, to - from);
            else
                ft.SetTextDecorations(TextDecorations.Strikethrough, from - startCol, to - from);
        }
    }

    /// <summary>薄字の色。本文色をそのまま半透明にするので、テーマごとの設定を増やさずに
    /// どの配色でも「引っ込んで見える」。テーマが差し替わったら作り直す。</summary>
    private Brush FadedTextBrush()
    {
        if (_fadedTextBrush is not null && ReferenceEquals(_fadedTextBrushSource, Theme.Foreground))
            return _fadedTextBrush;

        var color = Theme.Foreground is SolidColorBrush solid ? solid.Color : Colors.Gray;
        var faded = new SolidColorBrush(Color.FromArgb(0x70, color.R, color.G, color.B));
        faded.Freeze();
        _fadedTextBrushSource = Theme.Foreground;
        _fadedTextBrush = faded;
        return faded;
    }

    private void DrawListChars(DrawingContext dc, string lineText, double y, double textLeft)
    {
        if (!_showList || lineText.Length > LongLineCharacterThreshold) return;
        var brush = Theme.ListCharBrush;

        // Pre-format each glyph once per line (not per character)
        FormattedText? tabFt     = _listTab.Length   > 0 ? FormatText(_listTab[0].ToString(),   brush) : null;
        FormattedText? tabFillFt = _listTab.Length   > 1 ? FormatText(_listTab[1].ToString(),   brush) : null;
        FormattedText? trailFt   = _listTrail.Length > 0 ? FormatText(_listTrail[0].ToString(), brush) : null;
        FormattedText? spaceFt   = _listSpace.Length > 0 ? FormatText(_listSpace[0].ToString(), brush) : null;
        FormattedText? eolFt     = _listEol.Length   > 0 ? FormatText(_listEol[0].ToString(),   brush) : null;

        // Find index where trailing whitespace starts
        int trailStart = lineText.Length;
        while (trailStart > 0 && (lineText[trailStart - 1] == ' ' || lineText[trailStart - 1] == '\t'))
            trailStart--;

        double x = 0;
        for (int i = 0; i < lineText.Length; i++)
        {
            char c = lineText[i];
            double px = textLeft + x - _scrollOffsetX;
            double charW = CharW(c, i);

            if (c == '\t' && tabFt != null)
            {
                dc.DrawText(tabFt, new Point(px, y + (_lineHeight - tabFt.Height) / 2));
                if (tabFillFt != null && charW > tabFt.Width)
                {
                    for (double fx = px + tabFt.Width; fx + tabFillFt.Width / 2 < px + charW; fx += tabFillFt.Width)
                        dc.DrawText(tabFillFt, new Point(fx, y + (_lineHeight - tabFillFt.Height) / 2));
                }
            }
            else if (c == ' ')
            {
                var ft = i >= trailStart ? trailFt : spaceFt;
                if (ft != null)
                    dc.DrawText(ft, new Point(px, y + (_lineHeight - ft.Height) / 2));
            }

            x += charW;
        }

        // EOL marker
        if (eolFt != null)
        {
            double eolX = textLeft + x - _scrollOffsetX;
            dc.DrawText(eolFt, new Point(eolX, y + (_lineHeight - eolFt.Height) / 2));
        }
    }

    private void DrawLineTextWithImeComposition(DrawingContext dc, int lineIndex, string lineText, double y, double textLeft)
    {
        int cursorCol = Math.Clamp(_cursor.Column, 0, lineText.Length);
        string merged = lineText.Insert(cursorCol, _imeCompositionText);
        if (string.IsNullOrEmpty(merged)) return;

        // `merged` splices composition text into the line, shifting every column after the
        // cursor — table overrides are keyed by real-buffer columns, so they'd land on the
        // wrong characters here. Skip them while composing; realignment resumes on commit.
        _activeLineOverrides = null;

        if (_substitutePreviewLines.ContainsKey(lineIndex))
        {
            var ft = FormatText(merged, Theme.Foreground);
            dc.DrawText(ft, new Point(textLeft - _scrollOffsetX, y + (_lineHeight - ft.Height) / 2));
            return;
        }

        IEnumerable<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)> segments =
            BuildColorSegments(lineIndex, lineText.Length) ?? [];

        // 合成中は merged が列をずらすので、診断の列（実バッファ基準）と噛み合わない。
        // 薄字・取り消し線は確定してから戻る。
        DrawLineTextWithSegments(dc, -1, merged, y, textLeft,
            ShiftSegmentsForImeComposition(segments, lineText.Length, cursorCol, _imeCompositionText.Length));
    }

    private static IEnumerable<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)> ShiftSegmentsForImeComposition(
        IEnumerable<(int StartCol, int Length, Brush? Brush, bool Italic, bool Deprecated)> segments,
        int originalLength,
        int cursorCol,
        int compositionLength)
    {
        foreach (var (startCol, length, brush, italic, deprecated) in segments)
        {
            if (length <= 0) continue;

            int start = Math.Clamp(startCol, 0, originalLength);
            int end = Math.Clamp(startCol + length, 0, originalLength);
            if (end <= start) continue;

            if (start < cursorCol)
            {
                int beforeEnd = Math.Min(end, cursorCol);
                if (beforeEnd > start)
                    yield return (start, beforeEnd - start, brush, italic, deprecated);
            }

            if (end > cursorCol)
            {
                int afterStart = Math.Max(start, cursorCol);
                yield return (afterStart + compositionLength, end - afterStart, brush, italic, deprecated);
            }
        }
    }

    private void DrawCursor(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (!_isActive) return;
        if (line != _cursor.Line) return;

        double cursorX = textLeft + GetVisualX(lineText, _cursor.Column) - _scrollOffsetX;
        double cursorY = y;

        double cursorW = _cursor.Column < lineText.Length ? CursorGlyphWidth(lineText, _cursor.Column) : _charWidth;

        if (_mode is VimMode.Insert or VimMode.Replace)
            DrawImeCompositionUnderline(dc, cursorX, cursorY);

        if (!_cursorVisible) return;

        // While an IME composition is active, the composition text is rendered
        // inserted at the cursor column. Advance the caret to the IME's own caret
        // position within that composition (GCS_CURSORPOS), so arrow keys that move
        // the IME caret are reflected. -1 falls back to the end of the composition.
        double caretX = cursorX;
        if (_mode is VimMode.Insert or VimMode.Replace && !string.IsNullOrEmpty(_imeCompositionText))
        {
            int caretChars = _imeCompositionCursor < 0
                ? _imeCompositionText.Length
                : Math.Clamp(_imeCompositionCursor, 0, _imeCompositionText.Length);
            if (caretChars > 0)
                caretX += FormatText(_imeCompositionText[..caretChars], Theme.Foreground).Width;
        }

        if (_mode == VimMode.Insert || _mode == VimMode.Command ||
            _mode == VimMode.SearchForward || _mode == VimMode.SearchBackward)
        {
            // Thin line cursor
            var pen = new Pen(Theme.InsertCursor, 2);
            dc.DrawLine(pen, new Point(caretX, cursorY), new Point(caretX, cursorY + _lineHeight));
        }
        else if (_mode == VimMode.Replace)
        {
            // Underline cursor
            var pen = new Pen(Theme.InsertCursor, 2);
            dc.DrawLine(pen, new Point(cursorX, cursorY + _lineHeight - 2), new Point(cursorX + cursorW, cursorY + _lineHeight - 2));
        }
        else
        {
            // Block cursor
            dc.DrawRectangle(Theme.CursorBackground, null, new Rect(cursorX, cursorY, cursorW, _lineHeight));
            if (_cursor.Column < lineText.Length)
            {
                var ch = lineText.Substring(_cursor.Column, GraphemeLength(lineText, _cursor.Column));
                var ft = FormatText(ch, Theme.CursorForeground);
                dc.DrawText(ft, new Point(cursorX, cursorY + (_lineHeight - ft.Height) / 2));
            }
        }
    }

    private void DrawExtraCursors(DrawingContext dc, int line, double y, double textLeft, string lineText)
    {
        if (!_isActive || _extraCursors.Count == 0) return;
        if (!_cursorVisible) return;

        foreach (var (ecLine, ecCol) in _extraCursors)
        {
            if (ecLine != line) continue;
            double cx = textLeft + GetVisualX(lineText, ecCol) - _scrollOffsetX;
            double cw = ecCol < lineText.Length ? CursorGlyphWidth(lineText, ecCol) : _charWidth;

            if (_mode == VimMode.Insert || _mode == VimMode.Command ||
                _mode == VimMode.SearchForward || _mode == VimMode.SearchBackward)
            {
                // Thin line cursor in insert mode
                var pen = new Pen(Theme.InsertCursor, 2);
                dc.DrawLine(pen, new Point(cx, y), new Point(cx, y + _lineHeight));
            }
            else
            {
                // Block cursor in normal mode — use a slightly transparent version of the cursor color
                var extraBrush = new SolidColorBrush(Color.FromArgb(180,
                    Theme.CursorBackground is SolidColorBrush scb ? scb.Color.R : (byte)0x50,
                    Theme.CursorBackground is SolidColorBrush scb2 ? scb2.Color.G : (byte)0xFA,
                    Theme.CursorBackground is SolidColorBrush scb3 ? scb3.Color.B : (byte)0x78));
                dc.DrawRectangle(extraBrush, null, new Rect(cx, y, cw, _lineHeight));
                if (ecCol < lineText.Length)
                {
                    var ft = FormatText(lineText.Substring(ecCol, GraphemeLength(lineText, ecCol)), Theme.CursorForeground);
                    dc.DrawText(ft, new Point(cx, y + (_lineHeight - ft.Height) / 2));
                }
            }
        }
    }

    private void DrawImeCompositionUnderline(DrawingContext dc, double cursorX, double cursorY)
    {
        if (string.IsNullOrEmpty(_imeCompositionText)) return;

        int len = _imeCompositionText.Length;
        double underlineY = cursorY + _lineHeight - 1;
        double CharX(int col) => cursorX + (col > 0 ? FormatText(_imeCompositionText[..Math.Clamp(col, 0, len)], Theme.Foreground).Width : 0);

        // Build clause segments from the clause-start offsets. Fall back to a single
        // segment covering the whole composition when no segmentation is available.
        var bounds = new List<int> { 0 };
        foreach (int s in _imeClauseStarts)
            if (s > 0 && s < len && !bounds.Contains(s)) bounds.Add(s);
        bounds.Sort();
        bounds.Add(len);

        var thinPen = new Pen(Theme.InsertCursor, 1);
        for (int i = 0; i + 1 < bounds.Count; i++)
        {
            int cs = bounds[i], ce = bounds[i + 1];
            if (ce <= cs) continue;
            // Leave a 2px gap before each clause boundary so segments read as separate.
            double x0 = CharX(cs);
            double x1 = CharX(ce) - (ce < len ? 2 : 0);
            if (x1 <= x0) x1 = x0 + 1;

            bool isTarget = _imeTargetClauseStart >= 0
                && cs >= _imeTargetClauseStart && ce <= _imeTargetClauseEnd;
            if (isTarget)
            {
                // Focused clause: translucent background + thick underline.
                var hl = new SolidColorBrush(Theme.InsertCursor is SolidColorBrush sb
                    ? Color.FromArgb(48, sb.Color.R, sb.Color.G, sb.Color.B)
                    : Color.FromArgb(48, 0x80, 0x80, 0xFF));
                dc.DrawRectangle(hl, null, new Rect(x0, cursorY, Math.Max(1, x1 - x0), _lineHeight));
                dc.DrawLine(new Pen(Theme.InsertCursor, 2), new Point(x0, underlineY), new Point(x1, underlineY));
            }
            else
            {
                dc.DrawLine(thinPen, new Point(x0, underlineY), new Point(x1, underlineY));
            }
        }
    }

    private void DrawImeCandidatePopup(DrawingContext dc, double textLeft, Size size)
    {
        if (_imeCandidates.Length == 0) return;

        const int maxVisible = 8;
        int count = Math.Min(maxVisible, _imeCandidates.Length);
        var items = _imeCandidates.Take(count)
            .Select((c, i) => $"{i + 1}. {c}")
            .ToArray();

        var texts = new FormattedText[count];
        double maxTextWidth = 0;
        for (int i = 0; i < count; i++)
        {
            var ft = FormatText(items[i], Theme.Foreground);
            texts[i] = ft;
            maxTextWidth = Math.Max(maxTextWidth, ft.Width);
        }

        double rowH = Math.Max(_lineHeight, texts.Max(static t => t.Height));
        double padX = 8;
        double padY = 4;
        double popupW = maxTextWidth + (padX * 2);
        double popupH = (rowH * count) + (padY * 2);

        var cursor = GetCursorPixelPosition();
        double x = cursor.X;
        double y = cursor.Y + _lineHeight + 2;

        if (x + popupW > size.Width)
            x = Math.Max(textLeft, size.Width - popupW - 2);

        if (y + popupH > size.Height)
            y = Math.Max(0, cursor.Y - popupH - 2);

        dc.DrawRectangle(PopupChrome.Bg3, PopupChrome.Border, new Rect(x, y, popupW, popupH));

        int selected = _imeCandidateSelection;
        for (int i = 0; i < count; i++)
        {
            double rowY = y + padY + (rowH * i);
            if (i == selected)
            {
                dc.DrawRectangle(Theme.SelectionBg, null, new Rect(x + 1, rowY, popupW - 2, rowH));
            }

            var ft = texts[i];
            dc.DrawText(ft, new Point(x + padX, rowY + (rowH - ft.Height) / 2));
        }
    }

    /// <summary>
    /// Returns the canvas-local pixel position of the top-left corner of the cursor cell.
    /// Used to position the IME composition window.
    /// </summary>
    public Point GetCursorPixelPosition()
    {
        MeasureChar();
        var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
        string line = _cursor.Line < _lines.Length ? _lines[_cursor.Line] : string.Empty;
        int cursorCol = Math.Clamp(_cursor.Column, 0, line.Length);
        int cursorVisualLine = GetCursorVisualLine();
        var segment = GetVisualSegment(cursorVisualLine);
        SetActiveLine(_cursor.Line);
        double lineOffsetX = EffectiveWrapLines ? GetVisualX(line, segment.StartColumn) : _scrollOffsetX;
        double x = gutterWidth + GetVisualX(line, cursorCol) - lineOffsetX;
        double y = cursorVisualLine * _lineHeight - _scrollOffsetY;
        return new Point(Math.Max(gutterWidth, x), y);
    }

    /// <summary>
    /// Caret pixel position including the in-flight IME composition offset, so the native
    /// candidate window anchors under the converting clause (the caret the user sees) rather
    /// than the composition's start column. Falls back to <see cref="GetCursorPixelPosition"/>
    /// when no composition is active.
    /// </summary>
    public Point GetImeCaretPixelPosition()
    {
        var p = GetCursorPixelPosition();
        if (string.IsNullOrEmpty(_imeCompositionText)) return p;

        int caretChars = _imeCompositionCursor < 0
            ? _imeCompositionText.Length
            : Math.Clamp(_imeCompositionCursor, 0, _imeCompositionText.Length);
        if (caretChars <= 0) return p;

        double advance = FormatText(_imeCompositionText[..caretChars], Theme.Foreground).Width;
        return new Point(p.X + advance, p.Y);
    }

    // ─────────────── Character width helpers ───────────────

    /// <summary>
    /// Number of UTF-16 <c>char</c> units the glyph at <paramref name="col"/> occupies — more than 1
    /// for surrogate-pair emoji, variation selectors, ZWJ sequences, and flag pairs. Used so the
    /// cursor box spans the whole glyph instead of measuring/drawing just one code unit of it.
    /// </summary>
    private static int GraphemeLength(string line, int col) => GraphemeCluster.LengthAt(line, col);

    /// <summary>Visual width of the glyph at <paramref name="col"/>, grapheme-cluster aware.</summary>
    private double CursorGlyphWidth(string line, int col) =>
        GetVisualX(line, col + GraphemeLength(line, col)) - GetVisualX(line, col);

    private double CharW(char c)
    {
        if (c == '\t') return _charWidth;
        if (_charWidthCache.TryGetValue(c, out double w)) return w;
        var ft = new FormattedText(c.ToString(), CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, _typeface, _fontSize, Brushes.White, GetDpi());
        w = ft.WidthIncludingTrailingWhitespace;
        _charWidthCache[c] = w;
        return w;
    }

    /// <summary>
    /// Width of the character at <paramref name="col"/> in the line currently set via
    /// <see cref="SetActiveLine"/> — honors the markdown table column-alignment override for
    /// that column when one is active, otherwise falls back to the plain measured width.
    /// </summary>
    private double CharW(char c, int col)
    {
        if (_activeLineOverrides != null && _activeLineOverrides.TryGetValue(col, out double w)) return w;
        return CharW(c);
    }

    /// <summary>Must be called before any GetVisualX/VisualXToCol/CharW(char,int) use for a given buffer line.</summary>
    private void SetActiveLine(int lineIndex)
    {
        // While editing inside a table, the whole table is shown raw (unaligned). Table alignment
        // is recomputed on every edit, and while an IME is composing the edited line's overrides
        // are dropped entirely (the composition text is spliced in and shifts columns) — so an
        // aligned table would flip between raw-while-composing and stretched-on-commit on every
        // keystroke, which reads as the alignment "running or not running". Suppressing the entire
        // enclosing table (not just the caret row) keeps every column stable while you edit any
        // cell, and re-aligns in one step when insert mode is left. The suppressed range is only
        // set in Insert/Replace mode (which also covers the Vim-disabled resting state); Normal-mode
        // viewing/navigation keeps the table aligned.
        Dictionary<int, double>? table = null;
        bool tableSuppressed = _suppressedTableStart >= 0 && lineIndex >= _suppressedTableStart && lineIndex <= _suppressedTableEnd;
        if (!tableSuppressed && _tableColumnOverrides.Count > 0)
            _tableColumnOverrides.TryGetValue(lineIndex, out table);

        var colors = lineIndex >= 0 && lineIndex < _lines.Length ? ColorSwatchOverrides(_lines[lineIndex]) : null;
        if (colors is null) { _activeLineOverrides = table; return; }
        if (table is null) { _activeLineOverrides = colors; return; }

        // 表の列揃えと色見本が同じ行に乗るとき（表のセルに色を書いた行）は、見本の幅を表の幅に足す
        var merged = new Dictionary<int, double>(table);
        string line = _lines[lineIndex];
        double extra = OverlayRenderer.ColorSwatchExtraWidth(_lineHeight);
        foreach (var col in colors.Keys)
            merged[col] = (table.TryGetValue(col, out double w) ? w : CharW(line[col])) + extra;
        _activeLineOverrides = merged;
    }

    /// <summary>
    /// 色見本ぶん後ろの文字をズラすための、行の文字幅の上書き（色テキストの最後の文字 → 本来の幅＋見本の幅）。
    /// 色の無い行・見本を出さない設定・長大な行（列を等幅で近似するので上書きが効かない）は null。
    /// 行の文字列ごとに覚えておく（行を描く・測るたびに色を探し直さない）。
    /// </summary>
    private Dictionary<int, double>? ColorSwatchOverrides(string line)
    {
        if (!_showColorPreview || line.Length == 0 || line.Length > LongLineCharacterThreshold) return null;
        if (_colorSwatchOverrideCache.TryGetValue(line, out var cached)) return cached;

        Dictionary<int, double>? overrides = null;
        var colors = OverlayRenderer.FindColors(line);
        if (colors.Count > 0)
        {
            double extra = OverlayRenderer.ColorSwatchExtraWidth(_lineHeight);
            overrides = [];
            foreach (var (start, length, _) in colors)
            {
                int last = start + length - 1;
                overrides[last] = CharW(line[last]) + extra;
            }
        }
        if (_colorSwatchOverrideCache.Count > 4096) _colorSwatchOverrideCache.Clear();
        _colorSwatchOverrideCache[line] = overrides;
        return overrides;
    }

    /// <summary>
    /// Recomputes <see cref="_suppressedTableStart"/>/<see cref="_suppressedTableEnd"/>: the line
    /// range of the table the cursor is currently editing, or [-1,-1] when the cursor is not inside
    /// a table in an editing mode. Cheap — scans the already-detected <see cref="_tableBlocks"/>.
    /// </summary>
    private void UpdateSuppressedTableRange()
    {
        _suppressedTableStart = _suppressedTableEnd = -1;
        if (_mode is not (VimMode.Insert or VimMode.Replace)) return;
        foreach (var block in _tableBlocks)
        {
            if (_cursor.Line >= block.StartLine && _cursor.Line <= block.EndLine)
            {
                _suppressedTableStart = block.StartLine;
                _suppressedTableEnd = block.EndLine;
                return;
            }
        }
    }

    /// <summary>
    /// 折り返さないときの横の広がりに使う、行の幅の見積もり（<see cref="SetActiveLine"/> 済みであること）。
    ///
    /// <para>全行を <see cref="GetVisualX"/> で測ってはいけない。あれは行を WPF で整形して全文字の境界を
    /// 取るので、日本語の多い文書ではフォールバックの解決が文字ごとに走り、2900 行・16 万字の Markdown を
    /// 差分の左右に出すだけで UI スレッドが 3.5 秒止まった。広がりはスクロールの上限にしか使わないので、
    /// 文字ごとの幅の覚え書き（<see cref="CharW(char, int)"/>）の和で足りる。整形済みの行はその値をそのまま使う。</para>
    ///
    /// <para>見積もりは小さく出ないようにしてある（小さいと行末へスクロールできない）。タブは行頭に置いた
    /// ときの幅（＝タブ1つぶんの最大）で数え、表の列揃えの上書きは <see cref="CharW(char, int)"/> が反映する。</para>
    /// </summary>
    /// <summary>
    /// 行ごとの横幅の見積もりを、いまの行配列に合わせる。編集のたびに全行の全文字の幅を引き直していた
    /// （7500行の .cs で打鍵時間の 2 割）。前の配列と先頭・末尾で同じ行の見積もりはそのまま引き継ぎ、
    /// 変わった行だけ未計算にする（<see cref="LineExtent"/> が必要になったときに測る）。
    /// </summary>
    private void SyncLineExtents()
    {
        if (ReferenceEquals(_lineExtentsLines, _lines)) return;
        var oldLines = _lineExtentsLines;
        var oldExtents = _lineExtents;
        int n = _lines.Length;
        var extents = new double[n];
        Array.Fill(extents, double.NaN);
        if (oldLines != null && oldExtents.Length == oldLines.Length)
        {
            int m = oldLines.Length, max = Math.Min(n, m), prefix = 0, suffix = 0;
            while (prefix < max && SameLine(oldLines[prefix], _lines[prefix])) prefix++;
            while (suffix < max - prefix && SameLine(oldLines[m - 1 - suffix], _lines[n - 1 - suffix])) suffix++;
            Array.Copy(oldExtents, extents, prefix);
            Array.Copy(oldExtents, m - suffix, extents, n - suffix, suffix);
        }
        _lineExtents = extents;
        _lineExtentsLines = _lines;

        static bool SameLine(string a, string b) => ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.Ordinal);
    }

    private double LineExtent(int line)
    {
        double extent = _lineExtents[line];
        if (double.IsNaN(extent))
            _lineExtents[line] = extent = EstimateLineExtent(_lines[line]);
        return extent;
    }

    private void InvalidateLineExtents()
    {
        _maxLineWidthCacheLines = null;
        _lineExtentsLines = null;
        _lineExtents = [];
    }

    private double EstimateLineExtent(string lineText)
    {
        if (lineText.Length == 0) return 0;
        // 長大な行は GetVisualX 自体が文字数×幅の近似で安い。整形済みの行は正確な値が手元にある。
        if (lineText.Length > LongLineCharacterThreshold || _textBoundaryCache.ContainsKey(lineText))
            return GetVisualX(lineText, lineText.Length);

        double width = 0;
        for (int i = 0; i < lineText.Length; i++)
            width += lineText[i] == '\t' ? TabExtentWidth() : CharW(lineText[i], i);
        return width;
    }

    /// <summary>タブ1つが取りうる最大の幅（行頭に置いたときの幅）。</summary>
    private double TabExtentWidth() => Math.Max(_charWidth, GetTextBoundaries("\t")[1]);

    /// <summary>Visual X offset (in pixels) for character index <paramref name="col"/> in <paramref name="line"/>.</summary>
    private double GetVisualX(string line, int col)
    {
        int limit = Math.Clamp(col, 0, line.Length);
        if (line.Length > LongLineCharacterThreshold)
            return limit * Math.Max(1, _charWidth);

        if (_activeLineOverrides == null || _activeLineOverrides.Count == 0)
            return GetTextBoundaries(line)[limit];

        // Markdown table alignment intentionally stretches selected character cells beyond
        // their natural layout width, so apply only those deltas on top of the real boundary.
        double x = GetTextBoundaries(line)[limit];
        foreach (var (column, width) in _activeLineOverrides)
        {
            if (column >= limit || column >= line.Length) continue;
            double naturalWidth = GetTextBoundaries(line)[column + 1] - GetTextBoundaries(line)[column];
            x += width - naturalWidth;
        }
        return x;
    }

    /// <summary>Convert a visual X pixel offset to a character index in <paramref name="line"/>.</summary>
    private int VisualXToCol(string line, double visualX)
    {
        if (line.Length > LongLineCharacterThreshold)
        {
            double charWidth = Math.Max(1, _charWidth);
            return Math.Clamp((int)Math.Round(Math.Max(0, visualX) / charWidth), 0, line.Length);
        }

        int i = 0;
        while (i < line.Length)
        {
            int next = GraphemeCluster.NextBoundary(line, i, 1);
            double left = GetVisualX(line, i);
            double right = GetVisualX(line, next);
            if ((left + right) / 2 >= visualX) return i;
            i = next;
        }
        return line.Length;
    }

    private double[] GetTextBoundaries(string text)
    {
        if (_textBoundaryCache.TryGetValue(text, out var cached)) return cached;
        var boundaries = TextBoundaryMeasurer.Measure(text, _typeface, _fontSize, GetDpi());
        _textBoundaryCache[text] = boundaries;
        return boundaries;
    }

    /// <summary>
    /// Recomputes the markdown table column-alignment overrides for the current <see cref="_lines"/>.
    /// Cheap no-op when the feature is off or there's no table in the document.
    /// </summary>
    private void RecomputeTableOverrides()
    {
        if (!_markdownTableAlignEnabled)
        {
            _tableColumnOverrides = [];
            _tableBlocks = [];
            UpdateSuppressedTableRange();
            return;
        }
        MeasureChar();
        _tableColumnOverrides = ComputeTableColumnOverrides(_lines);
        UpdateSuppressedTableRange();
    }

    /// <summary>
    /// For every detected GFM table block, measures each column's widest already-authored span
    /// (real font metrics, so it adapts to full-width characters) and records, per row, how much
    /// extra width the gap before that row's closing '|' needs so every row's pipes land at the
    /// same X. The target is the widest existing span rather than content+fixed-padding, because
    /// formatters like prettier pad cells by character *count* — a full-width cell can already
    /// render wider than a same-char-count half-width cell, and only ever needs stretching, never
    /// shrinking, to match. A row whose span is already the widest in its column gets no override.
    /// </summary>
    private Dictionary<int, Dictionary<int, double>> ComputeTableColumnOverrides(string[] lines)
    {
        var result = new Dictionary<int, Dictionary<int, double>>();
        if (lines.Length == 0) { _tableBlocks = []; return result; }

        var blocks = Editor.Core.Editing.MarkdownTableLayout.FindBlocks(lines);
        _tableBlocks = blocks;
        if (blocks.Count == 0) return result;

        foreach (var block in blocks)
        {
            int rowCount = block.EndLine - block.StartLine + 1;
            var rowSpans = new List<Editor.Core.Editing.MarkdownTableLayout.CellSpan>[rowCount];
            int colCount = 0;

            for (int r = 0; r < rowCount; r++)
            {
                rowSpans[r] = Editor.Core.Editing.MarkdownTableLayout.SplitCellSpans(lines[block.StartLine + r]);
                colCount = Math.Max(colCount, rowSpans[r].Count);
            }
            if (colCount == 0) continue;

            var colWidth = new double[colCount];
            for (int r = 0; r < rowCount; r++)
            {
                string line = lines[block.StartLine + r];
                var spans = rowSpans[r];
                for (int c = 0; c < spans.Count; c++)
                {
                    double spanWidth = 0;
                    for (int i = spans[c].Start; i < spans[c].End; i++) spanWidth += CharW(line[i]);
                    if (spanWidth > colWidth[c]) colWidth[c] = spanWidth;
                }
            }

            for (int r = 0; r < rowCount; r++)
            {
                int lineIndex = block.StartLine + r;
                string line = lines[lineIndex];
                var spans = rowSpans[r];
                for (int c = 0; c < spans.Count; c++)
                {
                    var span = spans[c];
                    if (span.End >= line.Length || line[span.End] != '|') continue; // no closing pipe to align

                    double spanWidth = 0;
                    for (int i = span.Start; i < span.End; i++) spanWidth += CharW(line[i]);

                    double extra = colWidth[c] - spanWidth;
                    if (extra <= 0.5) continue;

                    int widenCol = span.End > span.Start ? span.End - 1 : span.End;
                    double baseWidth = CharW(line[widenCol]);

                    if (!result.TryGetValue(lineIndex, out var perLine))
                        result[lineIndex] = perLine = [];
                    perLine[widenCol] = baseWidth + extra;
                }
            }
        }

        return result;
    }

    private double GetDpi()
    {
        if (!double.IsNaN(_frameDpi)) return _frameDpi;
        try { return VisualTreeHelper.GetDpi(this).PixelsPerDip; }
        catch { return 1.0; }
    }

    private FormattedText FormatText(string text, Brush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _typeface,
            _fontSize,
            brush,
            GetDpi());
    }

    private static void ApplySemanticModifierStyle(
        FormattedText text, int start, int length, bool italic, bool deprecated)
    {
        if (length <= 0) return;
        if (italic) text.SetFontStyle(FontStyles.Italic, start, length);
        if (deprecated) text.SetTextDecorations(TextDecorations.Strikethrough, start, length);
    }

    /// <summary>Formats text in the italic typeface at <paramref name="sizeScale"/> times the normal
    /// font size (used for inlay hints).</summary>
    private FormattedText FormatScaledText(string text, Brush brush, double sizeScale)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _italicTypeface,
            _fontSize * sizeScale,
            brush,
            GetDpi());
    }

    private GlyphMetrics BuildGlyphMetrics() => new(FormatText, FormatScaledText, GetVisualX, _lineHeight, _charWidth, DrawLabelText, ScaledLabel);

    private void MeasureChar()
    {
        if (_charWidth > 0) return;
        var ft = new FormattedText(
            "M",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _typeface,
            _fontSize,
            Brushes.White,
            GetDpi());
        _charWidth = ft.Width;
        _lineHeight = ft.Height + 2;
    }

    private void EnsureCursorVisible()
    {
        MeasureChar();
        if (_lineHeight == 0) return;

        double previousOffsetY = _scrollOffsetY;
        double previousOffsetX = _scrollOffsetX;
        double cursorY = GetCursorVisualLine() * _lineHeight;
        double viewHeight = UsableViewportHeight;
        double margin = _scrollOff * _lineHeight;

        if (cursorY < _scrollOffsetY + margin)
            _scrollOffsetY = Math.Max(0, cursorY - margin);
        else if (cursorY + _lineHeight > _scrollOffsetY + viewHeight - margin)
            _scrollOffsetY = cursorY + _lineHeight + margin - viewHeight;

        if (EffectiveWrapLines)
        {
            _scrollOffsetX = 0;
        }
        else
        {
            var (_, _, _, _, _, gutterWidth) = GetGutterMetrics();
            double viewportWidth = Math.Max(0, UsableViewportWidth - gutterWidth);
            string line = _cursor.Line < _lines.Length ? _lines[_cursor.Line] : string.Empty;
            int cursorCol = Math.Clamp(_cursor.Column, 0, line.Length);
            SetActiveLine(_cursor.Line);
            double cursorX = GetVisualX(line, cursorCol);
            double cursorW = cursorCol < line.Length ? CursorGlyphWidth(line, cursorCol) : _charWidth;
            double marginX = 4 * _charWidth;

            if (viewportWidth > 0)
            {
                if (cursorX < _scrollOffsetX + marginX)
                    _scrollOffsetX = Math.Max(0, cursorX - marginX);
                else if (cursorX + cursorW > _scrollOffsetX + viewportWidth - marginX)
                    _scrollOffsetX = cursorX + cursorW + marginX - viewportWidth;
            }
        }

        double maxOffsetY = MaxScrollOffsetY;
        double maxOffsetX = EffectiveWrapLines
            ? 0
            : Math.Max(0, TotalContentWidth - UsableViewportWidth);
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0, maxOffsetY);
        _scrollOffsetX = EffectiveWrapLines ? 0 : Math.Clamp(_scrollOffsetX, 0, maxOffsetX);
        AnimateScrollFrom(previousOffsetY);
        if (_scrollOffsetY != previousOffsetY || _scrollOffsetX != previousOffsetX)
            ScrollChanged?.Invoke(_scrollOffsetY, _scrollOffsetX);
        else
            CursorRevealedInPlace?.Invoke();
    }

    private void StartCursorBlink()
    {
        _cursorTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(530)
        };
        _cursorTimer.Tick += (_, _) =>
        {
            _cursorVisible = !_cursorVisible;
            InvalidateVisual();
        };
        _cursorTimer.Start();
    }

    public void ResetCursorBlink()
    {
        _cursorVisible = true;
        _cursorTimer?.Stop();
        _cursorTimer?.Start();
        InvalidateVisual();
    }
}
