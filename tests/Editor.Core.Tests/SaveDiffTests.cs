using Editor.Core.Editing;

namespace Editor.Core.Tests;

public class SaveDiffTests
{
    private static Dictionary<int, SaveLineState> Diff(string[] baseline, string[] current)
        => SaveDiff.Compute(baseline, current);

    [Fact]
    public void NoBaseline_ReturnsEmpty()
        => Assert.Empty(Diff([], ["a", "b"]));

    [Fact]
    public void Identical_ReturnsEmpty()
        => Assert.Empty(Diff(["a", "b", "c"], ["a", "b", "c"]));

    [Fact]
    public void ModifiedLine_MarkedModified()
    {
        var d = Diff(["a", "b", "c"], ["a", "B", "c"]);
        Assert.Equal(SaveLineState.Modified, d[1]);
        Assert.Single(d);
    }

    [Fact]
    public void InsertedLines_MarkedAdded()
    {
        var d = Diff(["a", "b"], ["a", "x", "y", "b"]);
        Assert.Equal(SaveLineState.Added, d[1]);
        Assert.Equal(SaveLineState.Added, d[2]);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void DeletedLines_MarkDeletionBoundary()
    {
        // Remove "b" and "c"; the boundary line is now "d" at index 1.
        var d = Diff(["a", "b", "c", "d"], ["a", "d"]);
        Assert.Equal(SaveLineState.Deleted, d[1]);
        Assert.Single(d);
    }

    [Fact]
    public void DeletionAtEof_ClampedToLastLine()
    {
        var d = Diff(["a", "b", "c"], ["a"]);
        Assert.Equal(SaveLineState.Deleted, d[0]);
    }

    [Fact]
    public void AppendedLines_MarkedAdded()
    {
        var d = Diff(["a"], ["a", "b", "c"]);
        Assert.Equal(SaveLineState.Added, d[1]);
        Assert.Equal(SaveLineState.Added, d[2]);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void ReplaceBlock_FewerLines_ModifiesThenDeletes()
    {
        // 3 lines replaced by 1 → first replacement is Modified, remaining removal a deletion notch.
        var d = Diff(["a", "1", "2", "3", "z"], ["a", "X", "z"]);
        Assert.Equal(SaveLineState.Modified, d[1]);
        Assert.Equal(SaveLineState.Deleted, d[2]);
    }

    [Fact]
    public void ScatteredEdits_AreReportedIndependently()
    {
        var d = Diff(["a", "b", "c", "d", "e"], ["a", "B", "c", "d", "E"]);
        Assert.Equal(SaveLineState.Modified, d[1]);
        Assert.Equal(SaveLineState.Modified, d[4]);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void EditsFarApart_MarkOnlyTheEditedLines()
    {
        // 編集 2 か所が 5000 行離れていても、間の行は変わっていない（以前は LCS の上限を超えて全部「変更」になった）。
        var baseline = Enumerable.Range(0, 6000).Select(i => $"line {i}").ToArray();
        var current = (string[])baseline.Clone();
        current[100] = "edited 100";
        current[5100] = "edited 5100";
        var d = Diff(baseline, current);
        Assert.Equal(SaveLineState.Modified, d[100]);
        Assert.Equal(SaveLineState.Modified, d[5100]);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void InsertAndDeleteFarApart_KeepLineNumbersOfTheCurrentBuffer()
    {
        var baseline = Enumerable.Range(0, 4000).Select(i => $"line {i}").ToList();
        var current = baseline.ToList();
        current.Insert(10, "new");      // 現在の 10 行目が追加
        current.RemoveAt(3001);         // 元の 3000 行目を削除（挿入で 1 行ずれている）
        var d = Diff([.. baseline], [.. current]);
        Assert.Equal(SaveLineState.Added, d[10]);
        Assert.Equal(SaveLineState.Deleted, d[3001]);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void HugeEditDistance_FallsBackToCoarseMarking()
    {
        var baseline = Enumerable.Range(0, 3000).Select(i => $"a{i}").ToArray();
        var current = Enumerable.Range(0, 3000).Select(i => $"b{i}").ToArray();
        var d = Diff(baseline, current);
        Assert.Equal(3000, d.Count);
        Assert.All(d.Values, state => Assert.Equal(SaveLineState.Modified, state));
    }

    [Fact]
    public void RandomEdits_MarkExactlyTheLinesOutsideTheLongestCommonSubsequence()
    {
        // 最短の編集＝最長の共通部分列：「追加」「変更」の印の数は、現在の行数から LCS の長さを引いた数に一致する。
        var random = new Random(12345);
        for (var round = 0; round < 300; round++)
        {
            var baseline = Enumerable.Range(0, random.Next(1, 40)).Select(_ => ((char)('a' + random.Next(5))).ToString()).ToArray();
            var current = baseline.ToList();
            for (var edit = random.Next(1, 6); edit > 0; edit--)
            {
                var at = random.Next(current.Count + 1);
                switch (random.Next(3))
                {
                    case 0: current.Insert(at, ((char)('a' + random.Next(5))).ToString()); break;
                    case 1 when at < current.Count: current.RemoveAt(at); break;
                    default: if (at < current.Count) current[at] = ((char)('a' + random.Next(5))).ToString(); break;
                }
            }
            var d = Diff(baseline, [.. current]);
            var marked = d.Values.Count(state => state is SaveLineState.Added or SaveLineState.Modified);
            Assert.Equal(current.Count - Lcs(baseline, current), marked);
            Assert.All(d.Keys, line => Assert.InRange(line, 0, Math.Max(0, current.Count - 1)));
        }
    }

    private static int Lcs(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var dp = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        return dp[0, 0];
    }
}
