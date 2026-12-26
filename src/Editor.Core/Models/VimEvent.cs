using Editor.Core.Engine;

namespace Editor.Core.Models;

public enum VimEventType
{
    ModeChanged,
    TextChanged,
    CursorMoved,
    SelectionChanged,
    SaveRequested,
    QuitRequested,
    OpenFileRequested,
    NewTabRequested,
    SplitRequested,
    NextTabRequested,
    PrevTabRequested,
    CloseTabRequested,
    ViewportAlignRequested,
    StatusMessage,
    SearchResultChanged,
    CommandLineChanged,
    GoToDefinitionRequested,
    GoToImplementationRequested,
    GoToTypeDefinitionRequested,
    GoToDeclarationRequested,
    FormatDocumentRequested,
    QuickfixOpenRequested,
    QuickfixCloseRequested,
    QuickfixNextRequested,
    QuickfixPrevRequested,
    QuickfixGotoRequested,
    LocationListOpenRequested,
    LocationListCloseRequested,
    LocationListNextRequested,
    LocationListPrevRequested,
    LocationListGotoRequested,
    FoldsChanged,
    OptionsChanged,
    GrepRequested,
    GitBlameRequested,
    GitStatusRequested,
    GitDiffRequested,
    GitLogRequested,
    GitPushRequested,
    GitPullRequested,
    WindowNavRequested,
    WindowCloseRequested,
    LspHoverRequested,
    FindReferencesRequested,
    LspRenameRequested,
    CodeActionRequested,
    QuickFixRequested,
    FixAllRequested,
    CommandCompletionChanged,
    OpenUrlRequested,
    MkSessionRequested,
    SourceRequested,
    TerminalRequested,
    TerminalCommandRequested,
    ReloadFileRequested,
    SymbolsRequested,
    GitCommitRequested,
    HunkNavigateRequested,
    HunkStageRequested,
    CallHierarchyRequested,
    TypeHierarchyRequested,
    ScrollLinesRequested,
    MarkdownPreviewRequested,
    SubstitutePreviewChanged,
    ProjectReplaceRequested,
    QuickfixReplaceRequested,
    WorkspaceDiagnosticsRequested,
    WindowCommandRequested,
    ListCommandRequested,
    ShellCommandRequested,
    HighlightChanged,
    FileTypeRequested,
    CommandWindowRequested,
    /// <summary>ヤンクした（ホストが範囲を一瞬光らせる・<see cref="YankedEvent"/>）。</summary>
    Yanked,
    /// <summary>画面内ジャンプの札を出してほしい（<see cref="JumpLabelsRequestedEvent"/>）。</summary>
    JumpLabelsRequested,
}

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

public record VimEvent(VimEventType Type)
{
    public static VimEvent ModeChanged(VimMode mode) =>
        new ModeChangedEvent(mode);

    public static VimEvent TextChanged() =>
        new(VimEventType.TextChanged);

    public static VimEvent CursorMoved(CursorPosition pos) =>
        new CursorMovedEvent(pos);

    public static VimEvent SelectionChanged(Selection? sel) =>
        new SelectionChangedEvent(sel);

    public static VimEvent SaveRequested(string? path) =>
        new SaveRequestedEvent(path);

    public static VimEvent QuitRequested(bool force, bool afterWrite = false) =>
        new QuitRequestedEvent(force, afterWrite);

    public static VimEvent OpenFileRequested(string path) =>
        new OpenFileRequestedEvent(path);

    public static VimEvent StatusMessage(string msg) =>
        new StatusMessageEvent(msg);

    public static VimEvent CommandLineChanged(string text, int cursor = -1) =>
        new CommandLineChangedEvent(text, cursor);

    public static VimEvent CommandWindowRequested(char kind, IReadOnlyList<string> history, string current) =>
        new CommandWindowRequestedEvent(kind, history, current);

    public static VimEvent SearchChanged(string pattern, int matchCount) =>
        new SearchResultChangedEvent(pattern, matchCount);

    public static VimEvent NewTabRequested(string? path) =>
        new NewTabRequestedEvent(path);

    public static VimEvent SplitRequested(bool vertical, string? filePath = null) =>
        new SplitRequestedEvent(vertical, filePath);

    public static VimEvent WindowNavRequested(WindowNavDir dir) =>
        new WindowNavRequestedEvent(dir);

    public static VimEvent WindowCloseRequested(bool force, bool afterWrite = false) =>
        new WindowCloseRequestedEvent(force, afterWrite);

    public static VimEvent WindowCommandRequested(WindowCommandKind kind, int count = 0) =>
        new WindowCommandRequestedEvent(kind, count);

    public static VimEvent ListCommandRequested(bool locationList, ListCommandKind kind, int count = 1, string? argument = null) =>
        new ListCommandRequestedEvent(locationList, kind, count, argument);

    public static VimEvent ShellCommandRequested(ShellCommandRequest request) =>
        new ShellCommandRequestedEvent(request);

    public static VimEvent HighlightChanged(string group) =>
        new HighlightChangedEvent(group);

    public static VimEvent FileTypeRequested(string fileType) =>
        new FileTypeRequestedEvent(fileType);

    public static VimEvent NextTabRequested() =>
        new NextTabRequestedEvent();

    public static VimEvent PrevTabRequested() =>
        new PrevTabRequestedEvent();

    public static VimEvent CloseTabRequested(bool force) =>
        new CloseTabRequestedEvent(force);

    public static VimEvent ViewportAlignRequested(ViewportAlign align) =>
        new ViewportAlignRequestedEvent(align);

    public static VimEvent GoToDefinitionRequested() =>
        new(VimEventType.GoToDefinitionRequested);

    public static VimEvent GoToImplementationRequested() =>
        new(VimEventType.GoToImplementationRequested);

    public static VimEvent GoToTypeDefinitionRequested() =>
        new(VimEventType.GoToTypeDefinitionRequested);

    public static VimEvent GoToDeclarationRequested() =>
        new(VimEventType.GoToDeclarationRequested);

    /// <summary>
    /// Request formatting. With no arguments the whole document is formatted; with a line range
    /// (0-based, inclusive) only those lines are — e.g. `:'&lt;,'&gt;Format` over a visual selection.
    /// </summary>
    public static VimEvent FormatDocumentRequested(int? startLine = null, int? endLine = null) =>
        new FormatDocumentRequestedEvent(startLine, endLine);

    public static VimEvent QuickfixOpen() =>
        new(VimEventType.QuickfixOpenRequested);

    public static VimEvent QuickfixClose() =>
        new(VimEventType.QuickfixCloseRequested);

    public static VimEvent QuickfixNext(int count = 1) =>
        new QuickfixNextEvent(count);

    public static VimEvent QuickfixPrev(int count = 1) =>
        new QuickfixPrevEvent(count);

    public static VimEvent QuickfixGoto(int index) =>
        new QuickfixGotoEvent(index);

    public static VimEvent LocationListOpen() =>
        new(VimEventType.LocationListOpenRequested);

    public static VimEvent LocationListClose() =>
        new(VimEventType.LocationListCloseRequested);

    public static VimEvent LocationListNext(int count = 1) =>
        new LocationListNextEvent(count);

    public static VimEvent LocationListPrev(int count = 1) =>
        new LocationListPrevEvent(count);

    public static VimEvent LocationListGoto(int index) =>
        new LocationListGotoEvent(index);

    public static VimEvent FoldsChanged() =>
        new(VimEventType.FoldsChanged);

    public static VimEvent OptionsChanged() =>
        new(VimEventType.OptionsChanged);

    public static VimEvent GrepRequested(string pattern, string? fileGlob, bool ignoreCase) =>
        new GrepRequestedEvent(pattern, fileGlob, ignoreCase);

    public static VimEvent GitBlameRequested() =>
        new(VimEventType.GitBlameRequested);

    public static VimEvent GitStatusRequested() =>
        new(VimEventType.GitStatusRequested);

    public static VimEvent GitDiffRequested() =>
        new(VimEventType.GitDiffRequested);

    public static VimEvent GitLogRequested() =>
        new(VimEventType.GitLogRequested);

    public static VimEvent GitPushRequested() =>
        new(VimEventType.GitPushRequested);

    public static VimEvent GitPullRequested() =>
        new(VimEventType.GitPullRequested);

    public static VimEvent LspHoverRequested() =>
        new(VimEventType.LspHoverRequested);

    public static VimEvent FindReferencesRequested() =>
        new(VimEventType.FindReferencesRequested);

    public static VimEvent LspRenameRequested(string? newName = null) =>
        new LspRenameRequestedEvent(newName);

    public static VimEvent CodeActionRequested() =>
        new(VimEventType.CodeActionRequested);

    public static VimEvent QuickFixRequested() =>
        new(VimEventType.QuickFixRequested);

    public static VimEvent FixAllRequested() =>
        new(VimEventType.FixAllRequested);

    public static VimEvent CommandCompletionChanged(string[] items, int selectedIndex) =>
        new CommandCompletionChangedEvent(items, selectedIndex);

    public static VimEvent OpenUrlRequested(string url) =>
        new OpenUrlRequestedEvent(url);

    public static VimEvent MkSessionRequested(string path) =>
        new MkSessionRequestedEvent(path);

    public static VimEvent SourceRequested(string path) =>
        new SourceRequestedEvent(path);

    public static VimEvent TerminalRequested(string? shellCmd = null) =>
        new TerminalRequestedEvent(shellCmd);

    public static VimEvent TerminalCommandRequested(TerminalCommandKind kind, int? terminalNumber = null, bool force = false) =>
        new TerminalCommandRequestedEvent(kind, terminalNumber, force);

    public static VimEvent ReloadFileRequested(bool force) =>
        new ReloadFileRequestedEvent(force);

    public static VimEvent SymbolsRequested(string? query = null) =>
        query is null ? new VimEvent(VimEventType.SymbolsRequested) : new SymbolsRequestedEvent(query);

    public static VimEvent GitCommitRequested() =>
        new(VimEventType.GitCommitRequested);

    public static VimEvent HunkNavigateRequested(bool forward) =>
        new HunkNavigateRequestedEvent(forward);

    public static VimEvent HunkStageRequested(bool stage) =>
        new HunkStageRequestedEvent(stage);

    public static VimEvent CallHierarchyRequested() =>
        new(VimEventType.CallHierarchyRequested);

    public static VimEvent TypeHierarchyRequested() =>
        new(VimEventType.TypeHierarchyRequested);

    /// <summary>
    /// Scroll the viewport by <paramref name="lines"/> lines (positive = down, negative = up).
    /// The engine has already clamped the cursor to stay on-screen; the UI layer
    /// must apply the scroll and then honour the updated cursor position.
    /// </summary>
    public static VimEvent ScrollLinesRequested(int lines) =>
        new ScrollLinesRequestedEvent(lines);

    public static VimEvent MarkdownPreviewRequested() =>
        new(VimEventType.MarkdownPreviewRequested);

    public static VimEvent SubstitutePreviewChanged(IReadOnlyDictionary<int, string> previewLines) =>
        new SubstitutePreviewChangedEvent(previewLines);

    public static VimEvent ProjectReplaceRequested(string pattern, string replacement, string? fileGlob, bool ignoreCase) =>
        new ProjectReplaceRequestedEvent(pattern, replacement, fileGlob, ignoreCase);

    public static VimEvent QuickfixReplaceRequested(string replacement) =>
        new QuickfixReplaceRequestedEvent(replacement);

    public static VimEvent WorkspaceDiagnosticsRequested() =>
        new(VimEventType.WorkspaceDiagnosticsRequested);
}

public record ModeChangedEvent(VimMode Mode) : VimEvent(VimEventType.ModeChanged);
public record CursorMovedEvent(CursorPosition Position) : VimEvent(VimEventType.CursorMoved);
public record SelectionChangedEvent(Selection? Selection) : VimEvent(VimEventType.SelectionChanged);
public record SaveRequestedEvent(string? FilePath) : VimEvent(VimEventType.SaveRequested);
/// <summary>:qa / :wqa / :xa. <c>AfterWrite</c>: close once the saves just requested have finished.</summary>
public record QuitRequestedEvent(bool Force, bool AfterWrite = false) : VimEvent(VimEventType.QuitRequested);
public record OpenFileRequestedEvent(string FilePath) : VimEvent(VimEventType.OpenFileRequested);
public record StatusMessageEvent(string Message) : VimEvent(VimEventType.StatusMessage);
/// <summary>ヤンクした範囲（両端を含む）。<c>Linewise</c> なら行全体。</summary>
public record YankedEvent(CursorPosition Start, CursorPosition End, bool Linewise) : VimEvent(VimEventType.Yanked);
/// <summary>画面内ジャンプ（:JumpWord など・.vimrc の :vsc ツール.InvokePeasyMotion）。札を出して打鍵を受けるのはホスト。</summary>
public record JumpLabelsRequestedEvent(Editor.Core.Navigation.JumpLabelKind Kind) : VimEvent(VimEventType.JumpLabelsRequested);
/// <summary><c>Text</c> includes the prompt (":", "/", "?"); <c>Cursor</c> is the caret index in it (-1 = at the end).</summary>
public record CommandLineChangedEvent(string Text, int Cursor = -1) : VimEvent(VimEventType.CommandLineChanged);
/// <summary>
/// q: / q/ / q? / Ctrl-F on the command line — open the command-line window. <c>History</c> is oldest first;
/// <c>Current</c> is what was typed so far (the last, editable line). The host runs the chosen line through
/// <c>VimEngine.ExecuteCommandWindowLine</c>.
/// </summary>
public record CommandWindowRequestedEvent(char Kind, IReadOnlyList<string> History, string Current)
    : VimEvent(VimEventType.CommandWindowRequested);
public record SearchResultChangedEvent(string Pattern, int MatchCount) : VimEvent(VimEventType.SearchResultChanged);
public record NewTabRequestedEvent(string? FilePath) : VimEvent(VimEventType.NewTabRequested);
public record SplitRequestedEvent(bool Vertical, string? FilePath) : VimEvent(VimEventType.SplitRequested);
public record WindowNavRequestedEvent(WindowNavDir Dir) : VimEvent(VimEventType.WindowNavRequested);
/// <summary>:q / :close / :wq / :x. <c>AfterWrite</c>: close once the save just requested has finished.</summary>
public record WindowCloseRequestedEvent(bool Force, bool AfterWrite = false) : VimEvent(VimEventType.WindowCloseRequested);
public record WindowCommandRequestedEvent(WindowCommandKind Kind, int Count) : VimEvent(VimEventType.WindowCommandRequested);
/// <summary><c>Count</c> is the [count] (1 when omitted); <c>Argument</c> the command for :cdo/:cfdo or the pattern for :lvimgrep.</summary>
public record ListCommandRequestedEvent(bool LocationList, ListCommandKind Kind, int Count, string? Argument)
    : VimEvent(VimEventType.ListCommandRequested);
public record ShellCommandRequestedEvent(ShellCommandRequest Request) : VimEvent(VimEventType.ShellCommandRequested);
public record HighlightChangedEvent(string Group) : VimEvent(VimEventType.HighlightChanged);
/// <summary>:set filetype=x / :setfiletype x — switch the syntax language.</summary>
public record FileTypeRequestedEvent(string FileType) : VimEvent(VimEventType.FileTypeRequested);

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
public record NextTabRequestedEvent() : VimEvent(VimEventType.NextTabRequested);
public record PrevTabRequestedEvent() : VimEvent(VimEventType.PrevTabRequested);
public record CloseTabRequestedEvent(bool Force) : VimEvent(VimEventType.CloseTabRequested);
public record ViewportAlignRequestedEvent(ViewportAlign Align) : VimEvent(VimEventType.ViewportAlignRequested);
/// <summary>Format request; <c>StartLine</c>/<c>EndLine</c> are 0-based inclusive, or null for the whole document.</summary>
public record FormatDocumentRequestedEvent(int? StartLine, int? EndLine) : VimEvent(VimEventType.FormatDocumentRequested);
public record QuickfixNextEvent(int Count) : VimEvent(VimEventType.QuickfixNextRequested);
public record QuickfixPrevEvent(int Count) : VimEvent(VimEventType.QuickfixPrevRequested);
public record QuickfixGotoEvent(int Index) : VimEvent(VimEventType.QuickfixGotoRequested);
public record LocationListNextEvent(int Count) : VimEvent(VimEventType.LocationListNextRequested);
public record LocationListPrevEvent(int Count) : VimEvent(VimEventType.LocationListPrevRequested);
public record LocationListGotoEvent(int Index) : VimEvent(VimEventType.LocationListGotoRequested);
public record GrepRequestedEvent(string Pattern, string? FileGlob, bool IgnoreCase) : VimEvent(VimEventType.GrepRequested);
public record LspRenameRequestedEvent(string? NewName) : VimEvent(VimEventType.LspRenameRequested);
public record CommandCompletionChangedEvent(string[] Items, int SelectedIndex) : VimEvent(VimEventType.CommandCompletionChanged);
public record OpenUrlRequestedEvent(string Url) : VimEvent(VimEventType.OpenUrlRequested);
public record MkSessionRequestedEvent(string FilePath) : VimEvent(VimEventType.MkSessionRequested);
public record SourceRequestedEvent(string FilePath) : VimEvent(VimEventType.SourceRequested);
public record TerminalRequestedEvent(string? ShellCmd) : VimEvent(VimEventType.TerminalRequested);
public record TerminalCommandRequestedEvent(TerminalCommandKind Kind, int? TerminalNumber, bool Force) : VimEvent(VimEventType.TerminalCommandRequested);
public record ReloadFileRequestedEvent(bool Force) : VimEvent(VimEventType.ReloadFileRequested);
public record HunkNavigateRequestedEvent(bool Forward) : VimEvent(VimEventType.HunkNavigateRequested);
public record HunkStageRequestedEvent(bool Stage) : VimEvent(VimEventType.HunkStageRequested);
public record SymbolsRequestedEvent(string Query) : VimEvent(VimEventType.SymbolsRequested);
public record ScrollLinesRequestedEvent(int Lines) : VimEvent(VimEventType.ScrollLinesRequested);
public record SubstitutePreviewChangedEvent(IReadOnlyDictionary<int, string> PreviewLines) : VimEvent(VimEventType.SubstitutePreviewChanged);
public record ProjectReplaceRequestedEvent(string Pattern, string Replacement, string? FileGlob, bool IgnoreCase) : VimEvent(VimEventType.ProjectReplaceRequested);
public record QuickfixReplaceRequestedEvent(string Replacement) : VimEvent(VimEventType.QuickfixReplaceRequested);
