namespace Editor.Core.Syntax.Languages;

public class TypeScriptSyntax : JavaScriptSyntax
{
    public override string Name => "TypeScript";
    public override string[] Extensions => [".ts", ".tsx"];

    protected override IReadOnlySet<string> Keywords { get; } = new HashSet<string>(JavaScriptKeywords)
    {
        "interface", "type", "enum", "namespace", "module", "declare",
        "abstract", "implements", "readonly", "as", "is", "keyof", "infer",
        "never", "any", "unknown", "string", "number", "boolean", "object",
        "symbol", "bigint", "override", "satisfies", "using", "accessor",
        "private", "protected", "public",
    };
}
