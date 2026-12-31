using Editor.Core.Engine;

namespace Editor.Core.Models;

/// <summary>Window commands the host owns (:only, :resize, Ctrl-W = + - &lt; &gt; _ |, :wincmd x/r/T/p/t/b).</summary>
public enum WindowCommandKind
{
    /// <summary>:close — close this window unless it is the last one (never a tab or the app).</summary>
    Close,
    Only,
    IncreaseHeight,
    DecreaseHeight,
    IncreaseWidth,
    DecreaseWidth,
    SetHeight,
    SetWidth,
    Equalize,
    Exchange,
    Rotate,
    MoveToNewTab,
    PreviousWindow,
    TopWindow,
    BottomWindow,
}

/// <summary>Quickfix / location list commands beyond next/prev/goto (:cfirst :clast :cnfile :colder :cdo …).</summary>
public enum ListCommandKind
{
    First,
    Last,
    NextFile,
    PreviousFile,
    Older,
    Newer,
    /// <summary>:cdo / :ldo — run <c>Argument</c> on every entry.</summary>
    Do,
    /// <summary>:cfdo / :lfdo — run <c>Argument</c> once in every file of the list.</summary>
    FileDo,
    /// <summary>:lvimgrep / :lgrep — search the current file only (<c>Argument</c> is the pattern).</summary>
    Grep,
}

/// <summary>How a shell command's output is used (run on a worker thread by the control).</summary>
public enum ShellCommandMode
{
    /// <summary>:!cmd — show the output.</summary>
    Show,
    /// <summary>:[range]!cmd — replace the lines with the output.</summary>
    Filter,
    /// <summary>:r !cmd — insert the output below the line.</summary>
    Read,
    /// <summary>:[range]w !cmd — feed the lines to the command, show the output.</summary>
    Write,
}

public enum ViewportAlign
{
    Top,
    Center,
    Bottom
}

public enum WindowNavDir { Next, Prev, Left, Right, Up, Down }

public enum TerminalCommandKind
{
    List,
    Next,
    Previous,
    Select,
    Close
}

/// <summary>Something the engine asks its host to do or redraw. Consumers switch on the concrete record.</summary>
public abstract record VimEvent;

public record TextChangedEvent : VimEvent;
public record GoToDefinitionRequestedEvent : VimEvent;
public record GoToImplementationRequestedEvent : VimEvent;
public record GoToTypeDefinitionRequestedEvent : VimEvent;
public record GoToDeclarationRequestedEvent : VimEvent;
public record QuickfixOpenRequestedEvent : VimEvent;
public record QuickfixCloseRequestedEvent : VimEvent;
public record LocationListOpenRequestedEvent : VimEvent;
public record LocationListCloseRequestedEvent : VimEvent;
public record FoldsChangedEvent : VimEvent;
public record OptionsChangedEvent : VimEvent;
public record GitBlameRequestedEvent : VimEvent;
public record GitStatusRequestedEvent : VimEvent;
public record GitDiffRequestedEvent : VimEvent;
public record GitLogRequestedEvent : VimEvent;
public record GitPushRequestedEvent : VimEvent;
public record GitPullRequestedEvent : VimEvent;
public record LspHoverRequestedEvent : VimEvent;
public record FindReferencesRequestedEvent : VimEvent;
public record CodeActionRequestedEvent : VimEvent;
public record QuickFixRequestedEvent : VimEvent;
public record FixAllRequestedEvent : VimEvent;
public record GitCommitRequestedEvent : VimEvent;
public record CallHierarchyRequestedEvent : VimEvent;
public record TypeHierarchyRequestedEvent : VimEvent;
public record MarkdownPreviewRequestedEvent : VimEvent;
public record WorkspaceDiagnosticsRequestedEvent : VimEvent;
public record ModeChangedEvent(VimMode Mode) : VimEvent;
public record CursorMovedEvent(CursorPosition Position) : VimEvent;
public record SelectionChangedEvent(Selection? Selection) : VimEvent;
public record SaveRequestedEvent(string? FilePath) : VimEvent;
/// <summary>:qa / :wqa / :xa. <c>AfterWrite</c>: close once the saves just requested have finished.</summary>
public record QuitRequestedEvent(bool Force, bool AfterWrite = false) : VimEvent;
public record OpenFileRequestedEvent(string FilePath) : VimEvent;
public record StatusMessageEvent(string Message) : VimEvent;
/// <summary>ヤンクした範囲（両端を含む）。<c>Linewise</c> なら行全体。</summary>
public record YankedEvent(CursorPosition Start, CursorPosition End, bool Linewise) : VimEvent;
/// <summary>画面内ジャンプ（:JumpWord など・.vimrc の :vsc ツール.InvokePeasyMotion）。札を出して打鍵を受けるのはホスト。</summary>
public record JumpLabelsRequestedEvent(Editor.Core.Navigation.JumpLabelKind Kind) : VimEvent;
/// <summary><c>Text</c> includes the prompt (":", "/", "?"); <c>Cursor</c> is the caret index in it (-1 = at the end).</summary>
public record CommandLineChangedEvent(string Text, int Cursor = -1) : VimEvent;
/// <summary>
/// q: / q/ / q? / Ctrl-F on the command line — open the command-line window. <c>History</c> is oldest first;
/// <c>Current</c> is what was typed so far (the last, editable line). The host runs the chosen line through
/// <c>VimEngine.ExecuteCommandWindowLine</c>.
/// </summary>
public record CommandWindowRequestedEvent(char Kind, IReadOnlyList<string> History, string Current) : VimEvent;
public record SearchResultChangedEvent(string Pattern, int MatchCount) : VimEvent;
public record NewTabRequestedEvent(string? FilePath) : VimEvent;
public record SplitRequestedEvent(bool Vertical, string? FilePath = null) : VimEvent;
public record WindowNavRequestedEvent(WindowNavDir Dir) : VimEvent;
/// <summary>:q / :close / :wq / :x. <c>AfterWrite</c>: close once the save just requested has finished.</summary>
public record WindowCloseRequestedEvent(bool Force, bool AfterWrite = false) : VimEvent;
public record WindowCommandRequestedEvent(WindowCommandKind Kind, int Count = 0) : VimEvent;
/// <summary><c>Count</c> is the [count] (1 when omitted); <c>Argument</c> the command for :cdo/:cfdo or the pattern for :lvimgrep.</summary>
public record ListCommandRequestedEvent(bool LocationList, ListCommandKind Kind, int Count = 1, string? Argument = null) : VimEvent;
public record ShellCommandRequestedEvent(ShellCommandRequest Request) : VimEvent;
public record HighlightChangedEvent(string Group) : VimEvent;
/// <summary>:set filetype=x / :setfiletype x — switch the syntax language.</summary>
public record FileTypeRequestedEvent(string FileType) : VimEvent;

/// <summary>
/// A shell command to run off the UI thread. The control runs it and hands the output back through
/// <c>VimEngine.CompleteShellCommand</c>; <c>BufferVersion</c> lets the engine refuse to apply output
/// to text that changed meanwhile.
/// </summary>
public sealed record ShellCommandRequest(
    string Command,
    ShellCommandMode Mode,
    int StartLine,
    int EndLine,
    string? Input,
    long BufferVersion,
    string? WorkingDirectory,
    int BufferId = 0);
public record NextTabRequestedEvent : VimEvent;
public record PrevTabRequestedEvent : VimEvent;
public record CloseTabRequestedEvent(bool Force) : VimEvent;
public record ViewportAlignRequestedEvent(ViewportAlign Align) : VimEvent;
/// <summary>Format request; <c>StartLine</c>/<c>EndLine</c> are 0-based inclusive, or null for the whole document.</summary>
public record FormatDocumentRequestedEvent(int? StartLine = null, int? EndLine = null) : VimEvent;
public record QuickfixNextEvent(int Count = 1) : VimEvent;
public record QuickfixPrevEvent(int Count = 1) : VimEvent;
public record QuickfixGotoEvent(int Index) : VimEvent;
public record LocationListNextEvent(int Count = 1) : VimEvent;
public record LocationListPrevEvent(int Count = 1) : VimEvent;
public record LocationListGotoEvent(int Index) : VimEvent;
public record GrepRequestedEvent(string Pattern, string? FileGlob, bool IgnoreCase) : VimEvent;
public record LspRenameRequestedEvent(string? NewName = null) : VimEvent;
public record CommandCompletionChangedEvent(string[] Items, int SelectedIndex) : VimEvent;
public record OpenUrlRequestedEvent(string Url) : VimEvent;
public record MkSessionRequestedEvent(string FilePath) : VimEvent;
public record SourceRequestedEvent(string FilePath) : VimEvent;
public record TerminalRequestedEvent(string? ShellCmd = null) : VimEvent;
public record TerminalCommandRequestedEvent(TerminalCommandKind Kind, int? TerminalNumber = null, bool Force = false) : VimEvent;
public record ReloadFileRequestedEvent(bool Force) : VimEvent;
public record HunkNavigateRequestedEvent(bool Forward) : VimEvent;
public record HunkStageRequestedEvent(bool Stage) : VimEvent;
public record SymbolsRequestedEvent(string? Query = null) : VimEvent;
/// <summary>
/// Scroll the viewport by <c>Lines</c> lines (positive = down, negative = up).
/// The engine has already clamped the cursor to stay on-screen; the UI layer
/// must apply the scroll and then honour the updated cursor position.
/// </summary>
public record ScrollLinesRequestedEvent(int Lines) : VimEvent;
public record SubstitutePreviewChangedEvent(IReadOnlyDictionary<int, string> PreviewLines) : VimEvent;
public record ProjectReplaceRequestedEvent(string Pattern, string Replacement, string? FileGlob, bool IgnoreCase) : VimEvent;
public record QuickfixReplaceRequestedEvent(string Replacement) : VimEvent;
