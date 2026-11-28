using System.Windows;
using Editor.Controls.Themes;
using Editor.Core.Config;
using Editor.Core.Engine;
using Editor.Core.Extensibility;
using Editor.Core.Models;

namespace Editor.Controls;

/// <summary>
/// コマンドモードの周り：複数行のメッセージ、履歴窓（q: / Ctrl+F）、外部コマンド（:! :r !cmd :w !cmd）を
/// UI スレッドの外で走らせること、:highlight の色、ホストへ渡す窓・一覧の要求。
/// </summary>
public partial class VimEditorControl
{
    /// <summary>:only :resize :wincmd x/r/T/p/t/b/= など、窓の並びの操作（ホストが窓を持つ）。</summary>
    public event EventHandler<WindowCommandRequestedEvent>? WindowCommandRequested;

    /// <summary>:cfirst :clast :cnfile :colder :cdo :cfdo :lvimgrep など、一覧の追加の操作（ホストが一覧を持つ）。</summary>
    public event EventHandler<ListCommandRequestedEvent>? ListCommandRequested;

    /// <summary>
    /// The host's buffer list for :ls :b :bn :bd :wa :qa :bufdo :argdo (e.g. its editor tabs).
    /// Null keeps the editor's own buffers.
    /// </summary>
    public IEditorWorkbench? Workbench
    {
        get => _engine.Workbench;
        set => _engine.Workbench = value;
    }

    /// <summary>:cd / :pwd — base folder for relative paths in Ex commands and :! (the process directory is never changed).</summary>
    public string? WorkingDirectory
    {
        get => _engine.WorkingDirectory;
        set => _engine.WorkingDirectory = value;
    }

    /// <summary>How long :! may run before it is stopped.</summary>
    public TimeSpan ShellCommandTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// :source — Vim script（vimrc の書き方）をこのエディタの設定へ読み込んで効かせる（:set :map :hi :command …）。
    /// ファイルを開く・閉じる行（セッション）はホストが別に扱う。読めなければ false。
    /// </summary>
    public bool SourceScript(string path)
    {
        if (!System.IO.File.Exists(path))
        {
            ShowMessageOnBar($"E: E484: Can't open file {path}");
            return false;
        }
        _engine.Config.SourceFile(path);
        ProcessVimEvents([VimEvent.OptionsChanged(), VimEvent.HighlightChanged("")]);
        ShowMessageOnBar($"\"{path}\" を読み込みました");
        return true;
    }

    // ── 複数行のメッセージ ────────────────────────────────────────────

    private void ShowMessageOnBar(string message)
    {
        var bar = ActiveStatusBar;
        if (message.Contains('\n'))
        {
            bar.UpdateStatus("");
            bar.ShowMessage(message, Math.Max(80, ActualHeight * 0.4));
            return;
        }
        bar.UpdateStatus(message);
    }

    // 一覧が開いている間の 1 打目：Enter・Esc・Space は閉じるだけ、ほかは閉じてからそのまま効かせる
    private bool TryConsumeMessageKey(string key, bool ctrl)
    {
        var bar = ActiveStatusBar;
        if (!bar.IsMessageOpen) return false;
        bar.HideMessage();
        return !ctrl && key is "Return" or "Escape" or " ";
    }

    private void HideMessageOnMouse()
    {
        if (ActiveStatusBar.IsMessageOpen) ActiveStatusBar.HideMessage();
    }

    // ── 履歴窓 ──────────────────────────────────────────────────────

    private const int CommandWindowLines = 7;

    private sealed class CommandWindowSession(char kind, VimEngine engine)
    {
        public char Kind { get; } = kind;
        public VimEngine Engine { get; } = engine;
        public int Top { get; set; }
    }

    private CommandWindowSession? _commandWindow;

    /// <summary>Whether the command-line window (q:) is open. Exposed for tests.</summary>
    internal bool IsCommandWindowOpen => _commandWindow != null;

    private void OpenCommandWindow(CommandWindowRequestedEvent request)
    {
        var config = new VimConfig();
        config.Options.TabStop = _engine.Options.TabStop;
        config.Options.ShiftWidth = _engine.Options.ShiftWidth;
        config.Options.ExpandTab = _engine.Options.ExpandTab;
        var engine = new VimEngine(config);
        var lines = request.History.Concat([request.Current]).ToList();
        engine.SetText(string.Join("\n", lines));
        engine.SetCursorPosition(new CursorPosition(lines.Count - 1, Math.Max(0, request.Current.Length - 1)));
        _commandWindow = new CommandWindowSession(request.Kind, engine);
        RenderCommandWindow();
    }

    private void CloseCommandWindow()
    {
        _commandWindow = null;
        ActiveStatusBar.HideCommandWindow();
    }

    private bool TryHandleCommandWindowKey(string key, bool ctrl, bool shift, bool alt)
    {
        if (_commandWindow is not { } window) return false;
        var engine = window.Engine;

        if (ctrl && key is "c" or "C")
        {
            CloseCommandWindow();
            return true;
        }
        if (!ctrl && engine.Mode == VimMode.Normal && key is "Return" or "Escape")
        {
            var line = engine.CurrentBuffer.Text.GetLine(engine.Cursor.Line);
            CloseCommandWindow();
            if (key == "Return")
                ProcessVimEvents(_engine.ExecuteCommandWindowLine(window.Kind, line));
            return true;
        }

        var events = engine.ProcessKey(key, ctrl, shift, alt);
        if (events.Any(e => e is WindowCloseRequestedEvent or QuitRequestedEvent))
        {
            CloseCommandWindow();
            return true;
        }
        RenderCommandWindow();
        return true;
    }

    private void RenderCommandWindow()
    {
        if (_commandWindow is not { } window) return;
        var engine = window.Engine;
        var text = engine.CurrentBuffer.Text;
        int cursor = engine.Cursor.Line;
        if (cursor < window.Top) window.Top = cursor;
        if (cursor >= window.Top + CommandWindowLines) window.Top = cursor - CommandWindowLines + 1;
        window.Top = Math.Clamp(window.Top, 0, Math.Max(0, text.LineCount - 1));
        var visible = new List<string>();
        for (int l = window.Top; l < Math.Min(text.LineCount, window.Top + CommandWindowLines); l++)
            visible.Add(text.GetLine(l));

        var title = window.Kind == ':'
            ? "コマンドの履歴（Enter で実行・Ctrl+C か :q で閉じる）"
            : "検索の履歴（Enter で検索・Ctrl+C か :q で閉じる）";
        var status = engine.Mode switch
        {
            VimMode.Command => ":" + engine.CommandLine,
            VimMode.Insert => "-- INSERT --",
            VimMode.Visual or VimMode.VisualLine or VimMode.VisualBlock => "-- VISUAL --",
            _ => engine.StatusMessage ?? "",
        };
        ActiveStatusBar.ShowCommandWindow(title, visible, cursor - window.Top, engine.Cursor.Column,
            engine.Mode is VimMode.Insert or VimMode.Replace, status);
    }

    // ── 外部コマンド ─────────────────────────────────────────────────

    private void RunShellCommand(ShellCommandRequest request)
    {
        ShowStatusMessage($"実行中: {request.Command}");
        var timeout = ShellCommandTimeout;
        _ = RunShellCommandAsync(request, timeout);
    }

    private async Task RunShellCommandAsync(ShellCommandRequest request, TimeSpan timeout)
    {
        var (output, error) = await ShellCommandRunner.RunAsync(request, timeout);
        await Dispatcher.InvokeAsync(() => ProcessVimEvents(_engine.CompleteShellCommand(request, output, error)));
    }

    // ── :highlight ──────────────────────────────────────────────────

    // ホストが渡したテーマ（:highlight を重ねる前）
    private EditorTheme? _hostTheme;

    /// <summary>The theme actually drawn (the host's theme with :highlight on top). Exposed for tests.</summary>
    internal EditorTheme EffectiveTheme => _theme;

    private void ReapplyHighlights()
    {
        _theme = (_hostTheme ?? _theme).WithHighlights(_engine.Config.Highlights);
        ApplyTheme();
    }

    // ── :setf / :set ft= ─────────────────────────────────────────────

    private void ApplyFileType(string fileType)
    {
        if (fileType.Length == 0)
        {
            ShowStatusMessage($"  filetype={_engine.Syntax.LanguageName ?? ""}");
            return;
        }
        _engine.Syntax.SetLanguage(fileType);
        if (_engine.Syntax.LanguageName == null)
        {
            ShowStatusMessage($"E: 言語 {fileType} はこのエディタにありません");
            return;
        }
        UpdateAll();
        PushStatusBarState();
    }
}
