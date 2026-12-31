using Editor.Core.Lsp;

namespace Editor.Controls.Lsp;

/// <summary>
/// ホストが渡した言語機能（<see cref="VimEditorControlOptions"/> の <c>Host〜Provider</c>）を、
/// 「いま映している文書」に結びつけた形。言語サーバーが無い・答えを持たないときの代わりに
/// <see cref="LspViewBridge"/> が使う。
///
/// <para>パスと本文は、呼ばれた時点で UI スレッドの上で取る——ホストはそのあと計算を
/// 背景へ移してよい。</para>
/// </summary>
internal sealed record HostLanguageProviders
{
    public static readonly HostLanguageProviders None = new();

    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspCompletionItem>>>? Completion { get; init; }
    /// <summary>LSP の結果があっても<b>常に</b>合流させる候補（Live Template／Postfix 等）。
    /// <see cref="Completion"/>（LSP が 0 件のときの代替）とは意味が違う。</summary>
    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspCompletionItem>>>? SupplementalCompletion { get; init; }
    public Func<CancellationToken, Task<IReadOnlyList<SemanticToken>>>? SemanticTokens { get; init; }
    public Func<int, int, CancellationToken, Task<LspSignatureHelp?>>? SignatureHelp { get; init; }
    public Func<int, int, string, CancellationToken, Task<LspWorkspaceEdit?>>? Rename { get; init; }
    public Func<int, int, CancellationToken, Task<LspRange?>>? PrepareRename { get; init; }
    public Func<int, int, CancellationToken, Task<(string Uri, int Line, int Column)?>>? Definition { get; init; }
    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspLocation>>>? References { get; init; }
    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspLocation>>>? Implementation { get; init; }
    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspLocation>>>? TypeDefinition { get; init; }
    public Func<int, int, CancellationToken, Task<IReadOnlyList<LspLocation>>>? Declaration { get; init; }
    public Func<int, int, CancellationToken, Task<string?>>? Hover { get; init; }
    public Func<int, int, CancellationToken, Task<IReadOnlyList<DocumentHighlight>>>? DocumentHighlight { get; init; }
    /// <summary>引数は (開始行, 終了行, ct)。</summary>
    public Func<int, int, CancellationToken, Task<IReadOnlyList<InlayHint>>>? InlayHints { get; init; }

    public static HostLanguageProviders Bind(VimEditorControlOptions options, Func<string> path, Func<string> text)
    {
        Func<int, int, CancellationToken, Task<T>>? At<T>(
            Func<string, string, int, int, CancellationToken, Task<T>>? host) =>
            host is null ? null : (line, character, ct) => host(path(), text(), line, character, ct);

        var supplemental = At(options.HostSupplementalCompletionProvider);
        // 対象外のファイルでは本文を写さない（打鍵の経路に全文の写しを足さない）。
        if (supplemental is { } inner && options.HostSupplementalCompletionAppliesTo is { } appliesTo)
            supplemental = (line, character, ct) => appliesTo(path())
                ? inner(line, character, ct)
                : Task.FromResult<IReadOnlyList<LspCompletionItem>>([]);

        return new HostLanguageProviders
        {
            Completion = At(options.HostCompletionProvider),
            SupplementalCompletion = supplemental,
            SemanticTokens = options.HostSemanticTokensProvider is { } tokens
                ? ct => tokens(path(), text(), ct) : null,
            SignatureHelp = At(options.HostSignatureHelpProvider),
            Rename = options.HostRenameProvider is { } rename
                ? (line, character, newName, ct) => rename(path(), text(), line, character, newName, ct) : null,
            PrepareRename = At(options.HostPrepareRenameProvider),
            Definition = At(options.HostDefinitionProvider),
            References = At(options.HostReferencesProvider),
            Implementation = At(options.HostImplementationProvider),
            TypeDefinition = At(options.HostTypeDefinitionProvider),
            Declaration = At(options.HostDeclarationProvider),
            Hover = At(options.HostHoverProvider),
            DocumentHighlight = At(options.HostDocumentHighlightProvider),
            InlayHints = At(options.HostInlayHintProvider),
        };
    }
}
