using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Editor.Controls.Themes;
using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Controls;

public partial class VimStatusBar : UserControl
{
    private EditorTheme _theme = EditorTheme.Dracula;

    /// <summary>
    /// 帯の配色の出所。モードの札（NORMAL など）だけでなく、帯の地・ファイル名・メッセージ・ブランチ・
    /// カーソル位置・補完の行もこのテーマから塗る（地は行番号の帯と同じ <see cref="EditorTheme.LineNumberBg"/>、
    /// 文字はすべて <see cref="EditorTheme.Foreground"/>。行番号の淡い色や構文の色は明色のテーマで地に沈む）。
    /// 以前は地と文字が暗色の直書きで、明色のテーマでもフッターだけ黒いままだった。
    /// </summary>
    public EditorTheme Theme
    {
        get => _theme;
        set
        {
            _theme = value ?? EditorTheme.Dracula;
            ApplyTheme();
        }
    }

    /// <summary>
    /// このバーを今どの編集ビューが代表しているか（共有バーとして複数の
    /// <see cref="VimEditorControl"/> にぶら下がっているときだけ意味を持つ）。
    /// <para>
    /// 分割・タブで複数のビューが1本のバーを共有すると、どのビューも自分の都合で書き込むため、
    /// 裏になったビューの再描画が<b>現在のファイル名・行数を上書きする</b>。持ち主を1つに決めて
    /// おき、持ち主でないビューの書き込みは自分の専用バーへ逃がすことでこれを防ぐ
    /// （<c>VimEditorControl.ActiveStatusBar</c>）。
    /// </para>
    /// <para><c>null</c>＝まだ誰も名乗っていない。この間はどのビューも書ける（従来どおりの挙動）。</para>
    /// </summary>
    internal object? Owner { get; set; }

    public VimStatusBar()
    {
        InitializeComponent();
        ApplyTheme();
    }

    private VimMode _mode = VimMode.Normal;
    private bool _vimEnabled = true;
    private bool _showMode = true;

    private void ApplyTheme()
    {
        var t = _theme;
        Background = t.LineNumberBg;
        FileText.Foreground = t.Foreground;
        FormatText.Foreground = t.Foreground;
        EncodingText.Foreground = t.Foreground;
        ModifiedText.Foreground = t.Foreground;
        CommandText.Foreground = t.Foreground;
        PosText.Foreground = t.Foreground;
        StatusText.Foreground = t.Foreground;
        BranchText.Foreground = t.Foreground;
        WildmenuBorder.Background = t.CurrentLineBg;
        WildmenuText.Foreground = t.Foreground;
        MessageBorder.Background = t.Background;
        MessageBorder.BorderBrush = t.IndentGuideBrush;
        MessageText.Foreground = t.Foreground;
        MessageHint.Foreground = t.Foreground;
        CommandWindowBorder.Background = t.Background;
        CommandWindowBorder.BorderBrush = t.IndentGuideBrush;
        CommandWindowTitle.Foreground = t.Foreground;
        CommandWindowStatus.Foreground = t.Foreground;
        CommandWindowText.Foreground = t.Foreground;
        RenderCommandLine();
        UpdateMode(_mode, _vimEnabled, _showMode);
    }

    /// <summary>
    /// Scales the status-bar text to follow the editor font size. The XAML font
    /// sizes were tuned for the default editor size (14 px), so each element is
    /// scaled by <c>editorFontSize / 14</c> to keep its relative proportion, and
    /// the bar's minimum height grows so larger text is not clipped.
    /// </summary>
    public void SetEditorFontSize(double editorFontSize)
    {
        var ratio = System.Math.Max(1, editorFontSize) / 14.0;
        ModeText.FontSize     = 13 * ratio;
        FileText.FontSize     = 12 * ratio;
        FormatText.FontSize   = 12 * ratio;
        EncodingText.FontSize = 12 * ratio;
        ModifiedText.FontSize = 12 * ratio;
        CommandText.FontSize  = 13 * ratio;
        StatusText.FontSize   = 12 * ratio;
        BranchText.FontSize   = 12 * ratio;
        PosText.FontSize      = 12 * ratio;
        WildmenuText.FontSize = 12 * ratio;
        MessageText.FontSize  = 12 * ratio;
        MessageHint.FontSize  = 11 * ratio;
        CommandWindowTitle.FontSize  = 11 * ratio;
        CommandWindowStatus.FontSize = 11 * ratio;
        CommandWindowText.FontSize   = 13 * ratio;
        StatusGrid.MinHeight  = 24 * ratio;
    }

    public void UpdateMode(VimMode mode, bool vimEnabled = true, bool showMode = true)
    {
        _mode = mode;
        _vimEnabled = vimEnabled;
        _showMode = showMode;
        if (!vimEnabled || !showMode)
        {
            ModeBorder.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }

        ModeBorder.Visibility = System.Windows.Visibility.Visible;
        (ModeText.Text, var bg) = mode switch
        {
            VimMode.Insert => ("-- INSERT --", _theme.StatusBarInsert),
            VimMode.Replace => ("-- REPLACE --", _theme.StatusBarReplace),
            VimMode.Visual => ("-- VISUAL --", _theme.StatusBarVisual),
            VimMode.VisualLine => ("-- VISUAL LINE --", _theme.StatusBarVisual),
            VimMode.VisualBlock => ("-- VISUAL BLOCK --", _theme.StatusBarVisual),
            VimMode.Command => ("-- COMMAND --", _theme.StatusBarNormal),
            VimMode.SearchForward => ("-- SEARCH --", _theme.StatusBarNormal),
            VimMode.SearchBackward => ("-- SEARCH -- ", _theme.StatusBarNormal),
            _ => ("NORMAL", _theme.StatusBarNormal)
        };
        ModeBorder.Background = bg;
        ModeText.Foreground = _theme.StatusBarFg;
    }

    public void UpdateFile(string? filePath, bool modified, string? fileFormat = null, string? fileEncoding = null)
        => UpdateFile(filePath, modified, fileFormat, fileEncoding, displayName: null);

    /// <summary>
    /// <paramref name="displayName"/> names a buffer that has no file path (a virtual document such as a diff
    /// side or an excerpt), so the bar shows that title instead of "[No Name]".
    /// </summary>
    public void UpdateFile(string? filePath, bool modified, string? fileFormat, string? fileEncoding, string? displayName)
    {
        FileText.Text = filePath != null
            ? System.IO.Path.GetFileName(filePath)
            : !string.IsNullOrEmpty(displayName) ? displayName : "[No Name]";
        FormatText.Text = fileFormat != null ? $" [{fileFormat}]" : "";
        EncodingText.Text = fileEncoding != null ? $" [{fileEncoding}]" : "";
        ModifiedText.Text = modified ? " [+]" : "";
    }

    /// <summary>The file line displayed (name, format, encoding, modified mark). Exposed for tests.</summary>
    internal string CurrentFileLine => FileText.Text + FormatText.Text + EncodingText.Text + ModifiedText.Text;

    private EventHandler? _fileFormatClicked;
    private EventHandler? _fileEncodingClicked;

    /// <summary>
    /// 改行形式の表示（<c>[dos]</c> など）がクリックされた。ホストが改行をそろえる操作などの入口に使う。
    /// 購読者がいるときだけ、その表示を押せる見た目（手のカーソル・ツールチップ）にする。
    /// </summary>
    public event EventHandler? FileFormatClicked
    {
        add { _fileFormatClicked += value; UpdateClickable(); }
        remove { _fileFormatClicked -= value; UpdateClickable(); }
    }

    /// <summary>
    /// 文字コードの表示（<c>[utf-8]</c> など）がクリックされた。ホストが文字コードを変換する操作などの入口に使う。
    /// 購読者がいるときだけ、その表示を押せる見た目（手のカーソル・ツールチップ）にする。
    /// </summary>
    public event EventHandler? FileEncodingClicked
    {
        add { _fileEncodingClicked += value; UpdateClickable(); }
        remove { _fileEncodingClicked -= value; UpdateClickable(); }
    }

    private void UpdateClickable()
    {
        FormatText.Cursor = _fileFormatClicked != null ? System.Windows.Input.Cursors.Hand : null;
        FormatText.ToolTip = _fileFormatClicked != null ? "改行コード（クリックで変更）" : null;
        EncodingText.Cursor = _fileEncodingClicked != null ? System.Windows.Input.Cursors.Hand : null;
        EncodingText.ToolTip = _fileEncodingClicked != null ? "文字コード（クリックで変更）" : null;
    }

    private void OnFormatTextClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_fileFormatClicked is null || string.IsNullOrEmpty(FormatText.Text))
            return;
        e.Handled = true;
        _fileFormatClicked(this, EventArgs.Empty);
    }

    private void OnEncodingTextClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_fileEncodingClicked is null || string.IsNullOrEmpty(EncodingText.Text))
            return;
        e.Handled = true;
        _fileEncodingClicked(this, EventArgs.Empty);
    }

    public void UpdateGitBranch(string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            BranchText.Text = "";
            BranchText.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }

        BranchText.Text = $"git:{branchName}";
        BranchText.Visibility = System.Windows.Visibility.Visible;
    }

    public void UpdateCursor(CursorPosition pos, int totalLines, bool ruler = true)
    {
        if (!ruler)
        {
            PosText.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }
        PosText.Visibility = System.Windows.Visibility.Visible;
        var pct = totalLines > 0 ? (int)((pos.Line + 1) * 100.0 / totalLines) : 0;
        PosText.Text = $"{pos.Line + 1}/{totalLines}  Col {pos.Column + 1}  {pct}%";
    }

    public void UpdateStatus(string message)
    {
        StatusText.Text = message;
        // 狭いと省略されるので、全文はツールチップで読めるようにする。
        StatusText.ToolTip = string.IsNullOrEmpty(message) ? null : message;
    }

    /// <summary>The status message currently displayed. Exposed for tests.</summary>
    internal string CurrentStatus => StatusText.Text;

    private string _commandLine = "";
    private int _commandCursor = -1;
    private string _commandComposition = "";
    private Run? _compositionRun;
    private Run? _caretRun;

    public void UpdateCommandLine(string text) => UpdateCommandLine(text, -1);

    /// <summary>
    /// コマンドラインの文字と、キャレットの位置（文字の添字、プロンプトの ":" を含む。-1 は入力中でない）。
    /// キャレットの文字は反転で見せる（末尾なら反転した空白）。
    /// </summary>
    public void UpdateCommandLine(string text, int cursor)
    {
        _commandLine = text ?? "";
        _commandCursor = cursor;
        RenderCommandLine();
    }

    /// <summary>Caret index currently shown on the command line. Exposed for tests.</summary>
    internal int CurrentCommandCursor => _commandCursor < 0 ? _commandLine.Length : Math.Min(_commandCursor, _commandLine.Length);

    // ── 複数行のメッセージ ─────────────────────────────────────────

    /// <summary>Whether the multi-line message list is open.</summary>
    public bool IsMessageOpen => MessageBorder.Visibility == Visibility.Visible;

    /// <summary>Shows a multi-line message above the bar. <paramref name="maxHeight"/> bounds the list (it scrolls beyond).</summary>
    public void ShowMessage(string text, double maxHeight)
    {
        MessageText.Text = text;
        MessageScroll.MaxHeight = Math.Max(48, maxHeight);
        MessageScroll.ScrollToTop();
        MessageBorder.Visibility = Visibility.Visible;
    }

    public void HideMessage()
    {
        if (MessageBorder.Visibility != Visibility.Visible) return;
        MessageBorder.Visibility = Visibility.Collapsed;
        MessageText.Text = "";
    }

    /// <summary>The multi-line message shown now (empty when closed). Exposed for tests.</summary>
    internal string CurrentMessage => IsMessageOpen ? MessageText.Text : "";

    // ── 履歴窓 ────────────────────────────────────────────────────

    public bool IsCommandWindowOpen => CommandWindowBorder.Visibility == Visibility.Visible;

    /// <summary>
    /// 履歴窓を描く。<paramref name="lines"/> は見える行だけ、<paramref name="cursorLine"/>/<paramref name="cursorColumn"/> はその中の位置。
    /// <paramref name="insert"/> なら下線のキャレット、そうでなければ反転のブロック。
    /// </summary>
    public void ShowCommandWindow(string title, IReadOnlyList<string> lines, int cursorLine, int cursorColumn, bool insert, string status)
    {
        CommandWindowTitle.Text = title;
        CommandWindowStatus.Text = status;
        CommandWindowStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        CommandWindowText.Inlines.Clear();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) CommandWindowText.Inlines.Add(new LineBreak());
            var line = lines[i];
            if (i != cursorLine)
            {
                CommandWindowText.Inlines.Add(new Run(line.Length == 0 ? " " : line));
                continue;
            }
            int col = Math.Clamp(cursorColumn, 0, line.Length);
            if (col > 0) CommandWindowText.Inlines.Add(new Run(line[..col]));
            var caret = new Run(col < line.Length ? line[col].ToString() : " ");
            if (insert)
                caret.TextDecorations = TextDecorations.Underline;
            else
            {
                caret.Background = _theme.CursorBackground;
                caret.Foreground = _theme.CursorForeground;
            }
            CommandWindowText.Inlines.Add(caret);
            if (col + 1 < line.Length) CommandWindowText.Inlines.Add(new Run(line[(col + 1)..]));
        }
        CommandWindowBorder.Visibility = Visibility.Visible;
    }

    public void HideCommandWindow()
    {
        CommandWindowBorder.Visibility = Visibility.Collapsed;
        CommandWindowText.Inlines.Clear();
    }

    /// <summary>Text shown in the command window (lines joined by a newline). Exposed for tests.</summary>
    internal string CurrentCommandWindowText =>
        IsCommandWindowOpen
            ? string.Concat(CommandWindowText.Inlines.Select(i => i is Run r ? r.Text : "\n"))
            : "";

    /// <summary>
    /// コマンドライン（<c>:</c> <c>/</c> <c>?</c>）で IME が組み立て中の文字。確定するまでは
    /// エンジンのコマンドラインに入っていないので、末尾に下線付きで重ねて見せる。空で消す。
    /// </summary>
    public void UpdateCommandLineComposition(string? composition)
    {
        composition ??= "";
        if (composition == _commandComposition) return;
        _commandComposition = composition;
        RenderCommandLine();
    }

    /// <summary>組み立て中の文字の先頭（無ければコマンドラインの末尾）の画面座標。IME の候補窓の位置合わせに使う。</summary>
    internal bool TryGetCommandLineCaretScreenRect(out Rect rect)
    {
        rect = Rect.Empty;
        if (!CommandText.IsVisible) return false;
        try
        {
            var pointer = _compositionRun?.ContentStart ?? _caretRun?.ContentStart ?? CommandText.ContentEnd;
            var local = pointer.GetCharacterRect(LogicalDirection.Forward);
            if (local.IsEmpty) return false;
            var top = CommandText.PointToScreen(local.TopLeft);
            var bottom = CommandText.PointToScreen(local.BottomLeft);
            rect = new Rect(top, new Point(top.X + 1, bottom.Y));
            return true;
        }
        catch { return false; }
    }

    /// <summary>コマンドライン欄に今見えている文字（組み立て中の文字を含む）。テスト用。</summary>
    internal string CurrentCommandLineText
        => CommandText.Visibility == Visibility.Visible
            ? string.Concat(CommandText.Inlines.OfType<Run>()
                // 末尾のキャレットは反転した空白（文字ではない）なので含めない
                .Where(r => !(ReferenceEquals(r, _caretRun) && CurrentCommandCursor >= _commandLine.Length))
                .Select(r => r.Text))
            : "";

    /// <summary>下線付きで重ねている組み立て中の文字。テスト用。</summary>
    internal string CurrentCommandComposition => _commandComposition;

    private void RenderCommandLine()
    {
        if (_commandLine.Length == 0 && _commandComposition.Length == 0)
        {
            _compositionRun = null;
            CommandText.Visibility = Visibility.Collapsed;
            FileInfoPanel.Visibility = Visibility.Visible;
            return;
        }

        CommandText.Inlines.Clear();
        _compositionRun = null;
        _caretRun = null;
        // 入力中（キャレット位置が来ている）のときだけキャレットを描く
        bool editing = _commandCursor >= 0;
        int caret = CurrentCommandCursor;
        if (caret > 0) CommandText.Inlines.Add(new Run(_commandLine[..caret]));
        if (_commandComposition.Length > 0)
        {
            // IME の組み立て中の文字はキャレットの位置に下線で差し込む
            _compositionRun = new Run(_commandComposition) { TextDecorations = TextDecorations.Underline };
            CommandText.Inlines.Add(_compositionRun);
        }
        if (editing)
        {
            _caretRun = new Run(caret < _commandLine.Length ? _commandLine[caret].ToString() : " ")
            {
                Background = _theme.CursorBackground,
                Foreground = _theme.CursorForeground,
            };
            CommandText.Inlines.Add(_caretRun);
            if (caret + 1 < _commandLine.Length) CommandText.Inlines.Add(new Run(_commandLine[(caret + 1)..]));
        }
        else if (caret < _commandLine.Length)
        {
            CommandText.Inlines.Add(new Run(_commandLine[caret..]));
        }
        CommandText.Visibility = Visibility.Visible;
        FileInfoPanel.Visibility = Visibility.Collapsed;
    }

    public void ShowCompletions(string[] items, int selectedIndex)
    {
        if (items.Length == 0) { HideCompletions(); return; }

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0) sb.Append("  ");
            if (i == selectedIndex)
                sb.Append($"[{items[i]}]");
            else
                sb.Append(items[i]);
        }
        WildmenuText.Text = sb.ToString();
        WildmenuBorder.Visibility = System.Windows.Visibility.Visible;
    }

    public void HideCompletions()
    {
        WildmenuBorder.Visibility = System.Windows.Visibility.Collapsed;
    }
}
