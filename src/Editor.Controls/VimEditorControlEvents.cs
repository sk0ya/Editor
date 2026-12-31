using Editor.Core.Engine;
using Editor.Core.Lsp;
using Editor.Core.Models;

namespace Editor.Controls;

// ホストへ渡すイベントの引数。Vim のコマンドがそのままイベントになるもの（:q・:tabnew・Ctrl-W など）は
// Core の VimEvent（QuitRequestedEvent・SplitRequestedEvent …）を直接渡し、ここには写しを作らない。

/// <param name="IsVirtual">True when the saved buffer is a virtual document (see <see cref="VimEditorControl.OpenVirtualDocument"/>).</param>
/// <param name="DocumentId">The id returned by <see cref="VimEditorControl.OpenVirtualDocument"/>, or null for file-backed buffers.</param>
public sealed record SaveRequestedEventArgs(string? FilePath, bool IsVirtual = false, string? DocumentId = null);
public sealed record OpenFileRequestedEventArgs(string FilePath, int Line = 0, int Column = 0);
public sealed class WorkspaceEditRequestedEventArgs(
    IReadOnlyDictionary<string, IReadOnlyList<LspTextEdit>> changes,
    IReadOnlyDictionary<string, int?>? documentVersions,
    IReadOnlyList<LspFileOperation>? fileOperations = null,
    string? currentFilePath = null,
    string? currentOriginalText = null,
    string? currentUpdatedText = null,
    IReadOnlyDictionary<string, string>? expectedTexts = null) : EventArgs
{
    public IReadOnlyDictionary<string, IReadOnlyList<LspTextEdit>> Changes { get; } = changes;
    public IReadOnlyDictionary<string, int?>? DocumentVersions { get; } = documentVersions;

    /// <summary>ファイルの作成・改名・削除。「クラスに抽出」「型をファイルへ移動」は
    /// 本文の編集とセットでこれを伴う。ホストは<b>作成を編集より先に</b>行うこと
    /// （新規ファイルへの編集がディスク上の実体を前提にしているため）。</summary>
    public IReadOnlyList<LspFileOperation> FileOperations { get; } = fileOperations ?? [];
    /// <summary>このEditorの現在バッファに対する変更。ホストのpreview表示へ含めるための情報で、
    /// <see cref="Changes"/>には重複して載せない。ホストが未接続でも現在バッファの適用は継続する。</summary>
    public string? CurrentFilePath { get; } = currentFilePath;
    public string? CurrentOriginalText { get; } = currentOriginalText;
    public string? CurrentUpdatedText { get; } = currentUpdatedText;
    /// <summary>ホストが適用前に検証する、ローカル生成WorkspaceEditの期待本文。</summary>
    public IReadOnlyDictionary<string, string>? ExpectedTexts { get; } = expectedTexts;
    public bool Handled { get; set; }
    public string? Error { get; set; }

    /// <summary>ホストが<b>利用者の意思で</b>適用を取りやめた（編集プレビューで「キャンセル」を押した等）。
    /// <see cref="Error"/> に文言を入れて伝えると「失敗」として報告されてしまう——取り消しは失敗ではないので、
    /// こちらを true にする。エディタは現在バッファへも何も書かない。</summary>
    public bool Cancelled { get; set; }
}
public sealed record FindReferenceItem(string FilePath, int Line, int Col, string? Preview = null);
public sealed record FindReferencesResultEventArgs(IReadOnlyList<FindReferenceItem> Items, string SymbolName, string TitlePrefix = "REFERENCES");

public sealed record DocumentSymbolItem(string Name, SymbolKind Kind, int Line, int Col, int Depth);
public sealed record DocumentSymbolsResultEventArgs(IReadOnlyList<DocumentSymbolItem> Items);
public sealed record GitOutputRequestedEventArgs(string Title, string Content);
public sealed record GitCommitRequestedEventArgs(string? FilePath, string Template);
/// <summary>
/// Raised when a link is activated (Ctrl+Click on a detected URL, or <c>gx</c>).
/// Set <see cref="Handled"/> to <c>true</c> to suppress the default behavior
/// (opening the URL with the OS shell via <see cref="System.Diagnostics.Process.Start(System.Diagnostics.ProcessStartInfo)"/>).
/// </summary>
public class LinkClickedEventArgs(string url) : EventArgs
{
    public string Url { get; } = url;
    public bool Handled { get; set; }
}

/// <summary>
/// Raised when a file-path link is activated (Ctrl+Click on a detected path).
/// <see cref="Path"/> is an absolute path; <see cref="IsDirectory"/> indicates whether it
/// points at a directory. Set <see cref="Handled"/> to <c>true</c> to suppress the default
/// behavior (opening a file in the editor via <c>OpenFileRequested</c>, or a directory in the
/// OS file explorer).
/// </summary>
public class FileLinkClickedEventArgs(string path, bool isDirectory) : EventArgs
{
    public string Path { get; } = path;
    public bool IsDirectory { get; } = isDirectory;
    public bool Handled { get; set; }
}

/// <summary>
/// Raised by <see cref="VimEditorControl.ContextMenuBuilding"/> while the right-click menu is built,
/// after the editor's own items. Hosts append their own entries to <see cref="Menu"/> (typically
/// guarded by <see cref="HasSelection"/> and acting on <see cref="SelectedText"/>).
/// </summary>
/// <param name="SelectedText">The current selection text (empty when nothing is selected).</param>
/// <param name="HasSelection">Whether there is a non-empty selection.</param>
/// <param name="Menu">The menu being built. Append <see cref="System.Windows.Controls.MenuItem"/>s or separators here; unstyled additions inherit the editor's dark menu style.</param>
/// <param name="BlameLine">When the right-click landed on the blame gutter (<c>:Gblame</c> active), the commit info for that line; otherwise <c>null</c>. Hosts can use this to offer commit-specific actions (open the diff, show the file history, …). When set, the editor omits its own text-editing items so the menu is blame-focused.</param>
/// <param name="NavigateMenu">The editor's own "Go To" submenu (definition / implementation / type definition / declaration / references), or <c>null</c> when no language server backs this buffer. Hosts that have their own navigation command (a Peek variant, say) should append it <b>here</b> rather than to <see cref="Menu"/>, so every "go somewhere" entry stays in one place instead of being scattered down the menu.</param>
public sealed record EditorContextMenuBuildingEventArgs(
    string SelectedText,
    bool HasSelection,
    System.Windows.Controls.ContextMenu Menu,
    Git.EditorBlameLine? BlameLine = null,
    System.Windows.Controls.MenuItem? NavigateMenu = null);

/// <summary>The kind of a text selection (mirrors the engine's selection type).</summary>
public enum SelectionKind { Character, Line, Block }

/// <summary>
/// Caret (cursor) position exposed to hosts. <see cref="Line"/> and <see cref="Column"/>
/// are 0-based; use <see cref="DisplayLine"/>/<see cref="DisplayColumn"/> for 1-based display.
/// </summary>
public sealed record CaretInfo(int Line, int Column)
{
    /// <summary>1-based line number for display.</summary>
    public int DisplayLine => Line + 1;
    /// <summary>1-based column number for display.</summary>
    public int DisplayColumn => Column + 1;
}

/// <summary>
/// A text selection exposed to hosts. Positions are 0-based and normalized so
/// (<see cref="StartLine"/>, <see cref="StartColumn"/>) is never after the end.
/// </summary>
public sealed record TextSelectionInfo(
    int StartLine, int StartColumn,
    int EndLine, int EndColumn,
    SelectionKind Kind,
    string Text);

/// <summary>Snapshot of metadata about the document currently shown in the editor.</summary>
public sealed record DocumentMeta(
    string? FilePath,
    bool IsVirtual,
    string? DocumentId,
    bool IsModified,
    int LineCount,
    string? Language,
    VimMode Mode);
