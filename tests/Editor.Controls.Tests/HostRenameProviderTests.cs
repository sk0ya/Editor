using Editor.Controls.Lsp;
using System.Windows.Threading;
using Editor.Core.Lsp;

namespace Editor.Controls.Tests;

public sealed class HostRenameProviderTests
{
    [Fact]
    public void Without_a_workspace_uses_the_host_rename_provider() => WpfTestHost.RunAsync(async () =>
    {
        var called = false;
        var view = new LspViewBridge(Dispatcher.CurrentDispatcher, null, new HostLanguageProviders
        {
            PrepareRename = (line, character, _) =>
            {
                Assert.Equal(2, line);
                Assert.Equal(4, character);
                return Task.FromResult<LspRange?>(
                    new LspRange(new(2, 0), new(2, 6)));
            },
            Rename = (line, character, newName, _) =>
            {
                called = true;
                Assert.Equal(2, line);
                Assert.Equal(4, character);
                Assert.Equal("Renamed", newName);
                return Task.FromResult<LspWorkspaceEdit?>(new LspWorkspaceEdit(
                    new Dictionary<string, IReadOnlyList<LspTextEdit>>
                    {
                        ["file:///sample.cs"] =
                        [new LspTextEdit(new LspRange(new(2, 0), new(2, 6)), newName)],
                    }));
            },
        });

        var range = await view.PrepareRenameAsync(2, 4);
        var edit = await view.RequestRenameAsync(2, 4, "Renamed");

        Assert.Equal(2, range!.Start.Line);
        Assert.True(called);
        Assert.NotNull(edit);
        Assert.Single(edit!.Changes);
    });

    [Fact]
    public void Without_a_workspace_uses_host_definition_and_references_providers() => WpfTestHost.RunAsync(async () =>
    {
        var view = new LspViewBridge(Dispatcher.CurrentDispatcher, null, new HostLanguageProviders
        {
            Definition = (_, _, _) =>
                Task.FromResult<(string Uri, int Line, int Column)?>(
                    (LspUri.FromPath("C:\\work\\Definition.cs"), 4, 2)),
            References = (_, _, _) =>
                Task.FromResult<IReadOnlyList<LspLocation>>([
                    new LspLocation("file:///C:/work/Definition.cs",
                        new LspRange(new(0, 0), new(0, 4))),
                ]),
            Implementation = (_, _, _) =>
                Task.FromResult<IReadOnlyList<LspLocation>>([
                    new LspLocation("file:///C:/work/Implementation.cs",
                        new LspRange(new(1, 0), new(1, 4))),
                ]),
            TypeDefinition = (_, _, _) =>
                Task.FromResult<IReadOnlyList<LspLocation>>([
                    new LspLocation("file:///C:/work/Type.cs",
                        new LspRange(new(2, 0), new(2, 4))),
                ]),
            Declaration = (_, _, _) =>
                Task.FromResult<IReadOnlyList<LspLocation>>([
                    new LspLocation("file:///C:/work/Declaration.cs",
                        new LspRange(new(3, 0), new(3, 4))),
                ]),
            Hover = (_, _, _) =>
                Task.FromResult<string?>("Service.Read()\n値を返すサービス。"),
            Completion = (_, _, _) =>
                Task.FromResult<IReadOnlyList<LspCompletionItem>>([
                    new LspCompletionItem("Read", CompletionItemKind.Method,
                        InsertText: "Read",
                        TextEdit: new LspTextEdit(
                            new LspRange(new(0, 8), new(0, 10)), "Read")),
                ]),
        });

        var location = await view.RequestDefinitionLocationAsync(1, 2);
        var local = await view.RequestDefinitionAsync(1, 2);
        var references = await view.RequestReferencesAsync(1, 2);
        var implementations = await view.RequestImplementationAsync(1, 2);
        var typeDefinition = await view.RequestTypeDefinitionAsync(1, 2);
        var declaration = await view.RequestDeclarationAsync(1, 2);

        Assert.Equal(LspUri.FromPath("C:\\work\\Definition.cs"), location!.Value.Uri);
        Assert.EndsWith("Definition.cs", local!.Value.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Single(references);
        Assert.Equal("file:///C:/work/Implementation.cs", implementations[0].Uri);
        Assert.Equal("file:///C:/work/Type.cs", typeDefinition[0].Uri);
        Assert.Equal("file:///C:/work/Declaration.cs", declaration[0].Uri);
        Assert.Equal("Service.Read()\n値を返すサービス。", await view.RequestHoverAsync(1, 2));
        Assert.Equal("", await view.RequestCompletionAsync(1, 2));
        Assert.Equal("Read", view.GetSelectedCompletion()!.Label);
    });

    [Fact]
    public void Without_server_support_uses_host_document_highlight_provider() => WpfTestHost.RunAsync(async () =>
    {
        IReadOnlyList<DocumentHighlight>? received = null;
        var document = new LspCodeLensIntegrationTests.FakeDocument(
            [], new LspCodeLens(new LspRange(new(0, 0), new(0, 0))), supportsResolve: false);
        var view = new LspViewBridge(Dispatcher.CurrentDispatcher,
            new LspCodeLensIntegrationTests.FakeWorkspace(document), new HostLanguageProviders
        {
            DocumentHighlight = (line, character, _) =>
            {
                Assert.Equal(3, line);
                Assert.Equal(5, character);
                return Task.FromResult<IReadOnlyList<DocumentHighlight>>([
                    new DocumentHighlight(
                        new LspRange(new(3, 4), new(3, 10)),
                        DocumentHighlightKind.Read),
                ]);
            },
        });
        view.DocumentHighlightsChanged += highlights => received = highlights;

        view.OnFileOpened(document.FilePath, "");
        await view.RequestDocumentHighlightAsync(document.Uri, 3, 5);

        var highlight = Assert.Single(received!);
        Assert.Equal(DocumentHighlightKind.Read, highlight.Kind);
        Assert.Equal(3, highlight.Range.Start.Line);
    });

    [Fact]
    public void Without_a_workspace_uses_host_semantic_tokens_when_enabled() => WpfTestHost.RunAsync(async () =>
    {
        SemanticToken[]? received = null;
        var view = new LspViewBridge(Dispatcher.CurrentDispatcher, null, new HostLanguageProviders
        {
            SemanticTokens = _ => Task.FromResult<IReadOnlyList<SemanticToken>>([
                new SemanticToken(1, 2, 6, "class", []),
            ]),
        });
        view.SemanticTokensChanged += tokens => received = tokens;

        view.SetSemanticTokensEnabled(true);
        view.RequestSemanticTokens();
        for (var i = 0; received is null && i < 20; i++)
            await Task.Delay(10);

        var token = Assert.Single(received!);
        Assert.Equal(1, token.Line);
        Assert.Equal(2, token.StartChar);
        Assert.Equal("class", token.TokenType);
    });
}
