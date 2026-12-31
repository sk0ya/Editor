namespace Editor.Core.Folds.Languages;

/// <summary>
/// JSON / JSONC のフォールド検出。
/// { } オブジェクトと [ ] 配列の両方を対応させる。
/// JSONC の // および /* */ コメントもスキップする。
/// </summary>
internal class JsonFoldLanguage : IFoldLanguage
{
    public string[] Extensions => [".json", ".jsonc"];

    public IReadOnlyList<(int StartLine, int EndLine)> Detect(string[] lines)
    {
        var result = new List<(int, int)>();
        BraceFoldLanguage.AddPairFolds(lines, result, "{[", "}]", singleQuotes: false);
        return result;
    }
}
