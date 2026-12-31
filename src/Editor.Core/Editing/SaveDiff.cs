namespace Editor.Core.Editing;

/// <summary>
/// Per-line change state of the current buffer relative to the last-saved baseline.
/// <see cref="Deleted"/> marks the current line that immediately follows one or more
/// removed lines (there is no line in the buffer for the removed content itself).
/// </summary>
public enum SaveLineState
{
    None,
    Added,
    Modified,
    Deleted
}

/// <summary>
/// Computes a git-style, per-line diff between a saved baseline and the current buffer
/// contents for the "changed since last save" gutter. Pure .NET (no WPF, no git).
///
/// Runs on every keystroke (the gutter is refreshed with the text), so the cost has to follow the
/// size of the <b>edit</b>, not the distance between edits. The algorithm trims the common
/// prefix/suffix (O(n), and unchanged lines are usually the same string instance as the baseline),
/// then aligns the changed middle with Myers' O((N+M)·D) diff, where D is the number of inserted
/// plus deleted lines. Two one-line edits 3000 lines apart cost D = 4, where the LCS table this
/// replaced filled (and allocated) a 3000×3000 grid per keystroke — or, past its cap, marked
/// every line in between as modified. Only an edit distance beyond <see cref="MaxEditDistance"/>
/// falls back to the coarse line-by-line marking.
/// </summary>
internal static class SaveDiff
{
    /// <summary>Largest edit distance (inserted + deleted lines in the changed middle) aligned exactly.
    /// The trace kept for the backtrack is O(D²) ints (~4 MB at this cap).</summary>
    internal const int MaxEditDistance = 1000;

    public static Dictionary<int, SaveLineState> Compute(
        IReadOnlyList<string> baseline, IReadOnlyList<string> current)
    {
        var result = new Dictionary<int, SaveLineState>();
        if (baseline.Count == 0) return result; // no baseline captured yet

        int n = baseline.Count, m = current.Count;

        // Common prefix.
        int p = 0;
        while (p < n && p < m && baseline[p] == current[p]) p++;
        // Common suffix (not overlapping the prefix).
        int s = 0;
        while (s < n - p && s < m - p && baseline[n - 1 - s] == current[m - 1 - s]) s++;

        int aLen = n - p - s; // baseline lines in the changed middle
        int bLen = m - p - s; // current lines in the changed middle
        if (aLen == 0 && bLen == 0) return result; // identical

        if (aLen == 0)
        {
            // Pure insertion of bLen lines starting at current line p.
            for (int i = 0; i < bLen; i++) result[p + i] = SaveLineState.Added;
            return result;
        }
        if (bLen == 0)
        {
            // Pure deletion of aLen lines; flag the current line at the boundary.
            MarkDeleted(result, p, m);
            return result;
        }

        if (EditScript(baseline, current, p, aLen, bLen) is { } script)
        {
            ApplyScript(script, p, m, result);
            return result;
        }

        // Coarse fallback for a huge edit distance: overlap = Modified, extra current lines =
        // Added, and a deletion marker if the baseline was longer.
        int common = Math.Min(aLen, bLen);
        for (int i = 0; i < common; i++) result[p + i] = SaveLineState.Modified;
        for (int i = common; i < bLen; i++) result[p + i] = SaveLineState.Added;
        if (aLen > bLen) MarkDeleted(result, p + bLen, m);
        return result;
    }

    /// <summary>
    /// Myers' shortest edit script between a = baseline[p .. p+aLen) and b = current[p .. p+bLen),
    /// as '=' (same line), '-' (baseline only) and '+' (current only), in order. Null when the edit
    /// distance exceeds <see cref="MaxEditDistance"/>.
    /// </summary>
    internal static List<char>? EditScript(
        IReadOnlyList<string> baseline, IReadOnlyList<string> current, int p, int aLen, int bLen)
    {
        int maxD = Math.Min(aLen + bLen, MaxEditDistance);
        int offset = maxD + 1;
        var v = new int[2 * maxD + 3];   // v[offset + k] = furthest x reached on diagonal k
        var trace = new List<int[]>();   // trace[d] = v over k in [-d, d] before step d
        int finalD = -1;
        for (int d = 0; d <= maxD && finalD < 0; d++)
        {
            var before = new int[2 * d + 1];
            Array.Copy(v, offset - d, before, 0, before.Length);
            trace.Add(before);
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                    ? v[offset + k + 1]       // down: insert a line of b
                    : v[offset + k - 1] + 1;  // right: delete a line of a
                int y = x - k;
                while (x < aLen && y < bLen && baseline[p + x] == current[p + y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= aLen && y >= bLen) { finalD = d; break; }
            }
        }
        if (finalD < 0) return null;

        // Walk back from (aLen, bLen) to (0, 0), collecting the script in reverse.
        var script = new List<char>(aLen + bLen);
        int cx = aLen, cy = bLen;
        for (int d = finalD; d > 0; d--)
        {
            var prev = trace[d];
            int k = cx - cy;
            bool down = k == -d || (k != d && prev[k - 1 + d] < prev[k + 1 + d]);
            int prevK = down ? k + 1 : k - 1;
            int prevX = prev[prevK + d];
            int prevY = prevX - prevK;
            while (cx > prevX && cy > prevY) { script.Add('='); cx--; cy--; }
            script.Add(down ? '+' : '-');
            cx = prevX;
            cy = prevY;
        }
        while (cx > 0 && cy > 0) { script.Add('='); cx--; cy--; }
        script.Reverse();
        return script;
    }

    /// <summary>
    /// Runs the git gutter's state machine over the script: within each run of changes the
    /// deletions come first, '+' becomes Modified when it absorbs a pending delete (else Added),
    /// and an equal line flushes the remaining deletes as a Deleted marker at the current line.
    /// </summary>
    private static void ApplyScript(List<char> script, int p, int m, Dictionary<int, SaveLineState> result)
    {
        int curLine = p;
        int i = 0;
        while (i < script.Count)
        {
            if (script[i] == '=') { i++; curLine++; continue; }
            int deletes = 0, inserts = 0;
            for (; i < script.Count && script[i] != '='; i++)
            {
                if (script[i] == '-') deletes++;
                else inserts++;
            }
            for (int j = 0; j < inserts; j++)
            {
                result[curLine] = deletes > 0 ? SaveLineState.Modified : SaveLineState.Added;
                if (deletes > 0) deletes--;
                curLine++;
            }
            if (deletes > 0) MarkDeleted(result, curLine, m);
        }
    }

    /// <summary>Marks a deletion boundary at <paramref name="line"/> without clobbering an
    /// existing add/modify state there. <paramref name="lineCount"/> clamps the marker to a
    /// valid current line (deletions at EOF attach to the last line).</summary>
    private static void MarkDeleted(Dictionary<int, SaveLineState> result, int line, int lineCount)
    {
        int target = line;
        if (lineCount != int.MaxValue && target >= lineCount)
            target = Math.Max(0, lineCount - 1);
        result.TryAdd(target, SaveLineState.Deleted);
    }
}
